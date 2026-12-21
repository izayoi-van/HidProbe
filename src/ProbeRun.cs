using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static HidProbe.Language;

namespace HidProbe
{
    // Keep only reports from the selected interface. Omit keyboard input, paths, serial numbers and host names.
    // 每段只保存目标接口的报告，不记录键盘、设备路径、序列号、计算机名等信息。
    internal sealed class Segment
    {
        internal int Count, Matches, Mask;
        internal long Started, Ended;
        internal bool Confirmed;

        // Keep annotations separate so switching languages never alters the captured payload.
        // 标记和报文分开保存，切换语言时保留采集到的原始内容。
        private sealed class PacketLine
        {
            internal string Text;
            internal bool ContainsSample;
        }
        private readonly List<PacketLine> packets = new List<PacketLine>();

        private static int TextHits(string text)
        {
            // Ignore ECI and QR AIM identifiers only during matching so digits in \000026 cannot count as a scan.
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
            // Windows reserves the first byte for the report ID (zero for unnumbered reports).
            // Windows 的首字节为报告 ID（未编号时为零），不作为正文。
            if (bytes.Length < 4) return 0;
            string text = Encoding.ASCII.GetString(bytes, 1, bytes.Length - 1);
            int mask = TextHits(text);
            if (text.IndexOf('\0') < 0) return mask;
            // All samples use printable ASCII. Match complete UTF-16 runs in either byte order at any offset.
            // 测试码都在可打印 ASCII 范围。一次取完整的 UTF-16 字符串，兼容两种字节序和不同包头长度。
            foreach (Match m in Regex.Matches(text, @"[\x20-\x7E](?:\x00[\x20-\x7E]){2,}")) {
                int end = m.Index + m.Length;
                string value = m.Value.Replace("\0", "");
                int hits = TextHits(value);
                // Keep digit boundaries. If neither end has a zero, omit the unpaired header (BE) or trailer (LE).
                // 保留整段数字边界。两端都缺零字节时，分别去掉大端包头或小端包尾的单个字节。
                if (hits != 0 && (m.Index == 0 || text[m.Index - 1] != '\0') && (end == text.Length || text[end] != '\0'))
                    hits &= TextHits(value.Substring(1)) | TextHits(value.Substring(0, value.Length - 1));
                mask |= hits;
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
            // Keep the first evidence of a new sample even after many periodic status reports.
            // 周期状态包不能挤掉新样本的第一条证据。
            if (Count > 120 && newHits == 0 && !(expected && Matches <= 5)) return;
            packets.Add(new PacketLine { Text = new RawPacket(channel, time, data).ToString(), ContainsSample = expected });
        }

        internal void AppendTo(StringBuilder output, int phase)
        {
            string name = phase == 0 ? T("Idle baseline", "静置对照", "靜置對照") :
                T("Sample ", "样本 ", "樣本 ") + TestCodes.Text[phase - 1];
            output.AppendFormat(T("\r\n[{0}]  +{1} to +{2} ms  Reports {3}",
                "\r\n[{0}]  +{1} 至 +{2} ms  报告 {3} 条", "\r\n[{0}]  +{1} 至 +{2} ms  報告 {3} 筆"),
                name, Started, Ended, Count);
            if (phase > 0) output.AppendFormat(T("  Scan confirmed {0}  Reports containing sample {1}",
                "  人工确认扫码 {0}  含当前样本文本 {1} 条", "  手動確認掃描 {0}  含目前樣本文字的報告 {1} 筆"),
                Confirmed ? T("Yes", "是", "是") : T("No", "否", "否"), Matches);
            output.AppendLine();
            foreach (var packet in packets) {
                output.Append(packet.Text);
                if (packet.ContainsSample) output.Append(T("  [Contains sample]", "  [含当前样本]", "  [含目前樣本]"));
                output.AppendLine();
            }
            if (packets.Count != Count) output.AppendFormat(T("Reports shown {0}. Counted but omitted {1}.\r\n",
                "仅展示 {0} 条，另 {1} 条计入统计。\r\n", "僅顯示 {0} 筆，另有 {1} 筆已計入統計。\r\n"), packets.Count, Count - packets.Count);
        }
    }

    internal sealed class ProbeRun
    {
        internal const int BaselineMs = 3000, MinimumSampleMs = 2000, MaxMs = 120000;
        internal readonly HidPort Port;
        internal readonly bool Raw;
        internal readonly Queue<RawPacket> Recent = new Queue<RawPacket>();
        internal long ReceivedBytes { get; private set; }
        private int rawCount;
        private long rawIdleMs;
        internal readonly Segment[] Segments = { new Segment(), new Segment(), new Segment(), new Segment() };
        private readonly List<HidTarget> candidates;
        private readonly List<LocalizedText> events = new List<LocalizedText>();
        private readonly Stopwatch clock = new Stopwatch();
        private ManualResetEvent stop;
        private Timer captureLimit;
        private int openedOrFailed, ended, failures;
        private bool stoppedByUser;
        private readonly LocalizedText blocked;
        private LocalizedText reason, lastError;
        internal readonly DateTime Created = DateTime.Now;
        internal string Blocked { get { return blocked?.ToString(); } }
        // -1 before starting, 0 for the idle baseline, 1..3 for samples.
        // -1 未开始，0 对照，1..3 样本。
        internal int Phase { get; private set; }
        internal bool Stopping { get; private set; }
        internal bool Finished { get; private set; }
        internal int Ready { get; private set; }
        internal bool StoppedWhileOpening { get { return Finished && stoppedByUser && Ready < Eligible && failures == 0; } }
        internal bool ReadFailed { get { return Finished && (failures > 0 || (!stoppedByUser && Ready != Eligible)); } }
        internal string LastError { get { return lastError?.ToString(); } }
        private readonly Dictionary<int, int> channelCounts = new Dictionary<int, int>();
        internal int Count { get { return Raw ? rawCount : Segments.Sum(s => s.Count); } }
        internal int Eligible { get { return candidates.Count; } }
        internal bool Busy { get { return stop != null; } }
        internal long Elapsed { get { return clock.ElapsedMilliseconds; } }
        internal long InPhase
        {
            get {
                if (Phase < 0) return 0;
                var segment = Segments[Phase];
                if (!Raw) return Elapsed - segment.Started;
                // Only count time when reports can be accepted, including during a paused view.
                // 仅统计可接收报文的时段，暂停显示时仍在采集。
                long end = Stopping || Finished || openedOrFailed == ended ? segment.Ended : Elapsed;
                return Math.Max(0, Math.Min(end, MaxMs) - segment.Started - rawIdleMs);
            }
        }

        internal ProbeRun(HidPort port, bool raw, LocalizedText issue = null)
        {
            Port = port;
            Raw = raw;
            Phase = -1;
            candidates = port == null ? new List<HidTarget>() : port.Targets.Where(d => d.CanRead).ToList();
            if (!String.IsNullOrEmpty(issue?.ToString())) blocked = issue;
            else if (port == null) blocked = Pair("Select an HID device and interface before starting.",
                "请选择 HID 设备和接口，确认后再开始检测。", "請選擇 HID 裝置和介面，確認後再開始檢測。");
            else if (candidates.Count == 0) blocked = port.Targets[0].ProblemText ??
                Pair("Cannot read this interface. Select another one.", "该接口不可读，请选择其他接口。", "無法讀取此介面，請選擇其他介面。");
        }

        private static LocalizedText DescribeError(Exception error)
        {
            var win = error as Win32Exception;
            if (win != null) return "Win32 " + win.NativeErrorCode + "  " + win.Message;
            return ErrorText(error);
        }

        private void Log(LocalizedText message)
        {
            string stamp = String.Format("+{0,6} ms  ", Elapsed);
            events.Add(Pair(stamp + message.En, stamp + message.Zh, stamp + message.Tw));
        }

        // The UI reads snapshots and switches phases under one lock. Workers use it only for reports or state changes.
        // UI 在同一把锁内切换阶段和读取快照。线程只在收到报告或状态发生变化时短暂持锁。
        internal void Start()
        {
            if (Blocked != null || Busy || Finished) return;
            stop = new ManualResetEvent(false);
            clock.Start();
            captureLimit = new Timer(OnCaptureLimit, null, MaxMs, Timeout.Infinite);
            var name = Port.NameText;
            Log(Pair("Opening " + name.En + " for shared, read-only access.",
                "打开 " + name.Zh + "，只读、共享访问。", "以唯讀、共用模式開啟 " + name.Tw + "。"));
            foreach (var target in candidates) {
                var thread = new Thread(() => Listen(target));
                thread.IsBackground = true;
                try { thread.Start(); }
                catch (Exception e) {
                    failures++;
                    ended++;
                    openedOrFailed++;
                    lastError = DescribeError(e);
                    Log(lastError);
                }
            }
        }

        private void Listen(HidTarget device)
        {
            int channel = Port.Device.Channels.IndexOf(device) + 1;
            bool reading = false;
            try {
                device.Read(stop, delegate {
                    lock (this) {
                        if (Stopping || StopIfExpired(Elapsed)) return;
                        reading = true;
                        openedOrFailed++;
                        Ready++;
                        channelCounts[channel] = 0;
                        Log(Pair($"Reading HID-{channel}.", $"HID-{channel} 已开始读取。", $"HID-{channel} 已開始讀取。"));
                        // Raw reports start with the first reader. Scans need a shared idle baseline.
                        // 原始模式从首个集合就绪时收包，扫码模式等待所有集合再统一静置。
                        if (Raw ? Ready == 1 : openedOrFailed == Eligible) BeginPhase(0);
                        else if (Raw && openedOrFailed == ended + 1)
                            rawIdleMs += Elapsed - Segments[0].Ended;
                    }
                }, delegate(byte[] packet) {
                    lock (this) {
                        long now = Elapsed;
                        if (Stopping || StopIfExpired(now) || Phase < 0) return;
                        int count;
                        channelCounts.TryGetValue(channel, out count);
                        channelCounts[channel] = count + 1;
                        if (Raw) {
                            rawCount++;
                            ReceivedBytes += packet.Length;
                            if (Recent.Count == 120) Recent.Dequeue();
                            Recent.Enqueue(new RawPacket(channel, now, packet));
                        } else Segments[Phase].Record(Phase, channel, now, packet);
                    }
                });
            } catch (Exception e) {
                lock (this) {
                    failures++;
                    var detail = DescribeError(e);
                    lastError = Pair($"HID-{channel} read failed. {detail.En}",
                        $"HID-{channel} 读取失败。{detail.Zh}", $"HID-{channel} 讀取失敗。{detail.Tw}");
                    Log(lastError);
                }
            } finally {
                lock (this) {
                    ended++;
                    // An interface still opening cannot receive reports after the last active reader exits.
                    // 最后一个正在读取的集合退出后，仍在打开的集合暂时无法收包。
                    if (Raw && reading && !Stopping && openedOrFailed == ended)
                        Segments[0].Ended = Elapsed;
                    if (!reading && !Stopping && ++openedOrFailed == Eligible && !Raw && Ready > 0)
                        BeginPhase(0);
                    Log(Pair($"HID-{channel} stopped.", $"HID-{channel} 已停止。", $"HID-{channel} 已停止。"));
                }
            }
        }

        private void BeginPhase(int value)
        {
            long now = Elapsed;
            if (Phase >= 0) Segments[Phase].Ended = now;
            Phase = value;
            Segments[value].Started = now;
            if (Raw) Log(Pair("Started capturing raw data.", "开始接收原始数据。", "開始接收原始資料。"));
            else if (value == 0) Log(Pair("Started idle baseline.", "开始静置对照。", "開始靜置對照。"));
            else {
                string code = TestCodes.Text[value - 1];
                Log(Pair("Showing test code " + code, "显示测试码 " + code, "顯示測試碼 " + code));
            }
        }

        // Wake idle readers even when the UI cannot dispatch its timer. The stopwatch sets the cutoff.
        // 界面无法处理计时消息时也要结束挂读，截止时间以秒表为准。
        private void OnCaptureLimit(object state)
        {
            lock (this) {
                if (!Busy || Stopping || ended == Eligible) return;
                long now = Elapsed;
                if (!StopIfExpired(now)) captureLimit.Change(MaxMs - (int)now, Timeout.Infinite);
            }
        }

        private LocalizedText LimitReason()
        {
            return Raw ?
                Pair("Two-minute capture limit reached", "已达到 2 分钟采集时限", "已達 2 分鐘擷取時限") :
                Pair("Test timed out before all steps were complete", "检测超时，未完成全部步骤", "檢測逾時，尚未完成所有步驟");
        }

        private bool StopIfExpired(long now)
        {
            if (now < MaxMs) return false;
            RequestStop(LimitReason());
            return true;
        }

        internal void Tick()
        {
            if (!Busy) return;
            if (!Stopping && ended == Eligible) RequestStop(Ready == 0 ?
                Pair("Failed to open or start reading", "打开或挂读失败", "無法開啟介面或開始讀取") :
                Pair("Read interrupted", "读取中断", "讀取中斷"));
            if (!Stopping && !StopIfExpired(Elapsed)) {
                if (openedOrFailed < Eligible && Elapsed >= 8000) RequestStop(Pair("Timed out opening the interface",
                    "打开接口超时", "開啟介面逾時"));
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
            if (Raw || !Busy || Stopping || StopIfExpired(Elapsed) || Phase < 1 || InPhase < MinimumSampleMs) return;
            Segments[Phase].Confirmed = true;
            string code = TestCodes.Text[Phase - 1];
            Log(Pair("User confirmed scan of " + code, "用户确认已扫 " + code, "使用者確認已掃描 " + code));
            if (Phase == 3) RequestStop(Pair("All three samples completed", "完成三个样本", "已完成三個樣本"));
            else BeginPhase(Phase + 1);
        }

        internal void RequestStop(LocalizedText why, bool byUser = false)
        {
            if (!Busy || Stopping) return;
            long now = Elapsed;
            if (byUser && now >= MaxMs) {
                why = LimitReason();
                byUser = false;
            }
            if (Phase >= 0 && (!Raw || openedOrFailed > ended)) Segments[Phase].Ended = now;
            Stopping = true;
            captureLimit?.Dispose();
            stoppedByUser = byUser;
            reason = why;
            Log(Pair("Stopped. " + why?.En, "停止检测。" + why?.Zh, "停止檢測。" + why?.Tw));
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
                case Verdict.Pending: return T("Pending", "待检测", "待檢測");
                case Verdict.Unconfirmed: return T("Unconfirmed", "未确认", "未確認");
                case Verdict.Silent: return T("No reports", "无报告", "無報告");
                case Verdict.Missing: return T("No match", "未匹配", "未符合");
                case Verdict.Idle: return T("Seen at idle", "静置重复", "靜置重複");
                case Verdict.Repeated: return T("Repeated", "跨段重复", "跨時段重複");
                default: return T("Matched", "已匹配", "已符合");
            }
        }

        internal bool Matched(int phase) { return Evaluate(phase) == Verdict.Matched; }
        internal int MatchedCount { get { return Enumerable.Range(1, TestCodes.Text.Length).Count(Matched); } }

        internal string NextStep()
        {
            if (Port == null) return T("Connect a device, refresh and select an interface.",
                "连接设备后刷新列表，选择要检测的接口。", "連接裝置後重新整理清單，選擇要檢測的介面。");
            if (Blocked != null) return T("Choose another collection. Keys and mice are view only.",
                "请选择其他可读集合，键鼠和按键集合仅显示信息。", "請選擇其他可讀集合。鍵盤、滑鼠和按鍵僅供檢視。");
            if (!Finished) return Raw ?
                T("Start capture and use the device to see if reports change.",
                    "开始采集后操作设备，观察输入报告是否变化。", "開始擷取後操作裝置，觀察輸入報告是否有變化。") :
                T("Start the test, wait 3 seconds and scan the codes in order.",
                    "开始检测后先静置 3 秒，再依次扫描测试码。", "開始檢測後先靜置 3 秒，再依序掃描測試碼。");
            if (ReadFailed) return T("Check the connection, close other HID apps and refresh.",
                "检查设备连接，关闭占用接口的程序后刷新并重试。", "檢查裝置連線，關閉佔用介面的程式後重新整理並重試。");
            if (StoppedWhileOpening) return T("Retry and wait for all selected collections to open.",
                "请重新检测，等待所选集合全部就绪。", "請重新檢測，等待所選集合全部就緒。");
            if (!Raw && !Segments[3].Confirmed) return T("Retry and confirm each of the three scans.",
                "请重新检测，扫完全部测试码并逐一确认。", "請重新檢測，掃描所有測試碼並逐一確認。");
            if (Count == 0) return T("Check the device and try a different interface.",
                "确认设备有响应，再换一个可读接口或集合重试。", "確認裝置有回應，再換一個可讀取的介面或集合重試。");
            if (Raw) return T("Compare IDs, lengths and data before and after use.",
                "对比操作前后的报告 ID、长度和数据内容。", "比較操作前後的報告 ID、長度及資料內容。");
            if (Count == Segments[0].Count) return T("Reports only at idle. Check the interface and retry.",
                "仅静置时收到报告。请检查接口并重新扫码。", "僅在靜置時收到報告。請檢查介面並重新掃描。");
            if (MatchedCount == TestCodes.Text.Length) return T("All codes matched. Verify the data in the full report.",
                "三个测试码均已匹配。可查看完整报告核对原始数据。", "三個測試碼皆符合。可查看完整報告核對原始資料。");
            if (Enumerable.Range(1, TestCodes.Text.Length).Any(i =>
                    Evaluate(i) == Verdict.Idle || Evaluate(i) == Verdict.Repeated))
                return T("Duplicates excluded. Scan each code once, in order.",
                    "重复出现的样本不计入匹配。请按顺序各扫一次。", "重複出現的樣本不列入比對結果。請依序各掃描一次。");
            return T("Check the full report for split or custom-encoded data.",
                "请核对完整报告。分包或自定义编码可能无法匹配。", "請核對完整報告。分割封包或自訂編碼可能影響比對。");
        }

        internal string Summary()
        {
            if (Blocked != null) return Blocked;
            if (!Busy && !Finished) return T("Test not started. Only interface information is available.",
                "尚未开始检测，仅显示接口信息。", "尚未開始檢測，僅顯示介面資訊。");
            if (!Finished) return T("Test incomplete.", "未完成检测。", "尚未完成檢測。");
            if (StoppedWhileOpening) return T("Stopped by the user before all selected collections were ready.",
                "所选集合尚未全部就绪，已手动停止检测。", "所選集合尚未全部就緒，已手動停止檢測。");
            if (Ready == 0) return T("Could not start reading. ", "未能开始读取所选接口。", "無法開始讀取所選介面。") +
                (LastError ?? reason?.ToString());
            int found = Raw ? 0 : MatchedCount;
            if (ReadFailed && found < 2)
                return T("Read failed or stopped early. See the report for partial results.",
                    "读取失败或中断，结果不完整。请查看报告。", "讀取失敗或中斷，結果不完整。請查看報告。");
            if (Raw) {
                if (Count == 0) return T("The interface opened but sent no input reports.",
                    "已打开所选接口，本次未收到输入报告。", "已開啟所選介面，本次未收到輸入報告。");
                return T(Count == 1 ? "Capture complete. Received 1 input report." :
                    $"Capture complete. Received {Count} input reports.",
                    $"检测结束。所选接口共收到 {Count} 条输入报告。",
                    $"檢測結束。所選介面共收到 {Count} 筆輸入報告。");
            }
            if (found >= 2) {
                bool complete = !ReadFailed && Segments[3].Confirmed;
                return (complete ? "" : T("Test incomplete. ", "检测不完整。", "檢測不完整。")) +
                    T($"Found {found} test codes in reports from this interface.",
                        $"所选接口报告中发现 {found} 组对应的测试码正文。", $"所選介面的報告中有 {found} 組文字符合測試碼。");
            }
            if (!Segments[3].Confirmed) return T("Test incomplete. Scan data could not be verified.",
                "测试尚未完成，无法判断是否上报扫码内容。", "測試尚未完成，無法判斷介面是否傳回掃描內容。");
            if (Count == 0) return T("No input reports received. Device support remains unknown.",
                "本次未观察到所选接口的输入报告，不能据此判定硬件不支持。", "本次未收到所選介面的輸入報告，無法據此判定硬體不支援。");
            if (found == 1) return T("One sample matched. Check the raw reports to verify it.",
                "有一组样本文本匹配，请结合原始报告复核。", "有一組文字符合樣本，請核對原始報告。");
            return T("HID reports received. Scan data could not be verified.",
                "收到 HID 报告，但尚未确认其中有扫码正文。", "已收到 HID 報告，但尚未確認其中是否包含掃描內容。");
        }

        internal string Report(bool includePackets = true, bool showIdentifiers = false)
        {
            var text = new StringBuilder();
            var version = typeof(ProbeRun).Assembly.GetName().Version;
            text.AppendLine("HidProbe  v" + version.ToString(3) + "  |  " +
                (Raw ? T("Raw data", "原始数据", "原始資料") : T("Scan test", "扫码测试", "掃描測試")) +
                (includePackets ? T("  |  Full report", "  |  完整报告", "  |  完整報告") :
                    T("  |  Summary (no raw data)", "  |  检测摘要（不含原始数据）", "  |  檢測摘要（不含原始資料）")));
            text.AppendFormat(T("Local time ", "本机时间 ", "本機時間 ") + "{0:yyyy-MM-dd HH:mm:ss zzz}\r\n", Created);
            if (Port != null) text.AppendLine(T("Device  ", "所选设备  ", "所選裝置  ") + Port.Device.HardwareId +
                T("    Interface  ", "    接口  ", "    介面  ") + Port);
            text.AppendLine(T("Result  ", "结果  ", "結果  ") + Summary());
            text.AppendLine(T("Next step  ", "建议  ", "建議  ") + NextStep());
            text.AppendFormat(T("Status  {0}    Started {1}/{2}    Failed {3}    Reports {4}    Elapsed {5} ms\r\n",
                "完成情况  {0}    已启动 {1}/{2}    失败 {3}    收到 {4} 条    用时 {5} ms\r\n",
                "完成情形  {0}    已啟動 {1}/{2}    失敗 {3}    收到 {4} 筆    耗時 {5} ms\r\n"),
                reason?.ToString() ?? T("Not started", "未开始", "未開始"), Ready, Eligible, failures, Count, Elapsed);
            if (Port == null) return text.ToString();
            if (Raw && Finished)
                text.AppendFormat(T("Received  {0} B\r\n", "接收总量  {0} B\r\n", "接收總量  {0} B\r\n"), ReceivedBytes);
            if (!Raw && Finished) {
                text.AppendFormat(T("\r\n[Scan results]   Idle reports {0}\r\n",
                    "\r\n[扫码判读]   静置报告 {0} 条\r\n", "\r\n[掃描判讀]   靜置報告 {0} 筆\r\n"), Segments[0].Count);
                for (int i = 1; i < Segments.Length; i++)
                    text.AppendFormat(T("{0,-12}  {1}    Reports {2}    Containing sample {3}\r\n",
                        "{0,-12}  {1}    收到 {2} 条    含样本 {3} 条\r\n",
                        "{0,-12}  {1}    收到 {2} 筆    含樣本 {3} 筆\r\n"),
                        TestCodes.Text[i-1], SampleStatus(i), Segments[i].Count, Segments[i].Matches);
            }
            text.AppendLine(T("\r\n[Device interfaces]  Reads are limited to selected input collections. Keyboard and mouse collections are excluded.",
                "\r\n[所选设备的接口]  仅尝试读取选中的非键鼠输入集合",
                "\r\n[所選裝置的介面]  僅嘗試讀取所選的輸入集合，排除鍵盤及滑鼠"));
            for (int i = 0; i < Port.Device.Channels.Count; i++) {
                var d = Port.Device.Channels[i];
                string id = String.IsNullOrEmpty(d.InterfaceId) ? T("No MI number", "无 MI 编号", "無 MI 編號") : d.InterfaceId;
                if (!String.IsNullOrEmpty(d.CollectionId)) id += " " + d.CollectionId;
                id += " " + d.UsageName;
                if (Port.Targets.Contains(d)) {
                    id += T(" [Selected]", " [选中]", " [已選取]");
                    int count;
                    if (Finished && d.CanRead && channelCounts.TryGetValue(i + 1, out count))
                        id += T($" Reports {count}", $" 收到 {count} 条", $" 收到 {count} 筆");
                }
                text.AppendFormat("HID-{0}  {1}  REV={2:X4}\r\n  UsagePage=0x{3:X4}  Usage=0x{4:X4}  Input={5}  Output={6}  Feature={7}\r\n",
                    i + 1, id, d.Version, d.Page, d.Usage,
                    d.InputSize, d.OutputSize, d.FeatureSize);
                if (!String.IsNullOrEmpty(d.Manufacturer))
                    text.AppendLine(T("  Manufacturer  ", "  厂商  ", "  廠商  ") + d.Manufacturer);
                if (showIdentifiers) {
                    text.AppendLine(T("  Serial number  ", "  序列号  ", "  序號  ") + (String.IsNullOrEmpty(d.SerialNumber) ? "—" : d.SerialNumber));
                    text.AppendLine(T("  Device path  ", "  设备路径  ", "  裝置路徑  ") + (String.IsNullOrEmpty(d.Path) ? "—" : d.Path));
                }
                if (!String.IsNullOrEmpty(d.Problem)) text.AppendLine("  " + d.Problem);
            }
            if (!includePackets || !Finished) return text.ToString();
            text.AppendLine(T("\r\n[Test log]", "\r\n[检测过程]", "\r\n[檢測過程]"));
            foreach (var entry in events) text.AppendLine(entry.ToString());
            if (Raw) {
                text.AppendLine(T("\r\n[Raw input reports]  First 512 bytes of each of the latest 120 reports. HEX includes the report ID. ASCII starts at byte 2.",
                    "\r\n[原始输入报告]  保留最近 120 条，每条前 512 字节。HEX 含报告 ID，ASCII 从第 2 字节开始。",
                    "\r\n[原始輸入報告]  保留最近 120 筆，每筆前 512 個位元組。HEX 含報告 ID，ASCII 從第 2 個位元組開始。"));
                foreach (var packet in Recent) text.AppendLine(packet.ToString());
                return text.ToString();
            }
            for (int i = 0; i <= Phase; i++) Segments[i].AppendTo(text, i);
            text.AppendLine(T("\r\n[How to interpret the results]", "\r\n[判读范围]", "\r\n[判讀範圍]"));
            text.AppendLine(T("HidProbe reads input reports passively. A silent interface may need a vendor command to start sending reports.",
                "只被动读取输入报告。零报告不代表接口不支持，设备也可能需要厂商指令才能启用。",
                "僅被動讀取輸入報告。未收到報告不表示介面不支援，裝置也可能需要原廠指令才能啟用。"));
            text.AppendLine(T("Each confirmed scan is checked for ASCII or UTF-16 sample text within a single report. Check HEX for split or custom-encoded data.",
                "按人工确认的扫码时段查找单条报告中的 ASCII 或 UTF-16 样本文本。分包和私有编码需查看 HEX。",
                "在手動確認的掃描時段內，逐筆搜尋報告中的 ASCII 或 UTF-16 樣本文字。若使用分割封包或專屬編碼，請查看 HEX。"));
            text.AppendLine(T("Matching ignores ECI and QR AIM identifiers and excludes samples also seen at idle or during another confirmed scan. Raw reports are unchanged.",
                "匹配时跳过 ECI 和 QR 的 AIM 标识，排除静置或其他已确认时段也出现的样本。原始报告不作修改。",
                "比對時略過 ECI 及 QR 的 AIM 識別碼，排除靜置或其他已確認時段也出現的樣本。原始報告維持不變。"));
            text.AppendLine(T("HEX includes the report ID. ASCII starts at byte 2. Each phase keeps the first 120 reports and selected later matches, showing up to 512 bytes each.",
                "HEX 含报告 ID，ASCII 从第 2 字节开始。每段保留前 120 条及部分额外匹配报告，每条最多展示 512 字节。",
                "HEX 含報告 ID，ASCII 從第 2 個位元組開始。每個時段保留前 120 筆及部分額外符合樣本的報告，每筆最多顯示 512 個位元組。"));
            return text.ToString();
        }
    }
}
