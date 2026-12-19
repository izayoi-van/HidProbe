using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace HidProbe
{
    // 仅查看已停止的检测或接口信息。预览和保存使用同一份文本。
    internal sealed class ReportForm : Form
    {
        private readonly ProbeRun run;
        private readonly string summary;
        private string full;
        private readonly TextBox preview;
        private readonly CheckBox includePackets;
        private readonly Label hint;
        private readonly Button save;
        internal string SavedPath { get; private set; }
        internal bool FullSaved { get { return SavedPath != null && includePackets.Checked; } }

        internal ReportForm(ProbeRun run, float scale)
        {
            this.run = run;
            summary = run.Report(false);
            Text = "检测报告  ·  HidProbe";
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
                Text = "完整报告", AutoSize = true, Enabled = run.Finished,
                Margin = new Padding(0, 3, (int)(18 * scale), 0)
            };
            hint = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
            top.Controls.AddRange(new Control[] { includePackets, hint });
            preview = new TextBox {
                Multiline = true, ReadOnly = true, WordWrap = true, MaxLength = 0,
                ScrollBars = ScrollBars.Vertical, BackColor = Color.White, ForeColor = ForeColor,
                AccessibleName = "报告预览", BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle((int)(18 * scale), top.Height, width - (int)(36 * scale), height - (int)(136 * scale)),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            var buttons = new FlowLayoutPanel {
                Dock = DockStyle.Bottom, Height = (int)(76 * scale), FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, (int)(15 * scale), (int)(15 * scale), 0), WrapContents = false
            };
            var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel };
            var copy = new Button { Text = "复制摘要" };
            save = new Button { Text = "保存摘要" };
            foreach (var b in new[] { close, save, copy }) {
                b.Size = new Size((int)(142 * scale), (int)(40 * scale));
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Color.FromArgb(161, 189, 198);
                b.BackColor = Color.White;
                buttons.Controls.Add(b);
            }
            save.BackColor = Color.FromArgb(0, 105, 115);
            save.ForeColor = Color.White;
            CancelButton = close;
            Controls.AddRange(new Control[] { top, preview, buttons });
            includePackets.CheckedChanged += delegate { ShowPreview(); };
            save.Click += delegate { SaveReport(); };
            copy.Click += delegate {
                try {
                    Clipboard.SetText(summary);
                    copy.Text = "摘要已复制";
                } catch (System.Runtime.InteropServices.ExternalException) {
                    MessageBox.Show(this, "剪贴板正被占用，请稍后重试。", Text);
                }
            };
            ShowPreview();
        }

        private void ShowPreview()
        {
            bool detailed = includePackets.Checked;
            if (detailed && full == null) full = run.Report();
            preview.Text = detailed ? full : summary;
            preview.Select(0, 0);
            preview.ScrollToCaret();
            save.Text = detailed ? "保存完整报告" : "保存摘要";
            hint.ForeColor = detailed ? Color.FromArgb(148, 78, 6) : Color.FromArgb(69, 95, 113);
            hint.Text = detailed ? "包含检测日志和原始数据，可能含有扫码内容。复制按钮仅复制摘要。"
                : run.Finished ? "默认保存摘要，不含原始数据。勾选后可查看并保存完整报告。"
                : "尚未采集数据，可查看并保存设备和接口信息。";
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
                dialog.Title = detailed ? "保存完整检测报告" : "保存检测摘要";
                dialog.FileName = "HID_" + (run.Port == null ? "" : run.Port.Device.HardwareId + "_") +
                    run.Created.ToString("yyyyMMdd_HHmmss") + (detailed ? ".txt" : "_summary.txt");
                dialog.Filter = "文本文件 (*.txt)|*.txt";
                dialog.DefaultExt = "txt";
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try {
                    WriteReport(dialog.FileName);
                    DialogResult = DialogResult.OK;
                } catch (Exception ex) {
                    MessageBox.Show(this, "保存失败，请检查目标位置后重试。\r\n" + ex.Message, Text,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
    }
}
