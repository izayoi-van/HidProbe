using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using static HidProbe.Language;

namespace HidProbe
{
    // Copy and save always use the text without paths and serial numbers.
    // 复制与保存始终使用不含路径和序列号的原文。
    internal sealed class ReportForm : Form
    {
        private readonly ProbeRun run;
        private readonly string summary;
        private string full;
        private readonly TextBox preview;
        private readonly CheckBox includePackets, showIdentifiers;
        private readonly Label hint;
        private readonly Button save;
        internal string SavedPath { get; private set; }
        internal bool FullSaved { get { return SavedPath != null && includePackets.Checked; } }

        internal ReportForm(ProbeRun run, float scale)
        {
            this.run = run;
            summary = run.Report(false);
            Text = T("Test report  ·  HidProbe", "检测报告  ·  HidProbe", "檢測報告  ·  HidProbe");
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            int width = (int)(796 * scale), height = (int)(556 * scale);
            ClientSize = new Size(width, height);
            MinimumSize = Size;
            Font = new Font("Microsoft YaHei UI", 14 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            BackColor = Color.FromArgb(243, 247, 249);
            ForeColor = Color.FromArgb(21, 45, 65);

            var top = new FlowLayoutPanel {
                Dock = DockStyle.Top, Height = (int)(60 * scale), WrapContents = false,
                Padding = new Padding((int)(18 * scale), (int)(14 * scale), 0, 0)
            };
            includePackets = new CheckBox {
                Text = T("Full report", "完整报告", "完整報告"), AutoSize = true, Enabled = run.Finished,
                Margin = new Padding(0, 3, (int)(18 * scale), 0)
            };
            hint = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
            top.Controls.AddRange(new Control[] { includePackets, hint });
            preview = new TextBox {
                Multiline = true, ReadOnly = true, WordWrap = true, MaxLength = 0,
                ScrollBars = ScrollBars.Vertical, BackColor = Color.White, ForeColor = ForeColor,
                AccessibleName = T("Report preview", "报告预览", "報告預覽"), BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle((int)(18 * scale), top.Height, width - (int)(36 * scale), height - (int)(136 * scale)),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            var buttons = new FlowLayoutPanel {
                Dock = DockStyle.Bottom, Height = (int)(76 * scale), FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, (int)(15 * scale), (int)(15 * scale), 0), WrapContents = false
            };
            var close = new Button { Text = T("Close", "关闭", "關閉"), DialogResult = DialogResult.Cancel };
            var copy = new Button { Text = T("Copy summary", "复制摘要", "複製摘要") };
            save = new Button { Text = T("Save summary", "保存摘要", "儲存摘要") };
            foreach (var b in new[] { close, save, copy }) {
                b.Size = new Size((int)(142 * scale), (int)(40 * scale));
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Color.FromArgb(161, 189, 198);
                b.BackColor = Color.White;
                buttons.Controls.Add(b);
            }
            showIdentifiers = new CheckBox {
                Text = T("Paths and serial numbers (preview only)", "显示路径和序列号（仅预览）", "顯示路徑和序號（僅預覽）"),
                AutoSize = true, Enabled = run.Port != null, Margin = new Padding(0, (int)(12 * scale), (int)(16 * scale), 0)
            };
            buttons.Controls.Add(showIdentifiers);
            save.BackColor = Color.FromArgb(0, 105, 115);
            save.ForeColor = Color.White;
            CancelButton = close;
            Controls.AddRange(new Control[] { top, preview, buttons });
            includePackets.CheckedChanged += delegate { ShowPreview(); };
            save.Click += delegate { SaveReport(); };
            showIdentifiers.CheckedChanged += delegate { ShowPreview(); };
            copy.Click += delegate {
                try {
                    Clipboard.SetText(summary);
                    copy.Text = T("Summary copied", "摘要已复制", "已複製摘要");
                } catch (System.Runtime.InteropServices.ExternalException) {
                    MessageBox.Show(this, T("The clipboard is busy. Please try again.", "剪贴板正被占用，请稍后重试。", "剪貼簿使用中，請稍後再試。"), Text);
                }
            };
            ShowPreview();
        }

        private void ShowPreview()
        {
            bool detailed = includePackets.Checked;
            if (detailed && full == null) full = run.Report();
            preview.Text = showIdentifiers.Checked ? run.Report(detailed, showIdentifiers: true) : detailed ? full : summary;
            preview.Select(0, 0);
            preview.ScrollToCaret();
            save.Text = detailed ? T("Save full report", "保存完整报告", "儲存完整報告") : T("Save summary", "保存摘要", "儲存摘要");
            hint.ForeColor = detailed ? Color.FromArgb(148, 78, 6) : Color.FromArgb(69, 95, 113);
            hint.Text = detailed && run.Raw ? T("Includes up to 120 unfiltered reports. Check before sharing.",
                "包含最近 120 条原始报告，不受筛选影响。分享前请检查。", "包含最近 120 筆原始報告，不受篩選影響。分享前請檢查。")
                : detailed ? T("Raw data may include barcodes. Copy summary excludes all raw data.", "包含检测日志和原始数据，可能含有扫码内容。复制按钮仅复制摘要。", "包含檢測記錄與原始資料，可能含有條碼內容。複製按鈕只會複製摘要。")
                : run.Finished ? T("The summary excludes raw data. Select Full report to view and save it.", "默认保存摘要，不含原始数据。勾选后可查看并保存完整报告。", "預設儲存摘要，不含原始資料。勾選後可檢視並儲存完整報告。")
                : T("No data captured yet. You can view and save device and interface details.", "尚未采集数据，可查看并保存设备和接口信息。", "尚未擷取資料，可檢視並儲存裝置和介面資訊。");
        }

        private void WriteReport(string path)
        {
            File.WriteAllText(path, includePackets.Checked ? full : summary, new UTF8Encoding(true));
            SavedPath = path;
        }

        private void SaveReport()
        {
            bool detailed = includePackets.Checked;
            using (var dialog = new SaveFileDialog()) {
                dialog.Title = detailed ? T("Save full report", "保存完整检测报告", "儲存完整檢測報告") : T("Save summary", "保存检测摘要", "儲存檢測摘要");
                dialog.FileName = "HID_" + (run.Port == null ? "" : run.Port.Device.HardwareId + "_") +
                    run.Created.ToString("yyyyMMdd_HHmmss") + (detailed ? ".txt" : "_summary.txt");
                dialog.Filter = T("Text files (*.txt)|*.txt", "文本文件 (*.txt)|*.txt", "文字檔 (*.txt)|*.txt");
                dialog.DefaultExt = "txt";
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try {
                    WriteReport(dialog.FileName);
                    DialogResult = DialogResult.OK;
                } catch (Exception ex) {
                    MessageBox.Show(this, T("Could not save the report. Check the destination and try again.\r\n", "保存失败，请检查目标位置后重试。\r\n", "儲存失敗，請檢查目標位置後再試。\r\n") + ex.Message, Text,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
    }
}
