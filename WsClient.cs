using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GuyanwuMic
{
    // 连接网关 /ue_ws, 接收 user/bot/interrupt 帧驱动桌面字幕; 断线自动每 2s 重连。
    public class WsClient
    {
        readonly Action<string, string, string> _onFrame;   // (type, text, audio_url)
        readonly Action<string> _log;
        CancellationTokenSource _cts;
        string _url;

        public WsClient(Action<string, string, string> onFrame, Action<string> log)
        {
            _onFrame = onFrame; _log = log;
        }

        public void Start(string url)
        {
            Stop();
            _url = url;
            _cts = new CancellationTokenSource();
            _ = RunLoop(_cts.Token);
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            _cts = null;
        }

        async Task RunLoop(CancellationToken ct)
        {
            var buf = new byte[16384];
            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(_url), ct);
                    _log?.Invoke("[字幕] 已连接 " + _url);
                    first = true;

                    var sb = new StringBuilder();
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        sb.Clear();
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                            if (r.MessageType == WebSocketMessageType.Close)
                            {
                                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct); } catch { }
                                break;
                            }
                            sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                        } while (!r.EndOfMessage);

                        if (sb.Length == 0) continue;
                        string msg = sb.ToString();
                        string type = MainForm.ExtractJson(msg, "type");
                        string text = MainForm.ExtractJson(msg, "text");
                        string audioUrl = MainForm.ExtractJson(msg, "audio_url");
                        if (!string.IsNullOrEmpty(type)) _onFrame?.Invoke(type, text, audioUrl);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (first) { _log?.Invoke("[字幕] 未连上: " + ex.Message + " (2s 后重试)"); first = false; }
                }

                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(2000, ct); } catch { break; }
            }
        }
    }
}
