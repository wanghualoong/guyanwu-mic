using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Wave;

namespace GuyanwuMic
{
    public class MainForm : Form
    {
        // ---- VAD 参数默认值(帧: 512采样@16kHz = 32ms/帧) ----
        const float PosThresholdDefault = 0.6f;    // 说话概率超过此值 → 判为开口
        const float NegThresholdDefault = 0.30f;   // 低于此值才计入"静音", 用于断句
        const int MinSpeechFramesDefault = 4;      // 少于这么多帧的判为噪声, 丢弃(~128ms)
        const int InterruptFramesDefault = 8;      // 连续这么多语音帧才打断数字人(~256ms), 比"最短语音"高以防误触
        const int RedemptionFramesDefault = 28;    // 连续这么多静音帧 → 断句结束(~900ms)
        const int PrePadFramesDefault = 6;         // 句首多带几帧, 防吞字(~192ms; 盖住重置后冷状态的开口滞后)
        const int MaxUtterSamples = 30 * SileroVad.SampleRate;  // 单句上限 30s, 防跑飞
        const double MsPerFrame = 1000.0 * SileroVad.FrameSamples / SileroVad.SampleRate;  // =32ms

        // ---- UI ----
        ComboBox cboDevice;
        TextBox txtGateway;
        NumericUpDown numThreshold;      // 开口阈值(灵敏度)
        NumericUpDown numNeg;            // 静音阈值
        NumericUpDown numRedeemMs;       // 结束静音(ms)
        NumericUpDown numMinSpeechMs;    // 最短语音(ms)
        NumericUpDown numPrePadMs;       // 句首预留(ms)
        NumericUpDown numInterruptMs;    // 打断所需语音(ms)
        Button btnStart, btnStop;
        Label lblStatus;
        CheckBox chkSubtitle;
        CheckBox chkGate;          // 仅在数字人说话时才允许打断(减少无意义的打断帧)
        TextBox txtLog;

        // ---- 桌面字幕 + WS 字幕来源 ----
        SubtitleForm _subtitle;
        WsClient _ws;

        // ---- UE 音频本地中转: 内置 WS 服务器 + 把网关帧转发给同机 UE ----
        // UE 不能直接下 audio_url; 改由本工具下载音频到 D:\voice, 校验成功后把"本地路径"经内置 WS 发给 UE。
        // 字幕(user/bot 文本)也走这条同一 WS(复用现有 /ue_ws 契约, 不另起通道)。
        const string SaveDir = @"D:\voice";   // UE 与本工具同机, 此为本地盘, UE 直接按路径读文件
        const int KeepRecent = 20;            // D:\voice 只留最新 20 个 wav(最近 20 轮)
        const int RelayPort  = 9891;          // 内置 WS 服务器端口 → UE 连 ws://127.0.0.1:9891/ue_ws
        const int DownloadAttempts = 3;       // 拉取音频最多尝试次数(含重试), 防瞬时抖动漏音
        const int DownloadRetryBackoffMs = 400; // 重试退避基数(按次递增: 400/800ms)
        UeRelayServer _ueRelay;
        Channel<Frame> _relayChannel;         // 单消费者 FIFO: 保帧序 + 隔离慢 I/O(下载), 不堵网关收循环
        CancellationTokenSource _relayCts;
        // 出站 JSON: 匿名对象序列化, 自动转义 Windows 路径反斜杠; 松弛编码令中文可读
        static readonly JsonSerializerOptions _jsonOpt = new JsonSerializerOptions
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        readonly struct Frame
        {
            public readonly string Type, Text, AudioUrl;
            public Frame(string type, string text, string audioUrl) { Type = type; Text = text; AudioUrl = audioUrl; }
        }

        // ---- 运行时 ----
        WaveInEvent _waveIn;
        volatile SileroVad _vad;
        static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        readonly List<short> _pending = new List<short>();     // 未凑满 512 的余量
        readonly Queue<short[]> _prePad = new Queue<short[]>(); // 句首预缓冲
        readonly List<short> _utter = new List<short>();       // 当前这句
        readonly object _audioLock = new object();             // 保护 _pending/_prePad/_utter(采集线程 vs UI 线程重置)
        bool _speaking = false;
        int _speechCount = 0, _redeem = 0;
        bool _interruptSent = false;
        volatile bool _active = false;   // "应当在录音": 区分主动 Stop(false) 与故障中断(true 时才自动恢复)

        // ---- 稳定性: 看门狗(采集停滞自动重启) + 长静音重置(防 VAD 状态漂移导致"听不到") ----
        System.Windows.Forms.Timer _watchdog;
        volatile int _frameCounter;      // 每处理一帧 +1; 看门狗据此判断采集线程是否还活着
        int _wdLastCount;
        int _wdTicks;                    // 看门狗 tick 计数(控制心跳日志频率)
        float _peakProb;                 // 一段时间内的峰值说话概率(心跳日志用)
        int _idleSilence = 0;            // 未说话时的连续静音帧数
        const int IdleResetFrames = 937; // 连续静音 ~30s 后重置一次 VAD 内部状态(Silero v5 本为流式常驻; 放宽后仅作冗余保险, NaN 由 Predict 守卫即时处理)
        volatile int _warmupFramesLeft;  // 任一次 VAD 重置后, 头几帧临时降低开口阈值, 防冷状态吞开口
        volatile int _zeroFrames;        // 连续"近全零"输入帧数(设备被静音/选错设备/独占时用于兜底检测)
        const int ZeroInputFrames = 157; // 近全零累计 ~5s → 判为设备级静音, 记日志并温和重开

        // 断句参数(可在界面实时调整, 录音中改也立即生效)
        volatile float _posThreshold = PosThresholdDefault;
        volatile float _negThreshold = NegThresholdDefault;
        volatile int _minSpeechFrames = MinSpeechFramesDefault;
        volatile int _interruptFrames = InterruptFramesDefault;
        volatile int _redemptionFrames = RedemptionFramesDefault;
        volatile int _prePadFrames = PrePadFramesDefault;
        string _gateway = "http://127.0.0.1:9890";
        bool _loadingParams;   // LoadParams 期间抑制 SaveParams 回写(避免加载时反复落盘)

        // ---- bot 说话窗口(打断门控): 只在数字人(估计)正在说话的时段内允许发 /interrupt ----
        // 收到 WS bot 帧(网关合成好回答的时刻)就开一个窗口 = 音频时长 + 余量; 窗口外说话不打断。
        // 纯客户端估计, UE 无需任何改动。
        volatile bool _gateInterrupt = false;        // 门控开关(默认关: 网关监控已证打断零误触; 开门控会把打断绑死在WS上, 反而有丢打断风险)
        long _botSpeakUntilMs = 0;                   // 窗口截止(Environment.TickCount64 毫秒), 跨线程用 Interlocked 读写
        const double BotTailSeconds = 2.0;           // 余量: 覆盖 UE 下载/起播延迟与网络抖动

        // 版本号: 由 CI 用 -p:InformationalVersion=1.0.<构建号>+<短sha>.<日期> 写入程序集(见 build.yml)。
        // 本地无参编译时默认 1.0.0。用于标题栏/启动日志/排错时区分是哪一版。
        static string _verFull;
        static string VersionFull()
        {
            if (_verFull != null) return _verFull;
            string v = "dev";
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                var info = System.Reflection.CustomAttributeExtensions
                    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(info)) v = info;
                else v = asm.GetName().Version?.ToString() ?? "dev";
            }
            catch { }
            _verFull = v;
            return v;
        }
        // 短版(去掉 +短sha.日期 的构建元数据), 给标题栏用。
        static string VersionShort()
        {
            string f = VersionFull();
            int plus = f.IndexOf('+');
            return plus > 0 ? f.Substring(0, plus) : f;
        }

        public MainForm()
        {
            // 布局按 96 DPI(标准)像素坐标编写; 声明后 WinForms 会在高 DPI 显示器上按比例整体放大所有控件
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "顾炎武数字人-麦克风和字幕  v" + VersionShort();
            Width = 600; Height = 660;
            MinimumSize = new Size(600, 660);   // 低于此会裁到日志; 放大则日志区跟着变大
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            _loadingParams = true;   // 抑制构造期(BuildUi/LoadDevices 设初值)的回写; 由 LoadParams 的 finally 释放
            BuildUi();
            LoadDevices();
            LoadParams();   // 恢复上次保存的设置(断句参数/麦克风设备/网关/字幕开关等), 无配置则用默认值
            PreloadVad();   // 启动即后台加载+预热 VAD, 避免首次开始时冷启动丢首句

            // 桌面悬浮字幕窗(滚动记录); 字幕内容全部来自 WS(/ue_ws), 与 UE 同源
            _subtitle = new SubtitleForm();
            _subtitle.OnHidden = () => { if (chkSubtitle != null) chkSubtitle.Checked = false; };
            _ws = new WsClient(OnWsFrame, Log);

            // UE 音频本地中转: 内置 WS 服务器 + 单消费者转发 worker(FIFO 保帧序, bot 下载不堵网关收循环)
            _ueRelay = new UeRelayServer(Log);
            _relayChannel = Channel.CreateUnbounded<Frame>(
                new UnboundedChannelOptions { SingleReader = true });
            _relayCts = new CancellationTokenSource();
            _ = RelayWorker(_relayCts.Token);
        }

        // WS 帧驱动字幕: user=访客提问(灰), bot=顾炎武回答(金); interrupt=网关向UE推送的打断(计数+日志, 用于监控误触多不多)
        int _wsInterruptCount;
        void OnWsFrame(string type, string text, string audioUrl)
        {
            // 转发给同机 UE(FIFO worker 处理: user/interrupt 原样, bot 先下载落盘再带本地路径转发)。
            // 只入队非阻塞, 不在此等待下载, 保持网关收循环热。
            _relayChannel?.Writer.TryWrite(new Frame(type, text, audioUrl));

            if (type == "user") _subtitle?.AddUser(text);
            else if (type == "bot")
            {
                _subtitle?.AddBot(text);
                OpenBotSpeakingWindow(text, audioUrl);   // 数字人开始(即将)说话 → 开打断窗口
            }
            else if (type == "interrupt")
            {
                Interlocked.Exchange(ref _botSpeakUntilMs, 0);   // 网关已下发打断, 视为已停播, 关窗口
                _wsInterruptCount++;
                Log($"[WS·打断 #{_wsInterruptCount}] 网关→UE 推送打断帧" + (string.IsNullOrWhiteSpace(text) ? "" : " : " + text));
            }
        }

        // 收到 bot 帧: 先用文本长度即时开一个粗略窗口(零延迟, 防估计期间的空档), 再异步用 WAV 头精修时长。
        void OpenBotSpeakingWindow(string text, string audioUrl)
        {
            double textSec = EstimateSecondsFromText(text);
            SetBotWindow(textSec);   // 即时粗窗口(零延迟)
            if (string.IsNullOrWhiteSpace(audioUrl)) return;
            Task.Run(async () =>
            {
                double wavSec = await EstimateSecondsFromWav(audioUrl);
                // 取二者较大: WAV 头偶尔非标准会算短; 宁可估长(只是晚点关窗口, 无害), 绝不估短(会漏掉真打断)。
                SetBotWindow(Math.Max(wavSec, textSec));
            });
        }

        void SetBotWindow(double speakSeconds)
        {
            long until = Environment.TickCount64 + (long)((speakSeconds + BotTailSeconds) * 1000);
            Interlocked.Exchange(ref _botSpeakUntilMs, until);
        }

        // 中文 TTS(语速1.2)约 4~5 字/秒; 给个下限防太短。仅作兜底估计。
        static double EstimateSecondsFromText(string text)
            => Math.Max(1.5, (text?.Length ?? 0) / 4.5);

        // 只拉 WAV 头(Range 44 字节)算时长: duration ≈ (总字节-44)/byteRate。失败返回 <=0 表示用文本估计。
        async Task<double> EstimateSecondsFromWav(string url)
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 43);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                byte[] head = await resp.Content.ReadAsByteArrayAsync();
                if (head.Length < 44) return -1;
                int byteRate = BitConverter.ToInt32(head, 28);         // 采样率*声道*位深/8
                if (byteRate <= 0) return -1;
                long total = resp.Content.Headers.ContentRange?.Length      // 206: Content-Range 带总长
                             ?? resp.Content.Headers.ContentLength ?? -1;   // 200(不支持Range): 整体长度
                if (total <= 44) return -1;
                return (total - 44) / (double)byteRate;
            }
            catch { return -1; }
        }

        // ---- UE 中转 worker: 单消费者 FIFO 消费网关帧, 转发给同机 UE ----
        // user/interrupt 立即原样转发; bot 串行做"下载→落盘→校验→剪枝→转发(本地路径)"。
        // 串行保证帧序, 且落盘/剪枝天然不重叠。
        async Task RelayWorker(CancellationToken ct)
        {
            try
            {
                var reader = _relayChannel.Reader;
                while (await reader.WaitToReadAsync(ct))
                    while (reader.TryRead(out var f))
                        await RelayOne(f);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("[UE中转] worker 结束 " + ex.Message); }
        }

        async Task RelayOne(Frame f)
        {
            try
            {
                if (f.Type == "bot")
                {
                    // UE 不能下 URL: 本工具下载到 D:\voice, 校验成功后把本地路径发给 UE。
                    string path = string.IsNullOrWhiteSpace(f.AudioUrl) ? null : await DownloadAndSave(f.AudioUrl);
                    // 发 Windows 原生路径 D:\voice\x.wav; STJ 自动转义为线上 "D:\\voice\\x.wav"(UE JSON 解析后即单个 \)。勿手工再转义。
                    string json = BuildFrame(new { type = "bot", text = f.Text ?? "", audio_path = path });
                    _ueRelay.Broadcast(json);
                    Log("[转发UE] " + json);   // 打印发给 UE 的完整帧原文(回答字幕+音频路径), 便于对接排错
                    // path==null(TTS失败或下载/校验失败): UE 沿用现有 null 行为, 只出字幕不播音。
                }
                else if (f.Type == "user")
                {
                    string json = BuildFrame(new { type = "user", text = f.Text ?? "" });
                    _ueRelay.Broadcast(json);
                    Log("[转发UE] " + json);   // 提问字幕帧原文
                }
                else if (f.Type == "interrupt")
                {
                    string json = BuildFrame(new { type = "interrupt" });
                    _ueRelay.Broadcast(json);
                    Log("[转发UE] " + json);   // 打断帧原文 {"type":"interrupt"}
                }
            }
            catch (Exception ex) { Log("[UE中转] 转发失败 " + ex.Message); }
        }

        // 匿名对象 → JSON; STJ 自动把 D:\voice\x.wav 转义成 "D:\\voice\\x.wav"(UE 侧 JSON 解析后即单个 \, 勿手工再转义)。
        static string BuildFrame(object o) => JsonSerializer.Serialize(o, _jsonOpt);

        // 下载 audio_url 到 D:\voice\{id}.wav: 原子落盘(.tmp→Move) + 按 Content-Length 校验 + 剪到最新20。
        // 网络/校验任一步失败按退避重试, 共最多 DownloadAttempts 次(避免瞬时抖动漏音); 全失败返回 null。
        async Task<string> DownloadAndSave(string url)
        {
            string aid = url.Substring(url.LastIndexOf('/') + 1);   // 形如 1785233673-7.wav
            if (string.IsNullOrWhiteSpace(aid)) aid = "audio.wav";
            if (!aid.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) aid += ".wav";
            string finalPath = Path.Combine(SaveDir, aid);
            string tmpPath = finalPath + ".tmp";

            for (int attempt = 1; attempt <= DownloadAttempts; attempt++)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    Directory.CreateDirectory(SaveDir);   // D:\voice 已建; 兜底防目录缺失
                    using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception($"HTTP {(int)resp.StatusCode}");
                    long? expect = resp.Content.Headers.ContentLength;
                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync();

                    // 校验: 有 Content-Length 则须完全一致; 无则至少大于 WAV 头(44 字节)
                    if (expect.HasValue ? bytes.Length != expect.Value : bytes.Length <= 44)
                        throw new Exception($"校验失败 收到{bytes.Length}B 期望{(expect?.ToString() ?? ">44")}");

                    await File.WriteAllBytesAsync(tmpPath, bytes);
                    File.Move(tmpPath, finalPath, overwrite: true);   // 原子替换, UE 不会读到半文件
                    sw.Stop();
                    Log($"[拉取] {aid} {bytes.Length}B 用时 {sw.ElapsedMilliseconds}ms" + (attempt > 1 ? $" (第{attempt}次成功)" : ""));
                    PruneOld();
                    return finalPath;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    if (attempt < DownloadAttempts)
                    {
                        int backoff = DownloadRetryBackoffMs * attempt;   // 递增退避: 400/800ms
                        Log($"[拉取重试] {aid} 第{attempt}次失败: {ex.Message} ({backoff}ms 后重试)");
                        try { await Task.Delay(backoff); } catch { }
                    }
                    else
                    {
                        Log($"[拉取失败] {aid} 已重试{DownloadAttempts}次仍失败: {ex.Message}");
                    }
                }
            }
            return null;
        }

        // D:\voice 只留最新 KeepRecent 个 wav; 超出的按修改时间从旧到新删(各自 try/catch, UE 正占用的跳过不致命)。
        void PruneOld()
        {
            try
            {
                var old = new DirectoryInfo(SaveDir).GetFiles("*.wav")
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .Skip(KeepRecent);
                foreach (var fi in old)
                    try { fi.Delete(); } catch { }   // 刚写的最新必留; 删不掉(被占用)不致命, 下轮再删
            }
            catch (Exception ex) { Log("[剪枝] " + ex.Message); }
        }

        // http(s)://host:port → ws(s)://host:port/ue_ws
        static string ToWsUrl(string http)
        {
            string u = (http ?? "").Trim().TrimEnd('/');
            if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + u.Substring(8) + "/ue_ws";
            if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + u.Substring(7) + "/ue_ws";
            return "ws://" + u + "/ue_ws";
        }

        // (重新)按当前网关地址连 WS; 幂等, 可重复调用
        void EnsureWs()
        {
            try { _ws?.Start(ToWsUrl(txtGateway.Text)); } catch (Exception ex) { Log("[字幕] 启动失败 " + ex.Message); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Log("[版本] v" + VersionFull());   // 启动即打版本, 现场/排错时区分是哪一版
            try { if (chkSubtitle.Checked) _subtitle.Show(); }
            catch (Exception ex) { Log("[字幕窗显示失败] " + ex.Message); }
            EnsureWs();   // 一启动就连 WS, 字幕随时可收(不依赖是否点了"开始")
            _ueRelay.Start(RelayPort);   // 内置 WS 服务器, 供同机 UE 连接接收帧
        }

        // 后台预加载并预热 VAD, 之后 start/stop 复用同一"已热"实例
        void PreloadVad()
        {
            Task.Run(() =>
            {
                try
                {
                    string model = Path.Combine(AppContext.BaseDirectory, "silero_vad_v5.onnx");
                    var vad = new SileroVad(model);
                    vad.Warmup();
                    if (_vad == null) { _vad = vad; Log("[就绪] VAD 已加载并预热, 可以开始"); }
                    else vad.Dispose();   // Start 已抢先创建, 丢弃这个
                }
                catch (Exception ex) { Log("[VAD 预加载失败] " + ex.Message); }
            });
        }

        void BuildUi()
        {
            var lblDev = new Label { Text = "麦克风设备:", Left = 16, Top = 20, Width = 80 };
            cboDevice = new ComboBox { Left = 100, Top = 16, Width = 470, DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            cboDevice.SelectedIndexChanged += (s, e) => SaveParams();   // 记住选中的麦克风(按名字)

            var lblGw = new Label { Text = "网关地址:", Left = 16, Top = 56, Width = 80 };
            txtGateway = new TextBox { Left = 100, Top = 52, Width = 470, Text = _gateway, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            txtGateway.TextChanged += (s, e) => SaveParams();   // 记住网关地址

            btnStart = new Button { Text = "▶ 开始", Left = 16, Top = 86, Width = 150, Height = 30, BackColor = Color.FromArgb(76, 175, 80), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            btnStop = new Button { Text = "■ 停止", Left = 176, Top = 86, Width = 150, Height = 30, BackColor = Color.FromArgb(200, 70, 70), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Enabled = false };
            btnStart.Click += (s, e) => Start();
            btnStop.Click += (s, e) => Stop();

            chkSubtitle = new CheckBox { Left = 340, Top = 78, Width = 240, Height = 22, Text = "显示桌面字幕", Checked = true };
            chkSubtitle.CheckedChanged += (s, e) =>
            {
                SaveParams();   // 记住字幕开关(即使 _subtitle 尚未创建也先落盘)
                if (_subtitle == null) return;
                try
                {
                    if (chkSubtitle.Checked) { _subtitle.Show(); _subtitle.BringToFront(); }
                    else { _subtitle.SaveSettings(); _subtitle.Hide(); }
                }
                catch (Exception ex) { Log("[字幕窗切换失败] " + ex.Message); }
            };

            chkGate = new CheckBox { Left = 340, Top = 102, Width = 240, Height = 22, Text = "仅数字人说话时才打断", Checked = false };
            chkGate.CheckedChanged += (s, e) => { _gateInterrupt = chkGate.Checked; SaveParams(); };

            // ---- 断句参数分组(录音中也可实时调; 每行: 名称 + 数值 + 说明) ----
            var grp = new GroupBox { Text = "断句参数（测试时可实时调整，改完立即生效）", Left = 16, Top = 128, Width = 554, Height = 208, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

            var lblPos = new Label { Text = "开口阈值(灵敏度):", Left = 12, Top = 30, Width = 120, Parent = grp };
            numThreshold = new NumericUpDown { Left = 138, Top = 26, Width = 76, DecimalPlaces = 2, Increment = 0.05M, Minimum = 0.30M, Maximum = 0.90M, Value = (decimal)PosThresholdDefault, Parent = grp };
            new Label { Text = "越大越不易被噪声误触发", Left = 224, Top = 30, Width = 200, ForeColor = Color.Gray, Parent = grp };

            var lblNeg = new Label { Text = "静音阈值:", Left = 12, Top = 60, Width = 120, Parent = grp };
            numNeg = new NumericUpDown { Left = 138, Top = 56, Width = 76, DecimalPlaces = 2, Increment = 0.05M, Minimum = 0.10M, Maximum = 0.60M, Value = (decimal)NegThresholdDefault, Parent = grp };
            new Label { Text = "低于此概率才算静音(用于断句)", Left = 224, Top = 60, Width = 300, ForeColor = Color.Gray, Parent = grp };

            var lblRedeem = new Label { Text = "结束静音(ms):", Left = 12, Top = 90, Width = 120, Parent = grp };
            numRedeemMs = new NumericUpDown { Left = 138, Top = 86, Width = 76, Increment = 50, Minimum = 200, Maximum = 2000, Value = (decimal)Math.Round(RedemptionFramesDefault * MsPerFrame / 50) * 50, Parent = grp };
            new Label { Text = "静音多久算“说完”，被切太早就调大", Left = 224, Top = 90, Width = 300, ForeColor = Color.Gray, Parent = grp };

            var lblMinSp = new Label { Text = "最短语音(ms):", Left = 12, Top = 120, Width = 120, Parent = grp };
            numMinSpeechMs = new NumericUpDown { Left = 138, Top = 116, Width = 76, Increment = 30, Minimum = 30, Maximum = 800, Value = (decimal)Math.Round(MinSpeechFramesDefault * MsPerFrame / 10) * 10, Parent = grp };
            new Label { Text = "短于此长度视为噪声丢弃", Left = 224, Top = 120, Width = 300, ForeColor = Color.Gray, Parent = grp };

            var lblPrePad = new Label { Text = "句首预留(ms):", Left = 12, Top = 150, Width = 120, Parent = grp };
            numPrePadMs = new NumericUpDown { Left = 138, Top = 146, Width = 76, Increment = 30, Minimum = 0, Maximum = 400, Value = (decimal)Math.Round(PrePadFramesDefault * MsPerFrame / 10) * 10, Parent = grp };
            new Label { Text = "句首多带一点音频，防吞字", Left = 224, Top = 150, Width = 300, ForeColor = Color.Gray, Parent = grp };

            var lblInt = new Label { Text = "打断所需语音(ms):", Left = 12, Top = 180, Width = 120, Parent = grp };
            numInterruptMs = new NumericUpDown { Left = 138, Top = 176, Width = 76, Increment = 30, Minimum = 100, Maximum = 1000, Value = (decimal)Math.Round(InterruptFramesDefault * MsPerFrame / 10) * 10, Parent = grp };
            new Label { Text = "讲话超过此时长才打断数字人，调大防误触", Left = 224, Top = 180, Width = 320, ForeColor = Color.Gray, Parent = grp };

            var btnReset = new Button { Text = "恢复默认", Left = 448, Top = 22, Width = 90, Height = 28, FlatStyle = FlatStyle.Flat, Anchor = AnchorStyles.Top | AnchorStyles.Right, Parent = grp };

            // 实时生效(并落盘记住, 下次启动自动恢复)
            numThreshold.ValueChanged += (s, e) => { _posThreshold = (float)numThreshold.Value; SaveParams(); };
            numNeg.ValueChanged += (s, e) => { _negThreshold = (float)numNeg.Value; SaveParams(); };
            numRedeemMs.ValueChanged += (s, e) => { _redemptionFrames = MsToFrames((int)numRedeemMs.Value, 1); SaveParams(); };
            numMinSpeechMs.ValueChanged += (s, e) => { _minSpeechFrames = MsToFrames((int)numMinSpeechMs.Value, 1); SaveParams(); };
            numPrePadMs.ValueChanged += (s, e) => { _prePadFrames = MsToFrames((int)numPrePadMs.Value, 0); SaveParams(); };
            numInterruptMs.ValueChanged += (s, e) => { _interruptFrames = MsToFrames((int)numInterruptMs.Value, 1); SaveParams(); };
            btnReset.Click += (s, e) =>
            {
                numThreshold.Value = (decimal)PosThresholdDefault;
                numNeg.Value = (decimal)NegThresholdDefault;
                numRedeemMs.Value = (decimal)(Math.Round(RedemptionFramesDefault * MsPerFrame / 50) * 50);
                numMinSpeechMs.Value = (decimal)(Math.Round(MinSpeechFramesDefault * MsPerFrame / 10) * 10);
                numPrePadMs.Value = (decimal)(Math.Round(PrePadFramesDefault * MsPerFrame / 10) * 10);
                numInterruptMs.Value = (decimal)(Math.Round(InterruptFramesDefault * MsPerFrame / 10) * 10);
                Log("[参数] 已恢复默认");
            };

            lblStatus = new Label { Left = 16, Top = 344, Width = 554, Height = 24, Text = "状态: 待机", ForeColor = Color.DimGray, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

            txtLog = new TextBox { Left = 16, Top = 372, Width = 554, Height = 210, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(30, 30, 30), ForeColor = Color.Gainsboro, Font = new Font("Consolas", 9f), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };

            Controls.AddRange(new Control[] { lblDev, cboDevice, lblGw, txtGateway, btnStart, btnStop, chkSubtitle, chkGate, grp, lblStatus, txtLog });
        }

        // 毫秒 → 帧数(每帧 32ms), 最少 min 帧
        static int MsToFrames(int ms, int min) => Math.Max(min, (int)Math.Round(ms / MsPerFrame));

        // ---- 设置持久化: %LOCALAPPDATA%\GuyanwuMic\params.cfg ----
        // 不同话筒信号强弱不同, 开口阈值等需按话筒手动调; 连同选中的麦克风/网关/字幕开关一并记住, 重启自动恢复(不写死默认值)。
        static string ParamCfgPath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GuyanwuMic");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "params.cfg");
        }

        // 从 "序号: 设备名" 里取出设备名(按名字记, 序号会随系统枚举变动而漂移)
        static string DeviceName(string item)
        {
            if (string.IsNullOrEmpty(item)) return "";
            int c = item.IndexOf(": ", StringComparison.Ordinal);
            return c >= 0 ? item.Substring(c + 2) : item;
        }

        void SaveParams()
        {
            if (_loadingParams) return;
            try
            {
                string dev = cboDevice.SelectedItem != null ? DeviceName(cboDevice.SelectedItem.ToString()) : "";
                File.WriteAllText(ParamCfgPath(),
                    $"pos={numThreshold.Value:0.##}\nneg={numNeg.Value:0.##}\n" +
                    $"redeem_ms={(int)numRedeemMs.Value}\nminspeech_ms={(int)numMinSpeechMs.Value}\n" +
                    $"prepad_ms={(int)numPrePadMs.Value}\ninterrupt_ms={(int)numInterruptMs.Value}\n" +
                    $"device={dev}\ngateway={txtGateway.Text.Trim()}\n" +
                    $"subtitle={(chkSubtitle.Checked ? 1 : 0)}\ngate={(chkGate.Checked ? 1 : 0)}\n");
            }
            catch { }
        }

        // 夹到控件允许范围内再赋值(否则 NumericUpDown.Value 越界会抛异常)
        static void SetNud(NumericUpDown n, decimal v) => n.Value = Math.Min(n.Maximum, Math.Max(n.Minimum, v));

        void LoadParams()
        {
            try
            {
                string path = ParamCfgPath();
                if (!File.Exists(path)) return;
                _loadingParams = true;   // 加载期间设控件值会触发各 Changed 事件, 抑制其回写落盘
                foreach (var line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "pos": if (decimal.TryParse(v, out var p)) SetNud(numThreshold, p); break;
                        case "neg": if (decimal.TryParse(v, out var ng)) SetNud(numNeg, ng); break;
                        case "redeem_ms": if (decimal.TryParse(v, out var rd)) SetNud(numRedeemMs, rd); break;
                        case "minspeech_ms": if (decimal.TryParse(v, out var mn)) SetNud(numMinSpeechMs, mn); break;
                        case "prepad_ms": if (decimal.TryParse(v, out var pp)) SetNud(numPrePadMs, pp); break;
                        case "interrupt_ms": if (decimal.TryParse(v, out var it)) SetNud(numInterruptMs, it); break;
                        case "device":   // 按设备名匹配选回同一只麦; 找不到则保留默认(第0个), 避免选错设备
                            for (int idx = 0; idx < cboDevice.Items.Count; idx++)
                                if (DeviceName(cboDevice.Items[idx].ToString()) == v) { cboDevice.SelectedIndex = idx; break; }
                            break;
                        case "gateway": if (v.Length > 0) txtGateway.Text = v; break;
                        case "subtitle": chkSubtitle.Checked = v == "1"; break;
                        case "gate": chkGate.Checked = v == "1"; break;
                    }
                }
            }
            catch { }
            finally { _loadingParams = false; }
            // 同步到运行时字段(加载值若与默认相同, Changed 事件不触发, 故显式应用一次)
            _posThreshold = (float)numThreshold.Value;
            _negThreshold = (float)numNeg.Value;
            _redemptionFrames = MsToFrames((int)numRedeemMs.Value, 1);
            _minSpeechFrames = MsToFrames((int)numMinSpeechMs.Value, 1);
            _prePadFrames = MsToFrames((int)numPrePadMs.Value, 0);
            _interruptFrames = MsToFrames((int)numInterruptMs.Value, 1);
            _gateInterrupt = chkGate.Checked;
        }


        void LoadDevices()
        {
            cboDevice.Items.Clear();
            int n = WaveInEvent.DeviceCount;
            if (n == 0) { cboDevice.Items.Add("(未检测到麦克风)"); cboDevice.SelectedIndex = 0; return; }
            for (int i = 0; i < n; i++)
            {
                var cap = WaveInEvent.GetCapabilities(i);
                cboDevice.Items.Add($"{i}: {cap.ProductName}");
            }
            cboDevice.SelectedIndex = 0;
        }

        void Start()
        {
            if (cboDevice.SelectedIndex < 0 || WaveInEvent.DeviceCount == 0)
            { MessageBox.Show("没有可用的麦克风设备"); return; }

            _gateway = txtGateway.Text.Trim().TrimEnd('/');
            EnsureWs();   // 若网关地址改过, 让字幕 WS 指向新地址

            // 复用后台预热好的 VAD; 若还没就绪则同步加载+预热(仍避免冷启动丢首句)
            if (_vad == null)
            {
                try
                {
                    string model = Path.Combine(AppContext.BaseDirectory, "silero_vad_v5.onnx");
                    var vad = new SileroVad(model);
                    vad.Warmup();
                    _vad = vad;
                }
                catch (Exception ex) { MessageBox.Show("加载 VAD 模型失败: " + ex.Message); return; }
            }

            ResetVadState();

            if (!OpenWaveIn()) return;
            _active = true;
            _wdLastCount = _frameCounter;
            EnsureWatchdog();

            btnStart.Enabled = false; btnStop.Enabled = true;
            cboDevice.Enabled = false; txtGateway.Enabled = false;   // 断句参数保持可调, 方便边说边调
            SetStatus("正在聆听… (自动对话)", Color.SeaGreen);
            Log("=== 开始监听: " + cboDevice.SelectedItem + " → " + _gateway + " ===");
        }

        // 打开麦克风采集; 成功返回 true。Start 与看门狗/故障恢复共用。
        // silent=true: 失败只记日志(自动恢复路径; 绝不弹 MessageBox, 否则会阻塞 UI 消息循环冻结看门狗 Timer)。
        bool OpenWaveIn(bool silent = false)
        {
            try
            {
                var wi = new WaveInEvent
                {
                    DeviceNumber = cboDevice.SelectedIndex,
                    WaveFormat = new WaveFormat(SileroVad.SampleRate, 16, 1),
                    BufferMilliseconds = 32,
                    NumberOfBuffers = 6   // 加大缓冲, 抗首帧处理抖动, 不丢音
                };
                wi.DataAvailable += OnData;
                wi.RecordingStopped += OnRecordingStopped;   // 设备错误/掉线时即时恢复(见 OnRecordingStopped)
                wi.StartRecording();
                _waveIn = wi;
                return true;
            }
            catch (Exception ex)
            {
                if (silent) { Log("[打开麦克风失败] " + ex.Message); }
                else MessageBox.Show("打开麦克风失败: " + ex.Message);
                return false;
            }
        }

        // 采集因设备错误/掉线而停止(NAudio 经构造时捕获的 SynchronizationContext 投递到 UI 线程)。
        // 主动 Stop() 也会触发本事件(Exception==null), 故用 _active + 实例比对判别, 不靠 Exception==null。
        void OnRecordingStopped(object sender, StoppedEventArgs e)
        {
            if (!_active) return;                              // 主动停止 → 忽略
            if (!ReferenceEquals(sender, _waveIn)) return;     // 看门狗已先重启 → 本事件针对旧实例, 忽略(解竞争)
            Log("[采集中断] " + (e?.Exception?.ToString() ?? "设备停止(无异常)"));
            try { _waveIn.DataAvailable -= OnData; _waveIn.RecordingStopped -= OnRecordingStopped; _waveIn.Dispose(); } catch { }
            _waveIn = null;
            ResetVadState();
            if (OpenWaveIn(silent: true)) { _wdLastCount = _frameCounter; SetStatus("正在聆听…(采集中断已自动恢复)", Color.SeaGreen); }
            else SetStatus("麦克风恢复失败, 请手动停止再开始", Color.Firebrick);
        }

        void EnsureWatchdog()
        {
            if (_watchdog == null)
            {
                _watchdog = new System.Windows.Forms.Timer { Interval = 3000 };
                _watchdog.Tick += Watchdog_Tick;
            }
            _watchdog.Start();
        }

        // 每 3s 检查采集是否还在产帧; 若停滞则自动重启麦克风(免去手动"停止→开始")
        void Watchdog_Tick(object sender, EventArgs e)
        {
            if (_waveIn == null) return;
            int delta = _frameCounter - _wdLastCount;
            if (delta == 0)
            {
                Log("[看门狗] 采集停滞(3s无新帧), 自动重启麦克风…");
                try { _waveIn.DataAvailable -= OnData; _waveIn.RecordingStopped -= OnRecordingStopped; _waveIn.StopRecording(); _waveIn.Dispose(); } catch { }
                _waveIn = null;
                ResetVadState();
                if (OpenWaveIn(silent: true)) SetStatus("正在聆听…(已自动恢复)", Color.SeaGreen);
                else SetStatus("麦克风恢复失败, 请手动停止再开始", Color.Firebrick);
            }
            else if (++_wdTicks % 2 == 0)   // 每 ~6s 打一条心跳, 便于判断"听不到"是采集停了还是VAD没识别
            {
                Log($"[心跳] 近6s 处理{delta}帧, 峰值prob={_peakProb:0.00} ({(_speaking ? "说话中" : "静默")})");
                _peakProb = 0f;
            }
            _wdLastCount = _frameCounter;
        }

        void Stop()
        {
            _active = false;
            _watchdog?.Stop();
            try { if (_waveIn != null) { _waveIn.DataAvailable -= OnData; _waveIn.RecordingStopped -= OnRecordingStopped; } _waveIn?.StopRecording(); _waveIn?.Dispose(); } catch { }
            _waveIn = null;
            ResetVadState();   // 保留 _vad 实例(已热), 仅重置其状态供下次复用
            btnStart.Enabled = true; btnStop.Enabled = false;
            cboDevice.Enabled = true; txtGateway.Enabled = true;
            SetStatus("已停止", Color.DimGray);
            Log("=== 停止监听 ===");
        }

        void ResetVadState()
        {
            lock (_audioLock) { _pending.Clear(); _prePad.Clear(); _utter.Clear(); }
            _speaking = false; _speechCount = 0; _redeem = 0; _interruptSent = false; _idleSilence = 0; _zeroFrames = 0;
            _vad?.ResetState();
            MarkVadReset();
        }

        // 任一次 VAD 状态重置后调用: 头 ~10 帧(~320ms)临时降低开口阈值, 防冷 LSTM 吞掉紧接着的开口。
        void MarkVadReset() => _warmupFramesLeft = 10;

        // 麦克风回调线程: 16bit PCM → 拆成 512 采样帧 → VAD。整个方法体在 _audioLock 内, 与 UI 线程的
        // ResetVadState()/重开互斥, 防跨线程改 _pending/_prePad/_utter 打死采集线程。
        void OnData(object sender, WaveInEventArgs e)
        {
            lock (_audioLock)
            {
                int count = e.BytesRecorded / 2;
                for (int i = 0; i < count; i++)
                    _pending.Add(BitConverter.ToInt16(e.Buffer, i * 2));

                while (_pending.Count >= SileroVad.FrameSamples)
                {
                    var sFrame = new short[SileroVad.FrameSamples];
                    var fFrame = new float[SileroVad.FrameSamples];
                    int maxAbs = 0;
                    for (int i = 0; i < SileroVad.FrameSamples; i++)
                    {
                        short s = _pending[i];
                        sFrame[i] = s;
                        fFrame[i] = AudioUtils.ToFloat(s);
                        int a = s < 0 ? -s : s;
                        if (a > maxAbs) maxAbs = a;
                    }
                    _pending.RemoveRange(0, SileroVad.FrameSamples);
                    _frameCounter++;   // 心跳: 供看门狗判断采集是否还活着
                    DetectSilentInput(maxAbs);   // 设备级静音兜底(帧照流但内容全零, 看门狗看不出来)
                    try { ProcessFrame(sFrame, fFrame); }
                    catch (Exception ex)
                    {
                        // 单帧推理异常不能让采集线程死掉(否则整体"听不到"直到手动重启): 自愈并继续
                        Log("[VAD 处理异常, 已自愈] " + ex.Message);
                        try { _vad?.ResetState(); } catch { }
                        MarkVadReset();
                        _speaking = false; _speechCount = 0; _redeem = 0; _interruptSent = false;
                        _utter.Clear(); _idleSilence = 0;
                    }
                }
            }
        }

        // 检测"设备在投递但内容近全零"(被静音/选错设备): 安静房间也有底噪(样本非零), 数字静音≈全零。
        // 仅诊断: 累计 ~5s 全零 → 记一条日志, 之后每 ~5s 再提醒一次。不自动重开——因为(a)重开同一设备
        // 修不了"选错设备/硬件静音"这类真实成因; (b)带强噪声门的 AEC 麦静音时也可能输出数字零, 自动重开
        // 反而会周期性打断正常采集。让用户据日志查设备是更安全的处置。
        void DetectSilentInput(int maxAbs)
        {
            if (maxAbs >= 8) { _zeroFrames = 0; return; }   // >约 −72dBFS: 有底噪, 正常
            if (++_zeroFrames < ZeroInputFrames) return;
            _zeroFrames = 0;   // 归零 → 若持续静音则每 ~5s 再提醒一次
            Log("[无声输入] 采集到的音频近全零已 ~5s: 麦克风可能被静音、选错了设备、或音量为0——请检查设备。");
        }

        void ProcessFrame(short[] sFrame, float[] fFrame)
        {
            float prob = _vad.Predict(fFrame);
            if (prob > _peakProb) _peakProb = prob;   // 心跳日志用
            if (_warmupFramesLeft > 0) _warmupFramesLeft--;   // 重置后灵敏度提升窗口倒计时

            // 预缓冲(始终滚动保留最近几帧, 作句首 padding)
            _prePad.Enqueue(sFrame);
            while (_prePad.Count > _prePadFrames) _prePad.Dequeue();

            if (!_speaking)
            {
                // 刚重置过 VAD → 冷 LSTM 会低估开口概率, 头几帧临时降低阈值(下限守住 neg 之上防翻转), 防吞开口
                float floor = Math.Max(0.35f, _negThreshold + 0.05f);
                float effPos = _warmupFramesLeft > 0 ? Math.Max(_posThreshold - 0.15f, floor) : _posThreshold;
                if (prob >= effPos)
                {
                    _speaking = true; _speechCount = 1; _redeem = 0; _interruptSent = false;
                    _idleSilence = 0;
                    _utter.Clear();
                    foreach (var f in _prePad) _utter.AddRange(f);  // 含当前帧
                    Log($"[说话开始] prob={prob:0.00}");
                }
                else if (++_idleSilence >= IdleResetFrames)
                {
                    // 长时间静音: 定期重置 VAD 内部状态, 防长时间运行后概率漂移 → "听不到"
                    _idleSilence = 0;
                    try { _vad.ResetState(); } catch { }
                    MarkVadReset();
                    Log("[VAD] 长静音, 已重置内部状态(防漂移)");
                }
            }
            else
            {
                _idleSilence = 0;
                _utter.AddRange(sFrame);
                if (prob >= _posThreshold)
                {
                    _speechCount++; _redeem = 0;
                    if (!_interruptSent && _speechCount >= _interruptFrames)
                    {
                        _interruptSent = true;
                        bool botSpeaking = Environment.TickCount64 < Interlocked.Read(ref _botSpeakUntilMs);
                        if (!_gateInterrupt || botSpeaking)
                        {
                            Interlocked.Exchange(ref _botSpeakUntilMs, 0);   // 已打断, 关窗口(数字人停播)
                            SetStatus("检测到说话… (已打断数字人)", Color.DarkOrange);
                            Log($"[打断] 已发送 /interrupt (连续语音{_speechCount}帧≈{_speechCount * MsPerFrame:0}ms)");
                            _ = FireInterrupt();
                        }
                        else
                        {
                            Log($"[打断·忽略] 数字人未在说话, 不发打断 (连续语音{_speechCount}帧≈{_speechCount * MsPerFrame:0}ms)");
                        }
                    }
                }
                else if (prob < _negThreshold)
                {
                    _redeem++;
                    if (_redeem >= _redemptionFrames) EndUtterance();
                }
                else
                {
                    _redeem = 0;  // 中间地带视作仍在说, 不累计静音
                }

                if (_utter.Count >= MaxUtterSamples) { Log("[断句] 超长强制结束"); EndUtterance(); }
            }
        }

        void EndUtterance()
        {
            bool valid = _speechCount >= _minSpeechFrames && _utter.Count > 0;
            int speechFrames = _speechCount;
            double sec = _utter.Count / (double)SileroVad.SampleRate;
            short[] samples = valid ? _utter.ToArray() : null;
            _speaking = false; _speechCount = 0; _redeem = 0; _interruptSent = false;
            _utter.Clear();
            if (valid)
            {
                Log($"[断句] 结束: 时长{sec:0.0}s, 语音{speechFrames}帧");
                SetStatus("识别中…", Color.RoyalBlue);
                _ = UploadUtterance(samples);
            }
            else
            {
                Log($"[丢弃·过短] 语音{speechFrames}帧 < 最短{_minSpeechFrames}帧");
                SetStatus("正在聆听…", Color.SeaGreen);
            }
        }

        async Task FireInterrupt()
        {
            try
            {
                var r = await _http.PostAsync(_gateway + "/interrupt", new StringContent(""));
                Log($"[打断] 网关应答 {(int)r.StatusCode}");
            }
            catch (Exception ex) { Log("[打断·失败] " + ex.Message); }
        }

        async Task UploadUtterance(short[] samples)
        {
            try
            {
                byte[] wav = AudioUtils.BuildWav(samples, SileroVad.SampleRate);
                double sec = samples.Length / (double)SileroVad.SampleRate;
                Log($"[上传] {sec:0.0}s / {wav.Length} bytes");

                using var form = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(wav);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
                form.Add(fileContent, "file", "utt.wav");

                var resp = await _http.PostAsync(_gateway + "/voice_in", form);
                string body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode) { Log($"[网关错误 {(int)resp.StatusCode}] {body}"); SetStatus("正在聆听…", Color.SeaGreen); return; }

                // 简单解析 question / answer(避免引第三方 JSON 库)
                string q = ExtractJson(body, "question");
                string a = ExtractJson(body, "answer");
                if (string.IsNullOrWhiteSpace(q)) Log("[空识别] 未听清");
                else { Log("访客: " + q); if (!string.IsNullOrWhiteSpace(a)) Log("顾炎武: " + a); }
                // 字幕不在此处驱动: 由 WS(/ue_ws) 的 user/bot 帧实时更新(问题更早、答案与声音就绪对齐)
                SetStatus("正在聆听…", Color.SeaGreen);
            }
            catch (Exception ex) { Log("[上传失败] " + ex.Message); SetStatus("正在聆听…", Color.SeaGreen); }
        }

        // 极简 JSON 取值(值为字符串); 用于日志展示 + WsClient 解析帧的 type/text。
        public static string ExtractJson(string json, string key)
        {
            string pat = "\"" + key + "\"";
            int i = json.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return "";
            i = json.IndexOf(':', i + pat.Length);
            if (i < 0) return "";
            i++;
            while (i < json.Length && (json[i] == ' ' || json[i] == '\t')) i++;
            if (i >= json.Length || json[i] != '"') return "";
            i++;
            var sb = new StringBuilder();
            while (i < json.Length && json[i] != '"')
            {
                if (json[i] == '\\' && i + 1 < json.Length)
                {
                    i++;
                    sb.Append(json[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => json[i] });
                }
                else sb.Append(json[i]);
                i++;
            }
            return sb.ToString();
        }

        void SetStatus(string text, Color color)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetStatus(text, color))); return; }
            lblStatus.Text = "状态: " + text; lblStatus.ForeColor = color;
        }

        void Log(string line)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => Log(line))); return; }
            txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _active = false;
            try { SaveParams(); } catch { }   // 兜底: 退出前把当前断句参数落盘(逐次改动已存, 这里防漏)
            try { _watchdog?.Stop(); } catch { }
            try { _ws?.Stop(); } catch { }
            try { _relayCts?.Cancel(); _relayChannel?.Writer.TryComplete(); } catch { }
            try { _ueRelay?.Stop(); } catch { }
            try { _subtitle?.SaveSettings(); _subtitle?.Close(); _subtitle?.Dispose(); } catch { }
            try { if (_waveIn != null) { _waveIn.DataAvailable -= OnData; _waveIn.RecordingStopped -= OnRecordingStopped; } _waveIn?.StopRecording(); _waveIn?.Dispose(); _vad?.Dispose(); } catch { }
            base.OnFormClosing(e);
        }
    }
}
