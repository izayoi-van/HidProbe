using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HidProbe
{
    // 每段只保存目标接口的报告，不记录键盘、设备路径、序列号、计算机名等信息。
    internal sealed class Segment
    {
        internal int Count, Matches, Mask;
        internal long Started, Ended;
        internal bool Confirmed;
        private int saved;
        private readonly StringBuilder details = new StringBuilder();

        private static int TextHits(string text)
        {
            // 只在匹配时跳过 ECI 和 QR 的 AIM 标识，防止把 \000026 中的连续数字当成扫码内容。
            if (text.IndexOf('\\') >= 0 || text.IndexOf(']') >= 0)
                text = Regex.Replace(text, @"\\[0-9]{6}|\]Q[0-9]", " ");
            int mask = Regex.IsMatch(text, @"(?<![0-9])" + TestCodes.Text[0] + @"(?![0-9])") ? 1 : 0;
            for (int i = 1; i < TestCodes.Text.Length; i++)
                if (text.Contains(TestCodes.Text[i])) mask |= 1 << i;
            return mask;
        }

        internal static int FindSamples(byte[] bytes)
        {
            // Windows 的首字节为报告 ID（未编号时为零），不作为正文。
            if (bytes.Length < 4) return 0;
            string text = Encoding.ASCII.GetString(bytes, 1, bytes.Length - 1);
            int mask = TextHits(text);
            if (text.IndexOf('\0') < 0) return mask;
            // 测试码都在可打印 ASCII 范围。一次取完整的 UTF-16 字符串，兼容两种字节序和不同包头长度。
            foreach (Match m in Regex.Matches(text, @"[\x20-\x7E](?:\x00[\x20-\x7E]){2,}")) {
                int end = m.Index + m.Length;
                if ((m.Index > 0 && text[m.Index - 1] == '\0') || (end < text.Length && text[end] == '\0'))
                    mask |= TextHits(m.Value.Replace("\0", ""));
            }
            return mask;
        }

        internal void Record(int phase, int channel, long time, byte[] data)
        {
            Count++;
            int hits = FindSamples(data);
            bool expected = phase > 0 && (hits & (1 << (phase - 1))) != 0;
            if (expected) Matches++;
            int newHits = hits & ~Mask;
            Mask |= hits;
            // 周期状态包不能挤掉新样本的第一条证据。
            if (Count > 120 && newHits == 0 && !(expected && Matches <= 5)) return;
            saved++;
            AppendPacket(details, channel, time, data);
            if (expected) details.Append("  [含当前样本]");
            details.AppendLine();
        }

        internal static void AppendPacket(StringBuilder details, int channel, long time, byte[] data)
        {
            int n = Math.Min(data.Length, 512);
            details.AppendFormat("+{0,6} ms  HID-{1}  len={2}  ID={3}  HEX={4}", time,
                channel, data.Length, data.Length == 0 ? "--" : data[0].ToString("X2"),
                BitConverter.ToString(data, 0, n).Replace('-', ' '));
            if (n < data.Length) details.Append(" ...");
            details.Append("  ASCII=");
            for (int j = 1; j < n; j++) details.Append(data[j] >= 32 && data[j] < 127 ? (char)data[j] : '.');
        }

        internal void AppendTo(StringBuilder output, int phase)
        {
            string name = phase == 0 ? "静置对照" : "样本 " + TestCodes.Text[phase - 1];
            output.AppendFormat("\r\n[{0}]  +{1} 至 +{2} ms  报告 {3} 条", name, Started, Ended, Count);
            if (phase > 0) output.AppendFormat("  人工确认扫码 {0}  含当前样本文本 {1} 条",
                                               Confirmed ? "是" : "否", Matches);
            output.AppendLine().Append(details);
            if (saved != Count) output.AppendFormat("仅展示 {0} 条，另 {1} 条计入统计。\r\n", saved, Count - saved);
        }
    }

    internal sealed class ProbeRun
    {
        internal const int BaselineMs = 3000, MinimumSampleMs = 2000, MaxMs = 120000;
        internal readonly HidPort Port;
        internal readonly bool Raw;
        internal readonly Queue<string> Recent = new Queue<string>();
        private int rawCount;
        internal readonly Segment[] Segments = { new Segment(), new Segment(), new Segment(), new Segment() };
        private readonly List<HidTarget> candidates;
        private readonly StringBuilder events = new StringBuilder();
        private readonly Stopwatch clock = new Stopwatch();
        private ManualResetEvent stop;
        private int openedOrFailed, ended, failures;
        private string reason;
        internal readonly DateTime Created = DateTime.Now;
        internal string Blocked { get; private set; }
        internal int Phase { get; private set; }  // -1 未开始，0 对照，1..3 样本
        internal bool Stopping { get; private set; }
        internal bool Finished { get; private set; }
        internal int Ready { get; private set; }
        internal bool ReadFailed { get { return Finished && (Ready == 0 || failures > 0 || Ready != Eligible); } }
        internal string LastError { get; private set; }
        private readonly Dictionary<int, int> channelCounts = new Dictionary<int, int>();
        internal int Count { get { return Raw ? rawCount : Segments.Sum(s => s.Count); } }
        internal int Eligible { get { return candidates.Count; } }
        internal bool Busy { get { return stop != null; } }
        internal long Elapsed { get { return clock.ElapsedMilliseconds; } }
        internal long InPhase { get { return Phase < 0 ? 0 : Elapsed - Segments[Phase].Started; } }

        internal ProbeRun(HidPort port, bool raw, string issue = null)
        {
            Port = port;
            Raw = raw;
            Phase = -1;
            candidates = port == null ? new List<HidTarget>() : port.Targets.Where(d => d.CanRead).ToList();
            if (!String.IsNullOrEmpty(issue)) Blocked = issue;
            else if (port == null) Blocked = "请选择 HID 设备和接口，确认后再开始检测。";
            else if (candidates.Count == 0) Blocked = port.Targets[0].Problem ?? "该接口不可读，请选择其他接口。";
        }

        private static string DescribeError(Exception error)
        {
            var win = error as Win32Exception;
            return (win == null ? "" : "Win32 " + win.NativeErrorCode + "  ") + error.Message;
        }

        private void Log(string message)
        {
            events.AppendFormat("+{0,6} ms  {1}\r\n", Elapsed, message);
        }

        // UI 在同一把锁内切换阶段和读取快照。线程只在收到报告或状态发生变化时短暂持锁。
        internal void Start()
        {
            if (Blocked != null || Busy || Finished) return;
            stop = new ManualResetEvent(false);
            clock.Start();
            Log("打开 " + Port.Name + "，只读、共享访问。");
            foreach (var target in candidates) {
                var thread = new Thread(() => Listen(target));
                thread.IsBackground = true;
                try { thread.Start(); }
                catch (Exception e) { failures++; ended++; openedOrFailed++; LastError = DescribeError(e); Log(LastError); }
            }
        }

        private void Listen(HidTarget device)
        {
            int channel = Port.Device.Channels.IndexOf(device) + 1;
            bool reading = false;
            try {
                device.Read(stop, delegate {
                    lock (this) {
                        if (Stopping) return;
                        reading = true;
                        openedOrFailed++;
                        Ready++;
                        channelCounts[channel] = 0;
                        Log("HID-" + channel + " 已开始读取。");
                        if (openedOrFailed == Eligible) BeginPhase(0);
                    }
                }, delegate(byte[] packet) {
                    lock (this) {
                        if (Stopping || Phase < 0) return;
                        int count;
                        channelCounts.TryGetValue(channel, out count);
                        channelCounts[channel] = count + 1;
                        if (Raw) {
                            var line = new StringBuilder();
                            Segment.AppendPacket(line, channel, Elapsed, packet);
                            rawCount++;
                            if (Recent.Count == 120) Recent.Dequeue();
                            Recent.Enqueue(line.ToString());
                        } else Segments[Phase].Record(Phase, channel, Elapsed, packet);
                    }
                });
            } catch (Exception e) {
                lock (this) {
                    failures++;
                    LastError = "HID-" + channel + " 读取失败。" + DescribeError(e);
                    Log(LastError);
                }
            } finally {
                lock (this) {
                    ended++;
                    if (!reading && !Stopping && ++openedOrFailed == Eligible && Ready > 0)
                        BeginPhase(0);
                    Log("HID-" + channel + " 已停止。");
                }
            }
        }

        private void BeginPhase(int value)
        {
            long now = Elapsed;
            if (Phase >= 0) Segments[Phase].Ended = now;
            Phase = value;
            Segments[value].Started = now;
            Log(Raw ? "开始接收原始数据。" : value == 0 ? "开始静置对照。" : "显示测试码 " + TestCodes.Text[value - 1]);
        }

        internal void Tick()
        {
            if (!Busy) return;
            if (!Stopping) {
                if (ended == Eligible) RequestStop(Ready == 0 ? "打开或挂读失败" : "读取中断");
                else if (Elapsed > MaxMs) RequestStop(Raw ? "已达到 2 分钟采集时限" : "检测超时，未完成全部步骤");
                else if (Phase < 0 && Elapsed >= 8000) RequestStop("打开接口超时");
                else if (!Raw && Phase == 0 && InPhase >= BaselineMs) BeginPhase(1);
            }
            if (Stopping && ended == Eligible) {
                stop.Dispose();
                stop = null;
                clock.Stop();
                Finished = true;
                Stopping = false;
            }
        }

        internal void Confirm()
        {
            if (Raw || !Busy || Stopping || Phase < 1 || InPhase < MinimumSampleMs) return;
            Segments[Phase].Confirmed = true;
            Log("用户确认已扫 " + TestCodes.Text[Phase - 1]);
            if (Phase == 3) RequestStop("完成三个样本");
            else BeginPhase(Phase + 1);
        }

        internal void RequestStop(string why)
        {
            if (!Busy || Stopping) return;
            if (Phase >= 0) Segments[Phase].Ended = Elapsed;
            Stopping = true;
            reason = why;
            Log("停止检测。" + why);
            stop.Set();
        }

        private enum Verdict { Pending, Unconfirmed, Silent, Missing, Idle, Repeated, Matched }

        private Verdict Evaluate(int phase)
        {
            if (Phase < phase) return Verdict.Pending;
            var sample = Segments[phase];
            if (!sample.Confirmed) return Verdict.Unconfirmed;
            if (sample.Count == 0) return Verdict.Silent;
            if (sample.Matches == 0) return Verdict.Missing;
            int bit = 1 << (phase - 1);
            if ((Segments[0].Mask & bit) != 0) return Verdict.Idle;
            if (Segments.Any(other => other.Confirmed && other != sample && (other.Mask & bit) != 0))
                return Verdict.Repeated;
            return Verdict.Matched;
        }

        internal string SampleStatus(int phase)
        {
            switch (Evaluate(phase)) {
                case Verdict.Pending: return "待检测";
                case Verdict.Unconfirmed: return "未确认";
                case Verdict.Silent: return "无报告";
                case Verdict.Missing: return "未匹配";
                case Verdict.Idle: return "静置重复";
                case Verdict.Repeated: return "跨段重复";
                default: return "已匹配";
            }
        }

        internal bool Matched(int phase) { return Evaluate(phase) == Verdict.Matched; }
        internal int MatchedCount { get { return Enumerable.Range(1, TestCodes.Text.Length).Count(Matched); } }

        internal string NextStep()
        {
            if (Port == null) return "连接设备后刷新列表，选择要检测的接口。";
            if (Blocked != null) return "请选择其他可读集合，键鼠和按键集合仅显示信息。";
            if (!Finished) return Raw ? "开始采集后操作设备，观察输入报告是否变化。" : "开始检测后先静置 3 秒，再依次扫描测试码。";
            if (ReadFailed) return "检查设备连接，关闭占用接口的程序后刷新并重试。";
            if (!Raw && !Segments[3].Confirmed) return "请重新检测，扫完全部测试码并逐一确认。";
            if (Count == 0) return "确认设备有响应，再换一个可读接口或集合重试。";
            if (Raw) return "对比操作前后的报告 ID、长度和数据内容。";
            if (Count == Segments[0].Count) return "仅静置时收到报告。请检查接口并重新扫码。";
            if (MatchedCount == TestCodes.Text.Length) return "三个测试码均已匹配。可查看完整报告核对原始数据。";
            if (Enumerable.Range(1, TestCodes.Text.Length).Any(i =>
                    Evaluate(i) == Verdict.Idle || Evaluate(i) == Verdict.Repeated))
                return "重复出现的样本不计入匹配。请按顺序各扫一次。";
            return "请核对完整报告。分包或自定义编码可能无法匹配。";
        }

        internal string Summary()
        {
            if (Blocked != null) return Blocked;
            if (!Busy && !Finished) return "尚未开始检测，仅显示接口信息。";
            if (!Finished) return "未完成检测。";
            if (Ready == 0) return "未能开始读取所选接口。" + (LastError ?? reason);
            if (Raw) {
                if (ReadFailed) return "读取失败或中断，结果不完整。请查看报告。";
                if (Count == 0) return "已打开所选接口，本次未收到输入报告。";
                return "检测结束。所选接口共收到 " + Count + " 条输入报告。";
            }
            int found = MatchedCount;
            if (found >= 2) {
                bool complete = !ReadFailed && Segments[3].Confirmed;
                return (complete ? "" : "检测不完整。") + "所选接口报告中发现 " + found + " 组对应的测试码正文。";
            }
            if (ReadFailed) return "读取失败或中断，结果不完整。请查看报告。";
            if (!Segments[3].Confirmed) return "测试尚未完成，无法判断是否上报扫码内容。";
            if (Count == 0) return "本次未观察到所选接口的输入报告，不能据此判定硬件不支持。";
            if (found == 1) return "有一组样本文本匹配，请结合原始报告复核。";
            return "收到 HID 报告，但尚未确认其中有扫码正文。";
        }

        internal string Report(bool includePackets = true)
        {
            var text = new StringBuilder();
            var version = typeof(ProbeRun).Assembly.GetName().Version;
            text.AppendLine("HidProbe  v" + version.ToString(3) + "  |  " + (Raw ? "原始数据" : "扫码测试") +
                (includePackets ? "  |  完整报告" : "  |  检测摘要（不含原始数据）"));
            text.AppendFormat("本机时间 {0:yyyy-MM-dd HH:mm:ss zzz}\r\n", Created);
            if (Port != null) text.AppendLine("所选设备  " + Port.Device.HardwareId + "    接口  " + Port);
            text.AppendLine("结果  " + Summary());
            text.AppendLine("建议  " + NextStep());
            text.AppendFormat("完成情况  {0}    已启动 {1}/{2}    失败 {3}    收到 {4} 条    用时 {5} ms\r\n",
                reason ?? "未开始", Ready, Eligible, failures, Count, Elapsed);
            if (Port == null) return text.ToString();
            if (!Raw && Finished) {
                text.AppendLine("\r\n[扫码判读]   静置报告 " + Segments[0].Count + " 条");
                for (int i = 1; i < Segments.Length; i++)
                    text.AppendFormat("{0,-12}  {1}    收到 {2} 条    含样本 {3} 条\r\n",
                        TestCodes.Text[i-1], SampleStatus(i), Segments[i].Count, Segments[i].Matches);
            }
            text.AppendLine("\r\n[所选设备的接口]  仅尝试读取选中的非键鼠输入集合");
            for (int i = 0; i < Port.Device.Channels.Count; i++) {
                var d = Port.Device.Channels[i];
                string id = String.IsNullOrEmpty(d.InterfaceId) ? "无 MI 编号" : d.InterfaceId;
                if (!String.IsNullOrEmpty(d.CollectionId)) id += " " + d.CollectionId;
                id += " " + d.UsageName;
                if (Port.Targets.Contains(d)) {
                    id += " [选中]";
                    int count;
                    if (Finished && d.CanRead && channelCounts.TryGetValue(i + 1, out count)) id += " 收到 " + count + " 条";
                }
                text.AppendFormat("HID-{0}  {1}  REV={2:X4}\r\n  UsagePage=0x{3:X4}  Usage=0x{4:X4}  Input={5}  Output={6}  Feature={7}\r\n",
                    i + 1, id, d.Version, d.Page, d.Usage,
                    d.InputSize, d.OutputSize, d.FeatureSize);
                if (!String.IsNullOrEmpty(d.Problem)) text.AppendLine("  " + d.Problem);
            }
            if (!includePackets || !Finished) return text.ToString();
            text.AppendLine("\r\n[检测过程]").Append(events);
            if (Raw) {
                text.AppendLine("\r\n[原始输入报告]  保留最近 120 条，每条前 512 字节。HEX 含报告 ID，ASCII 从第 2 字节开始。");
                foreach (string packet in Recent) text.AppendLine(packet);
                return text.ToString();
            }
            for (int i = 0; i <= Phase; i++) Segments[i].AppendTo(text, i);
            text.AppendLine("\r\n[判读范围]");
            text.AppendLine("只被动读取输入报告。零报告不代表接口不支持，设备也可能需要厂商指令才能启用。");
            text.AppendLine("按人工确认的扫码时段查找单条报告中的 ASCII 或 UTF-16 样本文本。分包和私有编码需查看 HEX。");
            text.AppendLine("匹配时跳过 ECI 和 QR 的 AIM 标识，排除静置或其他已确认时段也出现的样本。原始报告不作修改。");
            text.AppendLine("HEX 含报告 ID，ASCII 从第 2 字节开始。每段保留前 120 条及部分额外匹配报告，每条最多展示 512 字节。");
            return text.ToString();
        }
    }
}
