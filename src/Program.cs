using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("HidProbe")]
[assembly: AssemblyProduct("HidProbe")]
[assembly: AssemblyDescription("HID 输入报告与扫码测试")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace HidProbe
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new ProbeForm()) Application.Run(window);
        }
    }

    internal sealed class ProbeForm : Form
    {
        private readonly float zoom;
        private const int SelectorHeight = 76;
        private readonly Button primary, secondary, refresh;
        private readonly ComboBox devices, ports, modes;
        private readonly TextBox packetView;
        private readonly Timer timer = new Timer { Interval = 100 };
        private readonly Timer hotplug = new Timer { Interval = 650 };
        private ProbeRun run = new ProbeRun(null, false, "正在枚举 HID 设备…");
        private bool closing, searching, refreshPending, inDialog, paused;
        private bool allowDefault = true;
        private string savedPath, fullReportPath;
        private readonly LinkLabel savedLink;
        private int shownCount = -1;
        private static readonly Color Ink = Color.FromArgb(21, 45, 65);
        private static readonly Color Muted = Color.FromArgb(69, 95, 113);
        private static readonly Color Teal = Color.FromArgb(0, 105, 115);
        private static readonly Color Pale = Color.FromArgb(224, 244, 242);
        private static readonly Color Line = Color.FromArgb(218, 228, 234);
        private static readonly Color Amber = Color.FromArgb(148, 78, 6);

        internal ProbeForm()
        {
            Text = "HidProbe  ·  HID 设备检测";
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(243, 247, 249);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            var area = Screen.PrimaryScreen.WorkingArea;
            using (var canvas = CreateGraphics())
                zoom = Math.Min(canvas.DpiX / 96f, Math.Min((area.Width - 28) / 844f, (area.Height - 70) / (566f + SelectorHeight)));
            ClientSize = new Size(Px(844), Px(566 + SelectorHeight));
            devices = MakeList("HID 设备", 28, 308, 590);
            ports = MakeList("接口和集合", 352, 324, 480);
            modes = MakeList("检测方式", 692, 124, 124);
            modes.Items.AddRange(new object[] { "扫码测试", "原始数据" });
            modes.SelectedIndex = 0;
            devices.SelectionChangeCommitted += ChangeSelection;
            ports.SelectionChangeCommitted += ChangeSelection;
            modes.SelectionChangeCommitted += ChangeSelection;
            packetView = new TextBox {
                Bounds = Box(50, 214 + SelectorHeight, 742, 214), Font = new Font("Consolas", 14 * zoom, FontStyle.Regular, GraphicsUnit.Pixel),
                Multiline = true, ReadOnly = true, BackColor = Color.White, ForeColor = Ink, Visible = false,
                BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, TabStop = false, AccessibleName = "输入报告"
            };
            Controls.Add(packetView);
            primary = MakeButton("开始检测", 628, 484 + SelectorHeight, 188, 48, true);
            secondary = MakeButton("查看报告", 474, 484 + SelectorHeight, 140, 48, false);
            refresh = MakeButton("刷新设备", 698, 24, 118, 36, false);
            savedLink = new LinkLabel {
                Bounds = Box(29, 480 + SelectorHeight, 430, 28), Font = Face(14, true),
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false,
                LinkColor = Teal, Visible = false, AccessibleName = "在文件夹中显示已保存的报告"
            };
            savedLink.LinkClicked += delegate { LocateReport(); };
            Controls.Add(savedLink);
            primary.Click += PrimaryClick;
            secondary.Click += SecondaryClick;
            refresh.Click += delegate { RefreshDevices(); };
            timer.Tick += OnTimer;
            hotplug.Tick += delegate {
                hotplug.Stop();
                if (run.Busy || run.Finished) return;
                if (inDialog || devices.DroppedDown || ports.DroppedDown || modes.DroppedDown) hotplug.Start();
                else RefreshDevices();
            };
            Shown += delegate { RefreshDevices(); };
            UpdateControls();
        }

        private int Px(int value) { return (int)Math.Round(zoom * value); }
        private Rectangle Box(int x, int y, int w, int h) { return new Rectangle(Px(x), Px(y), Px(w), Px(h)); }
        private Font Face(float size, bool bold)
        {
            return new Font("Microsoft YaHei UI", size * zoom, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }
        private ComboBox MakeList(string name, int x, int width, int popup)
        {
            var list = new ComboBox {
                AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList, Font = Face(14, false),
                Bounds = Box(x, 114, width, 30), DropDownWidth = Px(popup), ForeColor = Ink, MaxDropDownItems = 12
            };
            Controls.Add(list);
            return list;
        }
        private Button MakeButton(string text, int x, int y, int w, int h, bool solid)
        {
            var b = new Button {
                Bounds = Box(x, y, w, h), Text = text, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
                Font = Face(solid ? 16 : 14, solid), ForeColor = solid ? Color.White : Teal,
                BackColor = solid ? Teal : Color.White, Cursor = Cursors.Hand, UseMnemonic = false
            };
            b.FlatAppearance.BorderColor = solid ? Teal : Color.FromArgb(161, 189, 198);
            b.FlatAppearance.MouseOverBackColor = solid ? Color.FromArgb(0, 84, 96) : Pale;
            Controls.Add(b);
            return b;
        }

        // 仅保护本窗口按钮，扫码枪模拟的回车或空格不得自动确认测试步骤。
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if ((key == Keys.Enter || key == Keys.Space) && !(ActiveControl is ComboBox)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            // 合并同一 USB 设备多个接口到达时连续触发的 WM_DEVICECHANGE。
            if (message.Msg == 0x219 && message.WParam.ToInt64() == 7 && Visible && !IsDisposed) {
                hotplug.Stop();
                hotplug.Start();
            }
        }

        private async void RefreshDevices()
        {
            if (run.Busy) return;
            if (searching) { refreshPending = true; return; }
            if (NeedsConfirmation && !ConfirmDiscard()) return;
            searching = true;
            var previous = run.Port;
            bool raw = run.Raw;
            run = new ProbeRun(null, false, "正在枚举 HID 设备…");
            savedPath = fullReportPath = null;
            UpdateControls();
            List<HidDevice> found;
            string issue = null;
            try { found = await Task.Run(() => HidDevice.Group(HidTarget.Enumerate())); }
            catch (Exception e) {
                found = new List<HidDevice>();
                issue = "枚举失败。" + e.Message;
            }
            if (IsDisposed || Disposing) return;
            searching = false;
            // 用户主动取消选择或目标丢失后，后续热插拔不能替用户切换到另一台同型号设备。
            var port = previous != null || allowDefault ? HidDevice.Select(found, previous) : null;
            if (port != null) allowDefault = false;
            if (issue == null && found.Count == 0) issue = "没有找到 HID 设备，请检查设备连接。";
            else if (issue == null && previous != null && port == null) issue = "原接口已断开或发生变化，请重新选择设备和接口。";
            devices.Items.Clear();
            devices.Items.Add(found.Count == 0 ? "未找到设备" : "请选择设备");
            devices.Items.AddRange(found.ToArray());
            SetSelection(port, previous != null && port != null && raw, issue);
            if (refreshPending) { refreshPending = false; hotplug.Start(); }
        }

        private void SetSelection(HidPort port, bool raw, string issue = null)
        {
            if (port == null) devices.SelectedIndex = 0;
            else devices.SelectedItem = port.Device;
            ports.Items.Clear();
            if (port == null) { ports.Items.Add("请先选择设备"); ports.SelectedIndex = 0; }
            else {
                ports.Items.AddRange(port.Device.Ports.ToArray());
                ports.SelectedItem = port;
            }
            modes.SelectedIndex = raw ? 1 : 0;
            run = new ProbeRun(port, raw, issue);
            shownCount = -1;
            packetView.Clear();
            savedPath = fullReportPath = null;
            paused = false;
            UpdateControls();
        }

        private void ChangeSelection(object sender, EventArgs args)
        {
            if (searching || run.Busy) return;
            HidDevice device = devices.SelectedItem as HidDevice;
            if (sender == devices && run.Port != null && device == run.Port.Device) return;
            HidPort port = device == null ? null : sender == devices ? device.DefaultPort : ports.SelectedItem as HidPort;
            bool raw = sender == devices ? port != null && !port.IsPreferred && !port.IsScanner : modes.SelectedIndex == 1;
            if (run.Port == port && run.Raw == raw) return;
            if (NeedsConfirmation && !ConfirmDiscard()) {
                devices.SelectedItem = run.Port.Device;
                ports.SelectedItem = run.Port;
                modes.SelectedIndex = run.Raw ? 1 : 0;
                return;
            }
            allowDefault = false;
            SetSelection(port, raw);
        }

        private bool NeedsConfirmation
        {
            get { return run.Finished && run.Count != 0 && fullReportPath == null; }
        }

        private bool ConfirmDiscard()
        {
            string question = savedPath == null ? "继续将清除尚未保存的检测数据。确定继续吗？" :
                "已保存摘要，原始数据尚未保存。确定要清除原始数据并继续吗？";
            return MessageBox.Show(this, question, "检测报告",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private void PrimaryClick(object sender, EventArgs args)
        {
            if (searching) return;
            if (run.Port == null) {
                if (!devices.Enabled) { RefreshDevices(); return; }
                devices.Focus();
                devices.DroppedDown = true;
                return;
            }
            if (run.Finished || run.Blocked != null) { ViewReport(); return; }
            if (!run.Busy) {
                StartTest();
                return;
            }
            lock (run) {
                if (run.Raw) run.RequestStop("结束原始数据采集");
                else run.Confirm();
            }
            UpdateControls();
        }

        private void StartTest()
        {
            // 沿用用户选择的实例，读取前仍会复查设备身份。
            if (NeedsConfirmation && !ConfirmDiscard()) return;
            run = new ProbeRun(run.Port, run.Raw);
            savedPath = fullReportPath = null;
            paused = false;
            shownCount = -1;
            packetView.Clear();
            lock (run) run.Start();
            timer.Start();
            UpdateControls();
        }

        private void SecondaryClick(object sender, EventArgs args)
        {
            if (run.Busy) {
                if (run.Raw) paused = !paused;
                else lock (run) run.RequestStop("手动停止，未完成全部步骤");
                UpdateControls();
            } else if (run.Finished) StartTest();
            else ViewReport();
        }

        private void OnTimer(object sender, EventArgs args)
        {
            lock (run) run.Tick();
            if (run.Finished) {
                timer.Stop();
                paused = false;
            }
            UpdateControls();
            if (run.Finished && closing) Close();
        }

        private void ViewReport()
        {
            if (run.Busy || searching || run.Port == null) return;
            inDialog = true;
            try {
                using (var dialog = new ReportForm(run, zoom)) {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    savedPath = dialog.SavedPath;
                    if (dialog.FullSaved) fullReportPath = savedPath;
                    else if (String.Equals(fullReportPath, savedPath, StringComparison.OrdinalIgnoreCase))
                        fullReportPath = null;
                    savedLink.Text = (dialog.FullSaved ? "完整报告" : "摘要") + "已保存，打开文件夹  ·  " + Path.GetFileName(savedPath);
                    UpdateControls();
                }
            } finally { inDialog = false; }
        }

        private void LocateReport()
        {
            if (savedPath == null) return;
            if (!File.Exists(savedPath)) {
                MessageBox.Show(this, "未找到已保存的文件，可在报告预览中重新保存。", Text);
                return;
            }
            try {
                Process.Start(new ProcessStartInfo {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    Arguments = "/select,\"" + savedPath + "\"", UseShellExecute = false
                });
            } catch (Exception ex) {
                MessageBox.Show(this, "无法打开文件夹。\r\n" + savedPath + "\r\n" + ex.Message, Text);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (run.Busy) {
                e.Cancel = true;
                closing = true;
                lock (run) run.RequestStop("关闭窗口");
                UpdateControls();
            } else if (NeedsConfirmation && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = !ConfirmDiscard();
                closing = false;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); hotplug.Dispose(); }
            base.Dispose(disposing);
        }

        private void UpdateControls()
        {
            string packets = null;
            lock (run) {
                refresh.Enabled = !searching && !run.Busy;
                devices.Enabled = refresh.Enabled && devices.Items.Count > 1;
                modes.Enabled = ports.Enabled = refresh.Enabled && run.Port != null;
                bool export = run.Finished || run.Blocked != null;
                savedLink.Visible = savedPath != null;
                primary.Enabled = !searching &&
                    (!run.Busy || (!run.Stopping && (run.Raw || (run.Phase > 0 && run.InPhase >= ProbeRun.MinimumSampleMs))));
                primary.Text = searching ? "正在查找" : run.Port == null ? (devices.Enabled ? "选择设备" : "重新查找") :
                    export ? "查看 / 保存报告" : !run.Busy ? "开始检测"
                    : run.Stopping ? "正在结束" : run.Raw ? "停止采集"
                    : run.Phase <= 0 ? "准备中" : run.Phase == 3 ? "完成检测" : "已扫码，下一码";
                primary.BackColor = primary.Enabled ? Teal : Line;
                primary.FlatAppearance.BorderColor = primary.BackColor;
                secondary.Visible = run.Blocked == null;
                secondary.Enabled = !run.Stopping && (!run.Busy || !run.Raw || run.Count > 0);
                secondary.Text = run.Busy ? (run.Raw ? (paused ? "继续显示" : "暂停显示") : "提前结束")
                    : run.Finished ? "重新检测" : "查看接口信息";
                packetView.Visible = run.Raw && run.Count > 0;
                if (run.Raw && !paused && run.Count > 0 && (shownCount != run.Count || run.Finished)) {
                    shownCount = run.Count;
                    packets = String.Join("\r\n\r\n", run.Recent.Skip(run.Finished ? 0 : Math.Max(0, run.Recent.Count - 10)));
                }
            }
            if (packets != null) {
                packetView.Text = packets;
                packetView.SelectionStart = packetView.TextLength;
                packetView.ScrollToCaret();
            }
            Invalidate();
        }

        private void Label(Graphics g, string text, Rectangle r, int size, Color color, bool bold = false, bool center = false)
        {
            var format = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                         TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsTranslateTransform;
            if (center) format |= TextFormatFlags.HorizontalCenter;
            using (var font = Face(size, bold)) TextRenderer.DrawText(g, text, font, r, color, format);
        }

        private void Card(Graphics g, Rectangle r, Color color, Color border, int radius)
        {
            int d = Px(radius * 2);
            using (var shape = new GraphicsPath()) {
                shape.AddArc(r.Left, r.Top, d, d, 180, 90);
                shape.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                shape.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                shape.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                shape.CloseFigure();
                using (var brush = new SolidBrush(color)) g.FillPath(brush, shape);
                using (var pen = new Pen(border)) g.DrawPath(pen, shape);
            }
        }

        private void DrawSample(Graphics g, int index)
        {
            int cell = Math.Max(1, Px(264) / 29);
            int x0 = Px(184) - 21 * cell / 2, y0 = Px(288) - 21 * cell / 2;
            g.SmoothingMode = SmoothingMode.None;
            for (int y = 0; y != 21; y++) {
                int row = TestCodes.Rows[index][y];
                for (int x = 0; x != 21; x++)
                    if ((row & (1 << (20 - x))) != 0)
                        g.FillRectangle(Brushes.Black, x0 + x * cell, y0 + y * cell, cell, cell);
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Label(g, TestCodes.Text[index], Box(52, 418, 264, 32), 20, Ink, true, true);
        }

        private void DrawStandby(Graphics g, string main, string note, bool done)
        {
            bool inconclusive = done && (run.ReadFailed || !run.Segments[3].Confirmed || run.MatchedCount < 2);
            Color c = run.Blocked != null || inconclusive ? Amber : Teal;
            int x = Px(184), y = Px(260);
            using (var brush = new SolidBrush(c))
            using (var pen = new Pen(c, Px(4))) {
                if (done) {
                    g.DrawEllipse(pen, Box(146, 222, 76, 76));
                    if (inconclusive) {
                        g.DrawLine(pen, x, y-Px(17), x, y+Px(6));
                        g.FillEllipse(brush, Box(181, 272, 6, 6));
                    } else g.DrawLines(pen, new[] {new Point(x-Px(20),y), new Point(x-Px(6),y+Px(14)), new Point(x+Px(21),y-Px(15))});
                } else {
                    g.DrawRectangle(pen, Box(166, 213, 36, 31));
                    g.FillRectangle(brush, Box(173, 222, 6, 9));
                    g.FillRectangle(brush, Box(189, 222, 6, 9));
                    Card(g, Box(156, 244, 56, 59), c, c, 8);
                    g.FillEllipse(Brushes.White, Box(180, 271, 8, 8));
                }
            }
            Label(g, main, Box(35, 326, 298, 36), 20, Ink, true, true);
            Label(g, note, Box(34, 368, 300, 30), 14, Muted, false, true);
        }

        private void DrawGettingStarted(Graphics g)
        {
            Label(g, run.Blocked, Box(29, 96, 785, 47), 17, devices.Enabled || searching ? Ink : Amber, true);
            Card(g, Box(28, 155, 386, 301), Color.White, Line, 14);
            Card(g, Box(430, 155, 386, 301), Color.White, Line, 14);
            Label(g, "选择设备和接口", Box(52, 177, 330, 34), 19, Ink, true);
            Label(g, "选择检测方式", Box(454, 177, 330, 34), 19, Ink, true);
            DrawGuideItem(g, 52, 232, "设备名称与 VID / PID", "核对设备型号。同型号设备用 #1、#2 区分。", "无法区分时，先只接入待测设备。");
            DrawGuideItem(g, 52, 335, "接口与集合", "一台设备可能有多个接口或集合。", "选中后可查看用途和输入报告长度。");
            DrawGuideItem(g, 454, 232, "扫码测试", "按提示扫描三个测试码，检查当前接口", "是否收到对应的条码内容。");
            DrawGuideItem(g, 454, 335, "原始数据", "操作设备，查看输入报告的十六进制数据", "和 ASCII 文本，比较操作前后的变化。");
        }

        private void DrawGuideItem(Graphics g, int x, int y, string title, string first, string second)
        {
            Label(g, title, Box(x, y, 340, 26), 15, Teal, true);
            Label(g, first, Box(x, y + 30, 340, 25), 14, Muted);
            Label(g, second, Box(x, y + 55, 340, 25), 14, Muted);
        }

        private void DrawRaw(Graphics g)
        {
            string message = run.Blocked ?? (run.Finished ? run.Summary() : !run.Busy ?
                "点击“开始检测”，再操作设备。工具将显示所选接口的原始输入报告。" :
                run.Stopping ? "正在停止读取，请稍候。" : paused ? "已暂停显示，后台仍在采集。点击“继续显示”回到最新数据。" :
                "请操作设备，观察报告变化。单次检测最长 2 分钟。");
            Label(g, message, Box(29, 96, 785, 47), 17, run.Blocked != null || run.ReadFailed ? Amber : Ink, true);
            Card(g, Box(28, 155, 788, 301), Color.White, Line, 14);
            Label(g, "原始输入报告     " + run.Count + " 条", Box(50, 170, 330, 30), 17, Ink, true);
            Label(g, "已启动 " + run.Ready + " / " + run.Eligible + "     用时 " + run.Elapsed / 1000 +
                " 秒     结束后保留最近 120 条", Box(406, 170, 392, 30), 14, Muted, false, true);
            if (run.Count == 0) {
                string state = run.Blocked != null ? "接口不可读" :
                    run.ReadFailed ? (run.Ready == 0 ? "未能打开接口" : "读取中断") :
                    run.Finished ? "未收到输入报告" : run.Busy ? "等待输入报告" : "尚未开始检测";
                Label(g, state, Box(50, 275, 744, 36), 20, Ink, true, true);
                string note = run.Blocked != null ? "可查看接口用途与报告长度。" :
                    run.ReadFailed ? "可在完整报告中查看详细的读取过程。" :
                    run.Finished ? "本次没有数据，无法判断设备是否支持指定协议。" :
                    "HEX 包含报告 ID，ASCII 从第 2 字节开始显示。";
                Label(g, note, Box(45, 318, 754, 28), 14, Muted, false, true);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (run == null) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillRectangle(Brushes.White, Box(0, 0, 844, 78 + SelectorHeight));
            Card(g, Box(28, 20, 45, 45), Teal, Teal, 10);
            foreach (int j in new[] {0, 4, 8, 14, 17, 22})
                g.FillRectangle(Brushes.White, Box(39+j, 32, j%3 == 0 ? 3 : 2, 21));
            Label(g, "HidProbe   HID 设备检测", Box(88, 11, 390, 37), 22, Ink, true);
            Label(g, searching ? "正在查找设备…" : "已发现 " + Math.Max(0, devices.Items.Count - 1) +
                " 台设备    /    " + (run.Port == null ? "键盘和鼠标仅显示接口信息" :
                "当前用途  ·  " + run.Port.UsageName + (run.Port.Readable ? "" : "（仅查看）")), Box(89, 45, 448, 26), 13, Muted);
            Label(g, "设备", Box(28, 81, 330, 28), 14, Ink, true);
            Label(g, "接口与集合      用途页 / 用途      长度      类型", Box(352, 81, 324, 28), 14, Ink, true);
            Label(g, "检测方式", Box(692, 81, 124, 28), 14, Ink, true);

            lock (run) {
                bool blocked = run.Blocked != null;
                string status = searching ? "正在查找" : blocked ? (run.Port == null ? "未选择设备" : "接口不可读")
                    : run.ReadFailed ? (run.Ready == 0 ? "打开失败" : "读取异常")
                    : run.Finished ? "检测已结束" : run.Stopping ? "正在结束" : run.Busy ? "正在检测" : "设备就绪";
                bool warning = (blocked && !searching && (run.Port != null || !devices.Enabled)) || run.ReadFailed;
                Color tint = warning ? Color.FromArgb(255, 240, 214) : Pale;
                Card(g, Box(561, 26, 119, 32), tint, tint, 16);
                Label(g, status, Box(561, 26, 119, 32), 14, warning ? Amber : Teal, true, true);
                g.TranslateTransform(0, Px(SelectorHeight));
                if (savedPath == null) {
                    string tip = run.Port == null ? "选好设备后点击“开始检测”才会读取数据。" :
                        run.Finished || blocked ? run.NextStep() : run.Raw ?
                        "原始数据可能含有敏感信息，请使用测试数据。" : "请保持本窗口在前台，只扫描测试码。";
                    Label(g, tip, Box(29, 480, 438, 28), 14, Ink, true);
                }
                Label(g, "只读检测  ·  不修改设备设置  ·  不自动保存或上传", Box(29, 510, 438, 24), 13, Muted);
                if (run.Port == null) { DrawGettingStarted(g); return; }
                if (run.Raw) { DrawRaw(g); return; }
                Card(g, Box(28, 155, 312, 301), Color.White, Line, 14);
                Card(g, Box(356, 155, 460, 301), Color.White, Line, 14);
                string message;
                if (blocked) {
                    message = run.Blocked;
                    DrawStandby(g, "接口不可读", "可查看接口用途与报告长度", false);
                } else if (run.Finished) {
                    message = run.Summary();
                    string title = run.ReadFailed ? (run.Ready == 0 ? "接口打开失败" : "读取异常") :
                        !run.Segments[3].Confirmed ? "检测未完成" : run.Count == 0 ? "未收到输入报告" :
                        "匹配 " + run.MatchedCount + " / 3 组测试码";
                    DrawStandby(g, title, savedPath != null ? "报告已保存到所选文件夹" : "可查看报告或重新检测", true);
                } else if (!run.Busy) {
                    message = "已选择 " + run.Port.Name + "。点击“开始检测”，先静置 3 秒，再按提示扫码。";
                    DrawStandby(g, "准备就绪", "共 3 个测试码，约需 30 秒", false);
                } else if (run.Stopping || run.Phase < 1) {
                    message = run.Stopping ? "正在停止读取，请稍候。" : "请暂时不要扫码，工具正在记录静置时的接口数据。";
                    DrawStandby(g, run.Stopping ? "正在结束" : run.Phase < 0 ? "正在打开接口" : "请静置 " +
                        Math.Max(0, (ProbeRun.BaselineMs - run.InPhase + 999) / 1000) + " 秒", "二维码会在准备好后显示", false);
                } else {
                    message = "请扫左侧二维码，听到成功提示后等 2 秒，再用鼠标点击“" + primary.Text + "”。";
                    DrawSample(g, run.Phase - 1);
                }
                Label(g, message, Box(29, 96, 785, 47), 17, warning ? Amber : Ink, true);
                Label(g, run.Finished ? "检测结果" : "测试进度", Box(380, 170, 130, 31), 17, Ink, true);
                Label(g, "报告数  /  判读", Box(626, 170, 174, 31), 14, Muted, false, true);
                for (int i = 1; i <= 3; i++) {
                    int y = 212 + (i - 1) * 54;
                    bool active = run.Busy && run.Phase == i && !run.Stopping;
                    var segment = run.Segments[i];
                    if (active) Card(g, Box(370, y - 2, 432, 48), Pale, Pale, 8);
                    Label(g, "0" + i, Box(383, y, 37, 44), 14, active ? Teal : Muted, true);
                    Label(g, TestCodes.Text[i-1], Box(434, y, 169, 44), 18, Ink, true);
                    string verdict = active ? (segment.Matches > 0 ? "含样本，待确认" : "请扫码") : run.SampleStatus(i);
                    string result = run.Phase < i ? verdict : segment.Count + " 条  ·  " + verdict;
                    Color color = active || run.Matched(i) ? Teal : segment.Confirmed ? Amber : Muted;
                    Label(g, result, Box(597, y, 203, 44), 14, color, false, true);
                }
                using (var pen = new Pen(Line)) g.DrawLine(pen, Px(380), Px(380), Px(792), Px(380));
                Label(g, "已启动读取   " + run.Ready + " / " + run.Eligible + "     静置报告   " + run.Segments[0].Count + "     总报告   " + run.Count,
                      Box(382, 389, 416, 26), 14, Ink);
                Label(g, run.Finished ? "仅计入已确认且未在静置或其他确认时段出现的样本。" :
                    "仅统计所选接口。收到报告后还需核对条码内容。", Box(382, 416, 416, 26), 13, Muted);
            }
        }
    }
}
