using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using static HidProbe.Language;

namespace HidProbe
{
    internal sealed partial class ProbeForm
    {
        private Selector filterMode;
        private TextBox packetId, packetFilter, packetView;
        private RawPacket[] snapshot = new RawPacket[0];
        private int shownCount;
        private long rateTime, rateBytes, bytesPerSecond;
        private bool showAll, invalidFilter;
        private string filterNote;

        private void InitRawView()
        {
            int y = 199 + SelectorHeight;
            packetId = new TextBox { Bounds = Box(119, y, 60, 28), Font = Face(14, false), ForeColor = Ink };
            Controls.Add(packetId);
            filterMode = MakeList(192, y, 119, 130);
            filterMode.Items.AddRange(new object[] {
                Pair("HEX filter", "HEX 筛选", "HEX 篩選"), Pair("Text filter", "文本筛选", "文字篩選")
            });
            filterMode.SelectedIndex = 0;
            packetFilter = new TextBox { Bounds = Box(321, y, 230, 28), Font = Face(14, false), ForeColor = Ink };
            packetView = new TextBox {
                Bounds = Box(46, 238 + SelectorHeight, 752, 200), Font = new Font("Consolas", 14 * zoom, FontStyle.Regular, GraphicsUnit.Pixel),
                Multiline = true, ReadOnly = true, BackColor = Color.White, ForeColor = Ink, MaxLength = 0,
                BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, TabStop = false
            };
            Controls.AddRange(new Control[] { packetFilter, packetView });
            filterMode.SelectedIndexChanged += delegate { RenderPackets(); };
            packetId.TextChanged += delegate { RenderPackets(); };
            packetFilter.TextChanged += delegate { RenderPackets(); };
        }

        private void ApplyRawLanguage()
        {
            packetView.AccessibleName = T("Input reports", "输入报告", "輸入報告");
            packetId.AccessibleName = T("Report ID in hex (00–FF)", "报告 ID（十六进制 00–FF）", "報告 ID（十六進位 00–FF）");
            filterMode.AccessibleName = T("Filter type", "筛选方式", "篩選方式");
            packetFilter.AccessibleName = T("HEX bytes or text", "HEX 字节或文本", "HEX 位元組或文字");
            filterMode.UpdateLabels();
            RenderPackets();
        }

        private void ResetRawView(bool resetFilters = false)
        {
            snapshot = new RawPacket[0];
            shownCount = -1;
            rateTime = rateBytes = bytesPerSecond = 0;
            packetView.Clear();
            if (resetFilters) {
                packetId.Clear();
                packetFilter.Clear();
            }
        }

        private void UpdateRawView()
        {
            bool active = run.Raw && run.Blocked == null;
            packetId.Visible = filterMode.Visible = packetFilter.Visible = active;
            if (!active) { packetView.Visible = false; return; }

            // Scanners can also type into the focused control while sending HID reports.
            // 扫码枪上报 HID 数据时也可能向焦点控件输入键盘字符。
            bool editable = !run.Busy || (paused && !run.Stopping);
            packetId.ReadOnly = packetFilter.ReadOnly = !editable;
            filterMode.Enabled = editable;

            // Freeze the packet references while paused. Only the counters follow the capture.
            // 暂停显示时固定报文快照，统计数据仍随采集更新。
            lock (run) {
                long elapsed = run.InPhase;
                if (run.Finished) bytesPerSecond = elapsed == 0 ? 0 : run.ReceivedBytes * 1000 / elapsed;
                else if (elapsed - rateTime >= 1000) {
                    bytesPerSecond = (run.ReceivedBytes - rateBytes) * 1000 / (elapsed - rateTime);
                    rateTime = elapsed;
                    rateBytes = run.ReceivedBytes;
                }
                bool all = paused || run.Finished;
                if ((paused || shownCount == run.Count) && showAll == all) return;
                showAll = all;
                if (!paused) {
                    snapshot = run.Recent.ToArray();
                    shownCount = run.Count;
                }
            }
            RenderPackets();
        }

        private void RenderPackets()
        {
            if (shownCount < 0 || !run.Raw || run.Blocked != null || filterMode.SelectedIndex < 0) return;
            int id = -1;
            string value = packetId.Text.Trim();
            bool hex = filterMode.SelectedIndex == 0;
            byte[] pattern;
            string text = "";
            invalidFilter = true;
            if (value.Length != 0 && (value.Length > 2 || !Int32.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id)))
                filterNote = T("ID must be 00–FF or blank.", "ID 请填 00–FF，或留空。", "ID 請填 00–FF，或留空。");
            else if (!RawPacket.TryFilter(packetFilter.Text, hex, out pattern))
                filterNote = T("Use HEX bytes, e.g. 01 FF.", "请输入完整字节，如 01 FF。", "請輸入完整位元組，如 01 FF。");
            else {
                invalidFilter = false;
                var matches = snapshot.Where(p => p.Matches(id, pattern, hex)).ToArray();
                int displayed = showAll ? matches.Length : Math.Min(matches.Length, 10);
                text = String.Join("\r\n", matches.Skip(matches.Length - displayed));
                filterNote = String.Format(T("{0}/{1} matched · {2} shown", "匹配 {0} / {1} 条 · 显示 {2} 条", "符合 {0} / {1} 筆 · 顯示 {2} 筆"),
                    matches.Length, snapshot.Length, displayed);
            }
            packetView.Visible = text.Length != 0;
            if (packetView.Text != text) {
                packetView.Text = text;
                packetView.SelectionStart = packetView.TextLength;
                packetView.ScrollToCaret();
            }
            Invalidate();
        }

        private void DrawRawStatus(Graphics g)
        {
            string rate = (run.Finished ? T("avg ", "平均 ", "平均 ") : "") + bytesPerSecond + " B/s";
            Label(g, String.Format(T("RX  {0} reports   ·   {1} B   ·   {2}", "接收  {0} 条   ·   {1} B   ·   {2}", "接收  {0} 筆   ·   {1} B   ·   {2}"),
                run.Count, run.ReceivedBytes, rate), Box(46, 163, 441, 30), 15, Teal, true);
            Label(g, String.Format(T("Opened {0}/{1}    {2} s    Last 120 reports",
                "已启动 {0} / {1}     用时 {2} 秒     保留最近 120 条", "已啟動 {0} / {1}     經過 {2} 秒     保留最近 120 筆"),
                run.Ready, run.Eligible, run.Elapsed / 1000), Box(488, 163, 310, 30), 14, Muted, false, true);
            if (run.Blocked != null) return;
            Label(g, "ID (HEX)", Box(46, 199, 72, 26), 14, Ink, true);
            Label(g, filterNote, Box(564, 199, 234, 26), 14, invalidFilter ? Amber : Muted);
            if (shownCount > 0 && packetView.TextLength == 0)
                Label(g, invalidFilter ? T("Check the filter", "请检查筛选条件", "請檢查篩選條件") :
                    T("No matching reports", "没有符合筛选条件的报告", "沒有符合篩選條件的報告"),
                    Box(46, 300, 752, 42), 17, Muted, false, true);
        }
    }
}
