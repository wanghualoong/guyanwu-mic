using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace GuyanwuMic
{
    // 桌面悬浮字幕窗(滚动记录, 全 owner-draw, 不含任何子控件):
    //   - 无边框置顶, 顶部标题条可拖动、右上角自绘关闭按钮(×)
    //   - 四边可缩放, 右键菜单调 透明度/字号/清空/隐藏
    //   - 内容来自 WS(/ue_ws): 访客提问(灰) + 顾炎武回答(金), 底部锚定, 每来一条自动显示最新
    // 注意: 刻意不使用子控件(RichTextBox/Panel/Button 等)。半透明分层窗口 + 高 DPI 下,
    //       子控件在 Show 时重挂父窗口会抛 Win32Exception(87)。owner-draw 规避该问题。
    public class SubtitleForm : Form
    {
        readonly struct Entry
        {
            public readonly string Text; public readonly Color Color; public readonly bool NewTurn;
            public Entry(string t, Color c, bool n) { Text = t; Color = c; NewTurn = n; }
        }

        readonly List<Entry> _entries = new List<Entry>();
        readonly object _lock = new object();
        const int MaxEntries = 200;

        float _fontPt = 24f;
        Color _userColor = Color.FromArgb(170, 176, 186);   // 访客: 灰(可在右键菜单里改)
        Color _botColor  = Color.FromArgb(255, 210, 120);   // 顾炎武: 暖金(可在右键菜单里改)
        readonly Color _bgColor   = Color.FromArgb(22, 24, 30);      // 深色底(靠 Opacity 透出桌面)
        readonly Color _barColor  = Color.FromArgb(38, 41, 50);      // 标题条略亮

        const string FontFamily = "Microsoft YaHei UI";

        bool _closeHot;         // 鼠标是否悬停在关闭按钮上
        bool _loadedCfg;

        public Action OnHidden;   // 用户点关闭/隐藏时通知主窗口取消勾选

        public SubtitleForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;   // 尺寸自己管; 字体用磅值随 DPI 缩放
            DoubleBuffered = true;
            BackColor = _bgColor;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(300, 120);
            Width = 820; Height = 260;
            Opacity = 0.85;

            BuildMenu();
            LoadSettings();
            ClampToScreen();
        }

        // ---- DPI 缩放(标题条/边框/关闭按钮用像素, 按显示器 DPI 放大) ----
        int S(int v) => (int)(v * DeviceDpi / 96.0);
        int Grip => S(8);
        int BarH => S(30);
        int CloseW => S(40);
        Rectangle CloseRect => new Rectangle(Width - Grip - CloseW, S(3), CloseW, BarH - S(6));

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!_loadedCfg)   // 无记忆配置时, 默认尺寸随 DPI 放大
            {
                float k = DeviceDpi / 96f;
                Width = (int)(820 * k);
                Height = (int)(260 * k);
                ClampToScreen();
            }
        }

        // ---- 右键菜单: 透明度 / 字号 / 清空 / 隐藏 ----
        void BuildMenu()
        {
            var menu = new ContextMenuStrip();

            var mOpacity = new ToolStripMenuItem("透明度");
            foreach (var p in new[] { 100, 85, 70, 55, 40, 25 })
            {
                int val = p;
                var mi = new ToolStripMenuItem(p + "%");
                mi.Click += (s, e) => { Opacity = val / 100.0; SaveSettings(); };
                mOpacity.DropDownItems.Add(mi);
            }

            var mFont = new ToolStripMenuItem("字号");
            foreach (var f in new (string, float)[] { ("小", 16f), ("中", 24f), ("大", 32f), ("特大", 42f) })
            {
                var pair = f;
                var mi = new ToolStripMenuItem(pair.Item1);
                mi.Click += (s, e) => { _fontPt = pair.Item2; Invalidate(); SaveSettings(); };
                mFont.DropDownItems.Add(mi);
            }

            var mClear = new ToolStripMenuItem("清空字幕");
            mClear.Click += (s, e) => { lock (_lock) _entries.Clear(); Invalidate(); };

            var mColor = new ToolStripMenuItem("字幕颜色");
            var mUserColor = new ToolStripMenuItem("访客文字颜色…");
            mUserColor.Click += (s, e) => { if (PickColor(ref _userColor)) { Invalidate(); SaveSettings(); } };
            var mBotColor = new ToolStripMenuItem("顾炎武文字颜色…");
            mBotColor.Click += (s, e) => { if (PickColor(ref _botColor)) { Invalidate(); SaveSettings(); } };
            var mColorReset = new ToolStripMenuItem("恢复默认颜色");
            mColorReset.Click += (s, e) =>
            {
                _userColor = Color.FromArgb(170, 176, 186);
                _botColor = Color.FromArgb(255, 210, 120);
                Invalidate(); SaveSettings();
            };
            mColor.DropDownItems.Add(mUserColor);
            mColor.DropDownItems.Add(mBotColor);
            mColor.DropDownItems.Add(new ToolStripSeparator());
            mColor.DropDownItems.Add(mColorReset);

            var mHide = new ToolStripMenuItem("隐藏字幕");
            mHide.Click += (s, e) => HideSubtitle();

            menu.Items.Add(mOpacity);
            menu.Items.Add(mFont);
            menu.Items.Add(mColor);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(mClear);
            menu.Items.Add(mHide);
            ContextMenuStrip = menu;
        }

        // 弹系统调色板改指定颜色; 选了返回 true
        bool PickColor(ref Color target)
        {
            using var dlg = new ColorDialog { Color = target, FullOpen = true, AnyColor = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) { target = dlg.Color; return true; }
            return false;
        }

        void HideSubtitle()
        {
            SaveSettings();
            Hide();
            OnHidden?.Invoke();
        }

        // ---- WS 帧驱动: 追加一条, 底部锚定显示最新 ----
        public void AddUser(string text) => AddEntry(text, _userColor, true);
        public void AddBot(string text)  => AddEntry(text, _botColor, false);

        void AddEntry(string text, Color color, bool newTurn)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string line = (newTurn ? "访客：" : "顾炎武：") + text;
            lock (_lock)
            {
                _entries.Add(new Entry(line, color, newTurn));
                if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
            }
            if (IsHandleCreated) { try { BeginInvoke((Action)Invalidate); } catch { } }
        }

        // ---- 绘制: 标题条 + 底部锚定的滚动记录 ----
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(_bgColor);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int barH = BarH, pad = S(14);
            int contentTop = barH + S(4);
            int contentH = Math.Max(1, Height - contentTop - pad);
            int w = Math.Max(1, Width - pad * 2);

            var flags = TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top
                        | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

            using var fBody = new Font(FontFamily, _fontPt);

            Entry[] items;
            lock (_lock) items = _entries.ToArray();

            // 内容区裁剪, 防止溢出画到标题条上
            var contentRect = new Rectangle(pad, contentTop, w, contentH);
            g.SetClip(contentRect);

            if (items.Length == 0)
            {
                using var fHint = new Font(FontFamily, _fontPt * 0.6f);
                TextRenderer.DrawText(g, "（字幕：等待对话…右键可调透明度/字号，拖动顶栏移动）", fHint,
                    contentRect, Color.FromArgb(90, 96, 106), flags);
            }
            else
            {
                int gap = S(6), turnGap = S(12);
                // 先量各条高度, 求总高
                int total = 0;
                var heights = new int[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    heights[i] = TextRenderer.MeasureText(g, items[i].Text, fBody, new Size(w, 0), flags).Height;
                    total += heights[i] + (i > 0 && items[i].NewTurn ? turnGap : gap);
                }
                // 底部锚定: 内容超高时顶部溢出(被裁剪), 始终露出最新
                int y = total > contentH ? contentTop + contentH - total : contentTop;
                for (int i = 0; i < items.Length; i++)
                {
                    if (i > 0) y += items[i].NewTurn ? turnGap : gap;
                    TextRenderer.DrawText(g, items[i].Text, fBody,
                        new Rectangle(pad, y, w, heights[i]),
                        items[i].NewTurn ? _userColor : _botColor, flags);   // 颜色按角色实时取, 改设置立即全部生效
                    y += heights[i];
                }
            }
            g.ResetClip();

            // 标题条
            using (var bar = new SolidBrush(_barColor))
                g.FillRectangle(bar, 0, 0, Width, barH);
            using (var fBar = new Font(FontFamily, 9f))
                TextRenderer.DrawText(g, "顾炎武字幕 · 拖动此处移动，右键设置", fBar,
                    new Rectangle(S(8), 0, Width - CloseW - S(16), barH),
                    Color.FromArgb(150, 156, 166),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);

            // 关闭按钮
            var cr = CloseRect;
            if (_closeHot)
                using (var hot = new SolidBrush(Color.FromArgb(200, 70, 70)))
                    g.FillRectangle(hot, cr);
            using (var fX = new Font("Segoe UI", 12f, FontStyle.Bold))
                TextRenderer.DrawText(g, "×", fX, cr, Color.Gainsboro,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

        // ---- 关闭按钮命中 / 悬停(标题条其余区域交给 WM_NCHITTEST 的 HTCAPTION 原生拖动) ----
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && CloseRect.Contains(e.Location))
            {
                HideSubtitle();
                return;
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool hot = CloseRect.Contains(e.Location);
            if (hot != _closeHot) { _closeHot = hot; Invalidate(CloseRect); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            if (_closeHot) { _closeHot = false; Invalidate(CloseRect); }
            base.OnMouseLeave(e);
        }

        // ---- 边缘缩放 + 标题条拖动: WM_NCHITTEST ----
        const int WM_NCHITTEST = 0x0084;
        const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
                  HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                int lp = m.LParam.ToInt32();
                var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int grip = Grip;
                bool left = p.X <= grip, right = p.X >= Width - grip;
                bool top = p.Y <= grip, bottom = p.Y >= Height - grip;
                int ht = HTCLIENT;
                if (top && left) ht = HTTOPLEFT;
                else if (top && right) ht = HTTOPRIGHT;
                else if (bottom && left) ht = HTBOTTOMLEFT;
                else if (bottom && right) ht = HTBOTTOMRIGHT;
                else if (left) ht = HTLEFT;
                else if (right) ht = HTRIGHT;
                else if (top) ht = HTTOP;
                else if (bottom) ht = HTBOTTOM;
                else if (p.Y < BarH && !CloseRect.Contains(p)) ht = HTCAPTION;   // 标题条(除关闭按钮)原生拖动
                m.Result = (IntPtr)ht;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnResizeEnd(EventArgs e) { base.OnResizeEnd(e); SaveSettings(); }   // 缩放/拖动结束(WM_EXITSIZEMOVE)都会触发

        void ClampToScreen()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            if (Width > wa.Width) Width = wa.Width;
            if (Height > wa.Height) Height = wa.Height;
            if (Left == 0 && Top == 0)   // 无记忆位置时默认底部居中
            {
                Left = wa.Left + (wa.Width - Width) / 2;
                Top = wa.Bottom - Height - 60;
            }
        }

        // ---- 设置持久化: %LOCALAPPDATA%\GuyanwuMic\subtitle.cfg ----
        static string CfgPath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GuyanwuMic");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "subtitle.cfg");
        }

        public void SaveSettings()
        {
            try
            {
                var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                File.WriteAllText(CfgPath(),
                    $"x={b.Left}\ny={b.Top}\nw={b.Width}\nh={b.Height}\nopacity={Opacity:0.###}\nfont={_fontPt:0.#}\nuser_color={_userColor.ToArgb()}\nbot_color={_botColor.ToArgb()}\n");
            }
            catch { }
        }

        void LoadSettings()
        {
            try
            {
                string path = CfgPath();
                if (!File.Exists(path)) return;
                int x = 0, y = 0, w = Width, h = Height;
                foreach (var line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "x": int.TryParse(v, out x); break;
                        case "y": int.TryParse(v, out y); break;
                        case "w": int.TryParse(v, out w); break;
                        case "h": int.TryParse(v, out h); break;
                        case "opacity": if (double.TryParse(v, out var op)) Opacity = Math.Min(1.0, Math.Max(0.15, op)); break;
                        case "font": if (float.TryParse(v, out var fp)) _fontPt = Math.Min(60f, Math.Max(12f, fp)); break;
                        case "user_color": if (int.TryParse(v, out var uc)) _userColor = Color.FromArgb(uc); break;
                        case "bot_color": if (int.TryParse(v, out var bc)) _botColor = Color.FromArgb(bc); break;
                    }
                }
                if (w >= MinimumSize.Width) Width = w;
                if (h >= MinimumSize.Height) Height = h;
                if (x != 0 || y != 0) { Left = x; Top = y; }
                _loadedCfg = true;
            }
            catch { }
        }
    }
}
