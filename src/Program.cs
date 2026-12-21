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
using static HidProbe.Language;

[assembly: AssemblyTitle("HidProbe")]
[assembly: AssemblyProduct("HidProbe")]
[assembly: AssemblyDescription("HID input reports and scan tests / HID 输入报告与扫码测试")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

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
            Language.Mode = ReadPreference(PreferencePath);
            using (var window = new ProbeForm()) Application.Run(window);
        }
    }

    internal sealed class ProbeForm : Form
    {
        private readonly float zoom;
        private readonly Icon windowIcon = new Icon(typeof(ProbeForm), "HidProbe.ico");
        private readonly Icon headerIcon;
        private const int SelectorHeight = 76;
        private readonly Button primary, secondary, refresh;
        private readonly Selector devices, ports, modes, languages;
        private readonly TextBox packetView;
        private readonly Timer timer = new Timer { Interval = 100 };
        private readonly Timer hotplug = new Timer { Interval = 650 };
        private ProbeRun run = new ProbeRun(null, false, Pair("Looking for HID devices…", "正在枚举 HID 设备…", "正在搜尋 HID 裝置…"));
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
            Icon = windowIcon;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(243, 247, 249);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            var area = Screen.PrimaryScreen.WorkingArea;
            using (var canvas = CreateGraphics())
                zoom = Math.Min(canvas.DpiX / 96f, Math.Min((area.Width - 28) / 844f, (area.Height - 70) / (566f + SelectorHeight)));
            // Pick the header size once so repaints reuse the same icon.
            // 根据缩放比例选择标题图标，重绘时复用同一图标。
            headerIcon = new Icon(windowIcon, Px(48), Px(48));
            ClientSize = new Size(Px(844), Px(566 + SelectorHeight));
            devices = MakeList(28, 114, 286, 590);
            ports = MakeList(330, 114, 364, 560);
            modes = MakeList(710, 114, 106, 132);
            modes.Items.AddRange(new object[] { Pair("Scan test", "扫码测试", "掃描測試"), Pair("Raw data", "原始数据", "原始資料") });
            modes.SelectedIndex = 0;
            languages = MakeList(431, 29, 114, 126);
            languages.Items.AddRange(new object[] { "简体中文", "繁體中文", "English" });
            languages.SelectedIndex = (int)Language.Mode;
            languages.SelectionChangeCommitted += ChangeLanguage;
            devices.SelectionChangeCommitted += ChangeSelection;
            ports.SelectionChangeCommitted += ChangeSelection;
            modes.SelectionChangeCommitted += ChangeSelection;
            packetView = new TextBox {
                Bounds = Box(50, 214 + SelectorHeight, 742, 214), Font = new Font("Consolas", 14 * zoom, FontStyle.Regular, GraphicsUnit.Pixel),
                Multiline = true, ReadOnly = true, BackColor = Color.White, ForeColor = Ink, Visible = false,
                BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, TabStop = false
            };
            Controls.Add(packetView);
            primary = MakeButton(628, 484 + SelectorHeight, 188, 48, true);
            secondary = MakeButton(474, 484 + SelectorHeight, 140, 48, false);
            refresh = MakeButton(698, 24, 118, 36, false);
            savedLink = new LinkLabel {
                Bounds = Box(29, 480 + SelectorHeight, 430, 28), Font = Face(14, true),
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false,
                LinkColor = Teal, Visible = false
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
                if (inDialog || devices.DroppedDown || ports.DroppedDown || modes.DroppedDown || languages.DroppedDown) hotplug.Start();
                else RefreshDevices();
            };
            Shown += delegate { RefreshDevices(); };
            ApplyLanguage();
            UpdateControls();
        }

        private int Px(int value) { return (int)Math.Round(zoom * value); }
        private Rectangle Box(int x, int y, int w, int h) { return new Rectangle(Px(x), Px(y), Px(w), Px(h)); }
        private Font Face(float size, bool bold)
        {
            return new Font("Microsoft YaHei UI", size * zoom, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }

        // Refresh the displayed names without changing the device, interface, or captured data.
        // 只更新列表中的显示名称，保留所选设备、接口与已采集的数据。
        private sealed class Selector : ComboBox
        {
            internal void UpdateLabels()
            {
                int previous = SelectedIndex;
                BeginUpdate();
                try {
                    RefreshItems();
                    SelectedIndex = previous;
                } finally { EndUpdate(); }
            }
        }

        private void ChangeLanguage(object sender, EventArgs args)
        {
            var choice = (LanguageMode)languages.SelectedIndex;
            if (choice == Language.Mode) return;
            Language.Mode = choice;
            ApplyLanguage();
            UpdateControls();
            if (!SavePreference(PreferencePath, choice))
                MessageBox.Show(this, T("Could not save the language preference. The change applies to this session only.",
                    "无法保存语言设置，本次切换仅在当前运行期间有效。", "無法儲存語言設定，這次的選擇僅在關閉程式前有效。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void ApplyLanguage()
        {
            Text = T("HidProbe  ·  HID device tester", "HidProbe  ·  HID 设备检测", "HidProbe  ·  HID 裝置檢測");
            refresh.Text = T("Refresh", "刷新设备", "重新整理");
            devices.AccessibleName = T("HID device", "HID 设备", "HID 裝置");
            ports.AccessibleName = T("Interface and collection", "接口和集合", "介面和集合");
            modes.AccessibleName = T("Test mode", "检测方式", "檢測方式");
            languages.AccessibleName = T("Language", "语言", "語言");
            packetView.AccessibleName = T("Input reports", "输入报告", "輸入報告");
            savedLink.AccessibleName = T("Show saved report in folder", "在文件夹中显示已保存的报告", "在資料夾中顯示已儲存的報告");
            foreach (var list in new[] { devices, ports, modes }) list.UpdateLabels();
            UpdateSavedLink();
        }

        private void UpdateSavedLink()
        {
            if (savedPath == null) return;
            bool full = String.Equals(fullReportPath, savedPath, StringComparison.OrdinalIgnoreCase);
            savedLink.Text = (full ? T("Full report saved", "完整报告已保存", "已儲存完整報告") : T("Summary saved", "摘要已保存", "已儲存摘要"))
                + T(" · Show in folder  ·  ", "，打开文件夹  ·  ", "，開啟資料夾  ·  ") + Path.GetFileName(savedPath);
        }

        private Selector MakeList(int x, int y, int width, int popup)
        {
            var list = new Selector {
                DropDownStyle = ComboBoxStyle.DropDownList, Font = Face(14, false),
                Bounds = Box(x, y, width, 30), DropDownWidth = Px(popup), ForeColor = Ink, MaxDropDownItems = 12
            };
            Controls.Add(list);
            return list;
        }
        private Button MakeButton(int x, int y, int w, int h, bool solid)
        {
            var b = new Button {
                Bounds = Box(x, y, w, h), FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
                Font = Face(solid ? 16 : 14, solid), ForeColor = solid ? Color.White : Teal,
                BackColor = solid ? Teal : Color.White, Cursor = Cursors.Hand, UseMnemonic = false
            };
            b.FlatAppearance.BorderColor = solid ? Teal : Color.FromArgb(161, 189, 198);
            b.FlatAppearance.MouseOverBackColor = solid ? Color.FromArgb(0, 84, 96) : Pale;
            Controls.Add(b);
            return b;
        }

        // Ignore scanner-generated Enter and Space on this form to avoid confirming a step by accident.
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
            // Coalesce WM_DEVICECHANGE notifications for interfaces on the same USB device.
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
            run = new ProbeRun(null, false, Pair("Looking for HID devices…", "正在枚举 HID 设备…", "正在搜尋 HID 裝置…"));
            savedPath = fullReportPath = null;
            UpdateControls();
            List<HidDevice> found;
            LocalizedText issue = null;
            try { found = await Task.Run(() => HidDevice.Group(HidTarget.Enumerate())); }
            catch (Exception e) {
                found = new List<HidDevice>();
                var error = ErrorText(e);
                issue = Pair("Could not list HID devices. " + error.En, "枚举失败。" + error.Zh, "無法列出 HID 裝置。" + error.Tw);
            }
            if (IsDisposed || Disposing) return;
            searching = false;
            // Never switch to another device of the same model after a disconnect or explicit deselection.
            // 用户主动取消选择或目标丢失后，后续热插拔不能替用户切换到另一台同型号设备。
            var port = previous != null || allowDefault ? HidDevice.Select(found, previous) : null;
            if (port != null) allowDefault = false;
            if (issue == null && found.Count == 0) issue = Pair("No HID devices found. Check the connection.", "没有找到 HID 设备，请检查设备连接。", "找不到 HID 裝置，請檢查連線。");
            else if (issue == null && previous != null && port == null)
                issue = Pair("The interface changed or disconnected. Select the device and interface again.", "原接口已断开或发生变化，请重新选择设备和接口。", "原介面已中斷連線或變更，請重新選擇裝置和介面。");
            devices.Items.Clear();
            devices.Items.Add(found.Count == 0 ? Pair("No devices found", "未找到设备", "找不到裝置") : Pair("Select a device", "请选择设备", "請選擇裝置"));
            devices.Items.AddRange(found.ToArray());
            SetSelection(port, previous != null && port != null && raw, issue);
            if (refreshPending) { refreshPending = false; hotplug.Start(); }
        }

        private void SetSelection(HidPort port, bool raw, LocalizedText issue = null)
        {
            if (port == null) devices.SelectedIndex = 0;
            else devices.SelectedItem = port.Device;
            ports.Items.Clear();
            if (port == null) { ports.Items.Add(Pair("Select a device first", "请先选择设备", "請先選擇裝置")); ports.SelectedIndex = 0; }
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
            string question = savedPath == null ? T("Continuing will discard the unsaved test data. Continue?", "继续将清除尚未保存的检测数据。确定继续吗？", "繼續會清除尚未儲存的檢測資料。確定要繼續嗎？") :
                T("Only the summary was saved. Discard the raw data and continue?", "已保存摘要，原始数据尚未保存。确定要清除原始数据并继续吗？", "已儲存摘要，但原始資料尚未儲存。確定要清除原始資料並繼續嗎？");
            return MessageBox.Show(this, question, T("Test report", "检测报告", "檢測報告"),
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
                if (run.Raw) run.RequestStop(Pair("Raw capture stopped", "结束原始数据采集", "結束原始資料擷取"), byUser: true);
                else run.Confirm();
            }
            UpdateControls();
        }

        private void StartTest()
        {
            // Keep the selected instance and verify its identity again before reading.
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
                else lock (run) run.RequestStop(Pair("Stopped before all steps were complete", "手动停止，未完成全部步骤", "手動停止，未完成所有步驟"), byUser: true);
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
                using (var dialog = new ReportForm(run, zoom) { Icon = windowIcon }) {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    savedPath = dialog.SavedPath;
                    if (dialog.FullSaved) fullReportPath = savedPath;
                    else if (String.Equals(fullReportPath, savedPath, StringComparison.OrdinalIgnoreCase))
                        fullReportPath = null;
                    UpdateSavedLink();
                    UpdateControls();
                }
            } finally { inDialog = false; }
        }

        private void LocateReport()
        {
            if (savedPath == null) return;
            if (!File.Exists(savedPath)) {
                MessageBox.Show(this, T("File not found. Open the report preview to save it again.", "未找到已保存的文件，可在报告预览中重新保存。", "找不到已儲存的檔案。請從報告預覽重新儲存。"), Text);
                return;
            }
            try {
                Process.Start(new ProcessStartInfo {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    Arguments = "/select,\"" + savedPath + "\"", UseShellExecute = false
                });
            } catch (Exception ex) {
                MessageBox.Show(this, T("Could not open the folder.\r\n", "无法打开文件夹。\r\n", "無法開啟資料夾。\r\n") + savedPath + "\r\n" + ex.Message, Text);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (run.Busy) {
                e.Cancel = true;
                closing = true;
                lock (run) run.RequestStop(Pair("Window closed", "关闭窗口", "關閉視窗"), byUser: true);
                UpdateControls();
            } else if (NeedsConfirmation && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = !ConfirmDiscard();
                closing = false;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                timer.Dispose();
                hotplug.Dispose();
                headerIcon?.Dispose();
                windowIcon.Dispose();
            }
            base.Dispose(disposing);
        }

        private void UpdateControls()
        {
            string packets = null;
            lock (run) {
                languages.Enabled = refresh.Enabled = !searching && !run.Busy;
                devices.Enabled = refresh.Enabled && devices.Items.Count > 1;
                modes.Enabled = ports.Enabled = refresh.Enabled && run.Port != null;
                bool export = run.Finished || run.Blocked != null;
                savedLink.Visible = savedPath != null;
                primary.Enabled = !searching &&
                    (!run.Busy || (!run.Stopping && (run.Raw || (run.Phase > 0 && run.InPhase >= ProbeRun.MinimumSampleMs))));
                primary.Text = searching ? T("Searching", "正在查找", "搜尋中") : run.Port == null ? (devices.Enabled ? T("Select device", "选择设备", "選擇裝置") : T("Search again", "重新查找", "重新搜尋")) :
                    export ? T("View / save report", "查看 / 保存报告", "檢視 / 儲存報告") : !run.Busy ? T("Start", "开始检测", "開始檢測")
                    : run.Stopping ? T("Stopping", "正在结束", "正在結束") : run.Raw ? T("Stop", "停止采集", "停止擷取")
                    : run.Phase <= 0 ? T("Preparing", "准备中", "準備中") : run.Phase == 3 ? T("Finish", "完成检测", "完成檢測") : T("Next code", "已扫码，下一码", "下一個條碼");
                primary.BackColor = primary.Enabled ? Teal : Line;
                primary.FlatAppearance.BorderColor = primary.BackColor;
                secondary.Visible = run.Blocked == null;
                secondary.Enabled = !run.Stopping && (!run.Busy || !run.Raw || run.Count > 0);
                secondary.Text = run.Busy ? (run.Raw ? (paused ? T("Resume view", "继续显示", "繼續顯示") : T("Pause view", "暂停显示", "暫停顯示")) : T("Stop early", "提前结束", "提前結束"))
                    : run.Finished ? T("Test again", "重新检测", "重新檢測") : T("Interface details", "查看接口信息", "檢視介面資訊");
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

        private void DrawNotice(Graphics g, string text, Color color)
        {
            var area = Box(29, 94, 785, 51);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsTranslateTransform;
            using (var font = Face(17, true)) {
                int height = TextRenderer.MeasureText(g, text, font, area.Size, flags).Height;
                area.Y += Math.Max(0, (area.Height - height) / 2);
                TextRenderer.DrawText(g, text, font, area, color, flags);
            }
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
            DrawNotice(g, run.Blocked, devices.Enabled || searching ? Ink : Amber);
            Card(g, Box(28, 155, 386, 301), Color.White, Line, 14);
            Card(g, Box(430, 155, 386, 301), Color.White, Line, 14);
            Label(g, T("Choose a device and interface", "选择设备和接口", "選擇裝置和介面"), Box(52, 177, 330, 34), 19, Ink, true);
            Label(g, T("Choose a test mode", "选择检测方式", "選擇檢測方式"), Box(454, 177, 330, 34), 19, Ink, true);
            DrawGuideItem(g, 52, 232, T("Device name and VID / PID", "设备名称与 VID / PID", "裝置名稱與 VID / PID"),
                T("Identical models are labeled #1, #2, etc.", "核对设备型号。同型号设备用 #1、#2 区分。", "請核對型號。同型號的裝置用 #1、#2 區分。"),
                T("If unsure, connect only the device to test.", "无法区分时，先只接入待测设备。", "若無法區分，請先只接上待測裝置。"));
            DrawGuideItem(g, 52, 335, T("Interfaces and collections", "接口与集合", "介面與集合"),
                T("A device can have several collections.", "一台设备可能有多个接口或集合。", "一台裝置可能有多個介面或集合。"),
                T("Select one to check usage and report size.", "选中后可查看用途和输入报告长度。", "選取後可檢視用途和輸入報告長度。"));
            DrawGuideItem(g, 454, 232, T("Scan test", "扫码测试", "掃描測試"),
                T("Scan three codes to check whether this", "按提示扫描三个测试码，检查当前接口", "依提示掃描三個測試碼，檢查目前的介面"),
                T("interface receives the barcode text.", "是否收到对应的条码内容。", "是否收到對應的條碼內容。"));
            DrawGuideItem(g, 454, 335, T("Raw data", "原始数据", "原始資料"),
                T("Use your device and watch the HEX and", "操作设备，查看输入报告的十六进制数据", "操作裝置，檢視輸入報告的十六進位資料"),
                T("ASCII values change in each report.", "和 ASCII 文本，比较操作前后的变化。", "和 ASCII 文字，比較操作前後的變化。"));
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
                T("Click Start, then operate the device to see raw input reports.", "点击“开始检测”，再操作设备。工具将显示所选接口的原始输入报告。", "按一下「開始檢測」，再操作裝置，檢視所選介面的原始輸入報告。") :
                run.Stopping ? T("Stopping capture. Please wait.", "正在停止读取，请稍候。", "正在停止讀取，請稍候。") :
                paused ? T("View paused. Capture continues. Click Resume view to see the latest reports.", "已暂停显示，后台仍在采集。点击“继续显示”回到最新数据。", "顯示已暫停，仍在背景擷取。按一下「繼續顯示」回到最新資料。") :
                T("Use the device and watch for changes. Capture stops after 2 minutes.", "请操作设备，观察报告变化。单次检测最长 2 分钟。", "請操作裝置，觀察報告變化。每次檢測最長 2 分鐘。"));
            DrawNotice(g, message, run.Blocked != null || run.ReadFailed ? Amber : Ink);
            Card(g, Box(28, 155, 788, 301), Color.White, Line, 14);
            Label(g, String.Format(T("Input reports     {0}", "原始输入报告     {0} 条", "原始輸入報告     {0} 筆"), run.Count), Box(50, 170, 330, 30), 17, Ink, true);
            Label(g, String.Format(T("Opened {0}/{1}    {2} s    Last 120 reports retained",
                "已启动 {0} / {1}     用时 {2} 秒     结束后保留最近 120 条", "已啟動 {0} / {1}     經過 {2} 秒     結束後保留最近 120 筆"),
                run.Ready, run.Eligible, run.Elapsed / 1000), Box(406, 170, 392, 30), 14, Muted, false, true);
            if (run.Count == 0) {
                string state = run.Blocked != null ? T("Unavailable", "接口不可读", "介面無法讀取") :
                    run.StoppedWhileOpening ? T("Stopped during startup", "已在启动时停止", "已在啟動時停止") :
                    run.ReadFailed ? (run.Ready == 0 ? T("Could not open the interface", "未能打开接口", "無法開啟介面") : T("Read interrupted", "读取中断", "讀取中斷")) :
                    run.Finished ? T("No input reports", "未收到输入报告", "未收到輸入報告") : run.Busy ? T("Waiting for input reports", "等待输入报告", "等待輸入報告") : T("Ready to capture", "尚未开始检测", "尚未開始檢測");
                Label(g, state, Box(50, 275, 744, 36), 20, Ink, true, true);
                string note = run.Blocked != null ? T("You can still check the interface usage and report size.", "可查看接口用途与报告长度。", "可檢視介面用途與報告長度。") :
                    run.ReadFailed ? T("Open the full report for details of the read attempt.", "可在完整报告中查看详细的读取过程。", "可在完整報告中檢視詳細讀取記錄。") :
                    run.Finished ? T("No data was received. Protocol support is unknown.", "本次没有数据，无法判断设备是否支持指定协议。", "這次沒有收到資料，無法判斷裝置是否支援指定的通訊協定。") :
                    T("HEX includes the report ID. The ASCII preview starts at byte 2.", "HEX 包含报告 ID，ASCII 从第 2 字节开始显示。", "HEX 包含報告 ID，ASCII 從第 2 個位元組開始顯示。");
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
            g.DrawIcon(headerIcon, Box(26, 18, 48, 48));
            using (var pen = new Pen(Teal, 1.4f * zoom)) {
                g.DrawEllipse(pen, Box(403, 34, 18, 18));
                g.DrawEllipse(pen, Box(408, 34, 8, 18));
                g.DrawLine(pen, Px(403), Px(43), Px(421), Px(43));
            }
            Label(g, T("HidProbe   HID tester", "HidProbe   HID 设备检测", "HidProbe   HID 裝置檢測"), Box(88, 11, 302, 37), 22, Ink, true);
            Label(g, searching ? T("Searching for devices…", "正在查找设备…", "正在搜尋裝置…") :
                String.Format(T("Devices: {0}   /   ", "已发现 {0} 台设备    /    ", "找到 {0} 台裝置    /    "), Math.Max(0, devices.Items.Count - 1)) +
                (run.Port == null ? T("Keyboards and mice: view only", "键盘和鼠标仅显示接口信息", "鍵盤和滑鼠僅顯示介面資訊") :
                T("Usage  ·  ", "当前用途  ·  ", "目前用途  ·  ") + run.Port.UsageName + (run.Port.Readable ? "" : T(" (view only)", "（仅查看）", "（僅檢視）"))),
                Box(89, 45, 306, 26), 13, Muted);
            Label(g, T("Device", "设备", "裝置"), Box(28, 81, 286, 28), 14, Ink, true);
            Label(g, T("Interface / Collection    Page / Usage    Size    Type", "接口与集合      用途页 / 用途      长度      类型", "介面與集合      用途頁 / 用途      長度      類型"), Box(330, 81, 364, 28), 14, Ink, true);
            Label(g, T("Test mode", "检测方式", "檢測方式"), Box(710, 81, 106, 28), 14, Ink, true);

            lock (run) {
                bool blocked = run.Blocked != null;
                string status = searching ? T("Searching", "正在查找", "搜尋中") : blocked ? (run.Port == null ? T("No selection", "未选择设备", "未選擇裝置") : T("Unavailable", "接口不可读", "介面無法讀取"))
                    : run.StoppedWhileOpening ? T("Stopped", "已停止", "已停止")
                    : run.ReadFailed ? (run.Ready == 0 ? T("Open failed", "打开失败", "開啟失敗") : T("Read error", "读取异常", "讀取異常"))
                    : run.Finished ? T("Finished", "检测已结束", "檢測結束") : run.Stopping ? T("Stopping", "正在结束", "正在結束") : run.Busy ? T("Testing", "正在检测", "檢測中") : T("Ready", "设备就绪", "裝置就緒");
                bool warning = (blocked && !searching && (run.Port != null || !devices.Enabled)) || run.ReadFailed;
                Color tint = warning ? Color.FromArgb(255, 240, 214) : Pale;
                Card(g, Box(561, 26, 119, 32), tint, tint, 16);
                Label(g, status, Box(561, 26, 119, 32), 14, warning ? Amber : Teal, true, true);
                g.TranslateTransform(0, Px(SelectorHeight));
                if (savedPath == null) {
                    string tip = run.Port == null ? T("Select a device and click Start to begin reading.", "选好设备后点击“开始检测”才会读取数据。", "選好裝置後按一下「開始檢測」才會讀取資料。") :
                        run.Finished || blocked ? run.NextStep() : run.Raw ?
                        T("Raw data may be sensitive. Use test data only.", "原始数据可能含有敏感信息，请使用测试数据。", "原始資料可能包含敏感資訊，請使用測試資料。") :
                        T("Keep this window active. Scan only the test codes.", "请保持本窗口在前台，只扫描测试码。", "請將此視窗保持在前景，只掃描測試碼。");
                    Label(g, tip, Box(29, 480, 438, 28), 14, Ink, true);
                }
                Label(g, T("Read only  ·  No device changes  ·  No autosave or upload", "只读检测  ·  不修改设备设置  ·  不自动保存或上传", "唯讀檢測  ·  不變更裝置設定  ·  不自動儲存或上傳"), Box(29, 510, 438, 24), 13, Muted);
                if (run.Port == null) { DrawGettingStarted(g); return; }
                if (run.Raw) { DrawRaw(g); return; }
                Card(g, Box(28, 155, 312, 301), Color.White, Line, 14);
                Card(g, Box(356, 155, 460, 301), Color.White, Line, 14);
                string message;
                if (blocked) {
                    message = run.Blocked;
                    DrawStandby(g, T("Unavailable", "接口不可读", "介面無法讀取"), T("Check usage and report size", "可查看接口用途与报告长度", "可檢視介面用途與報告長度"), false);
                } else if (run.Finished) {
                    message = run.Summary();
                    string title = run.StoppedWhileOpening ? status :
                        run.ReadFailed ? (run.Ready == 0 ? T("Could not open interface", "接口打开失败", "介面開啟失敗") : T("Read error", "读取异常", "讀取異常")) :
                        !run.Segments[3].Confirmed ? T("Test incomplete", "检测未完成", "檢測未完成") : run.Count == 0 ? T("No input reports", "未收到输入报告", "未收到輸入報告") :
                        String.Format(T("Matched {0} of 3 codes", "匹配 {0} / 3 组测试码", "符合 {0} / 3 組測試碼"), run.MatchedCount);
                    DrawStandby(g, title, savedPath != null ? T("Report saved to the selected folder", "报告已保存到所选文件夹", "報告已儲存至選取的資料夾") :
                        T("View the report or test again", "可查看报告或重新检测", "可檢視報告或重新檢測"), true);
                } else if (!run.Busy) {
                    message = String.Format(T("{0} selected. Click Start, wait 3 seconds, then scan as prompted.",
                        "已选择 {0}。点击“开始检测”，先静置 3 秒，再按提示扫码。", "已選擇 {0}。按一下「開始檢測」，先靜置 3 秒，再依提示掃描。"), run.Port.Name);
                    DrawStandby(g, T("Ready", "准备就绪", "準備就緒"), T("3 codes · About 30 seconds", "共 3 个测试码，约需 30 秒", "共 3 個測試碼，約需 30 秒"), false);
                } else if (run.Stopping || run.Phase < 1) {
                    message = run.Stopping ? T("Stopping capture. Please wait.", "正在停止读取，请稍候。", "正在停止讀取，請稍候。") :
                        T("Keep the scanner idle while HidProbe records baseline input.", "请暂时不要扫码，工具正在记录静置时的接口数据。", "請先不要掃描，工具正在記錄靜置時的介面資料。");
                    DrawStandby(g, run.Stopping ? T("Stopping", "正在结束", "正在結束") : run.Phase < 0 ? T("Opening interface", "正在打开接口", "正在開啟介面") :
                        String.Format(T("Wait {0} s", "请静置 {0} 秒", "請靜置 {0} 秒"), Math.Max(0, (ProbeRun.BaselineMs - run.InPhase + 999) / 1000)),
                        T("The QR code will appear when ready", "二维码会在准备好后显示", "準備完成後會顯示 QR Code"), false);
                } else {
                    message = String.Format(T("Scan the QR code. Wait 2 seconds after the beep, then click “{0}”.",
                        "请扫左侧二维码，听到成功提示后等 2 秒，再用鼠标点击“{0}”。", "請掃描左側 QR Code，聽到提示音後等 2 秒，再用滑鼠按一下「{0}」。"), primary.Text);
                    DrawSample(g, run.Phase - 1);
                }
                DrawNotice(g, message, warning ? Amber : Ink);
                Label(g, run.Finished ? T("Results", "检测结果", "檢測結果") : T("Progress", "测试进度", "測試進度"), Box(380, 170, 130, 31), 17, Ink, true);
                Label(g, T("Reports / Result", "报告数  /  判读", "報告數  /  判讀"), Box(626, 170, 174, 31), 14, Muted, false, true);
                for (int i = 1; i <= 3; i++) {
                    int y = 212 + (i - 1) * 54;
                    bool active = run.Busy && run.Phase == i && !run.Stopping;
                    var segment = run.Segments[i];
                    if (active) Card(g, Box(370, y - 2, 432, 48), Pale, Pale, 8);
                    Label(g, "0" + i, Box(383, y, 37, 44), 14, active ? Teal : Muted, true);
                    Label(g, TestCodes.Text[i-1], Box(434, y, 169, 44), 18, Ink, true);
                    string verdict = active ? (segment.Matches > 0 ? T("Confirm scan", "含样本，待确认", "含樣本，待確認") : T("Scan now", "请扫码", "請掃描")) : run.SampleStatus(i);
                    string result = run.Phase < i ? verdict : segment.Count + T("  ·  ", " 条  ·  ", " 筆  ·  ") + verdict;
                    Color color = active || run.Matched(i) ? Teal : segment.Confirmed ? Amber : Muted;
                    Label(g, result, Box(597, y, 203, 44), 14, color, false, true);
                }
                using (var pen = new Pen(Line)) g.DrawLine(pen, Px(380), Px(380), Px(792), Px(380));
                Label(g, String.Format(T("Opened   {0} / {1}     Idle reports   {2}     Total   {3}",
                      "已启动读取   {0} / {1}     静置报告   {2}     总报告   {3}", "已啟動讀取   {0} / {1}     靜置報告   {2}     總報告   {3}"),
                      run.Ready, run.Eligible, run.Segments[0].Count, run.Count),
                      Box(382, 389, 416, 26), 14, Ink);
                Label(g, run.Finished ? T("Only confirmed codes unique to their scan step count.", "仅计入已确认且未在静置或其他确认时段出现的样本。", "僅計入已確認且未在靜置或其他確認時段出現的樣本。") :
                    T("Check the barcode text as well as the report count.", "仅统计所选接口。收到报告后还需核对条码内容。", "僅統計所選介面。收到報告後還須核對條碼內容。"), Box(382, 416, 416, 26), 13, Muted);
            }
        }
    }
}
