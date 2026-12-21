using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static HidProbe.Language;

namespace HidProbe
{
    internal sealed class HidTarget
    {
        internal string Path, InstanceId, GroupId;
        internal string InterfaceId = "", CollectionId = "", ProductName = "";
        internal string Manufacturer = "", SerialNumber = "";
        internal ushort Vendor, Product, Page, Usage, InputSize, OutputSize, FeatureSize, Version;

        internal LocalizedText ProblemText;
        internal string Problem
        {
            get { return ProblemText?.ToString(); }
            set { ProblemText = value; }
        }

        internal bool CanRead
        {
            get
            {
                return String.IsNullOrEmpty(Problem) && !String.IsNullOrEmpty(Path)
                    && !String.IsNullOrEmpty(InstanceId) && !String.IsNullOrEmpty(GroupId)
                    && InputProblem() == null;
            }
        }

        // Check the USB HID POS barcode scanner usage separately from any scan data received.
        // USB HID POS，条码扫描器应用集合。用途声明与实际收到的扫码数据分开判读。
        internal bool IsScanner { get { return Page == 0x8C && Usage == 0x02; } }

        internal string UsageName
        {
            get
            {
                if (Page == 0 || Usage == 0) return T("Unknown usage", "用途未知", "用途不明");
                if (IsScanner) return T("Barcode scanner", "条码扫描器", "條碼掃描器");
                if (Page == 0x8C) return T("Barcode device", "条码设备", "條碼裝置");
                if (Page >= 0xFF00) return T("Vendor-defined", "厂商自定义", "廠商自訂");
                if (Page == 1 && Usage == 6) return T("Keyboard", "键盘", "鍵盤");
                if (Page == 1 && Usage == 2) return T("Mouse", "鼠标", "滑鼠");
                if (IsKeyboardOrMouse(Page, Usage)) return T("Buttons or system controls", "按键或系统控制", "按鍵或系統控制");
                return T("Other HID collection", "其他 HID 集合", "其他 HID 集合");
            }
        }

        private LocalizedText InputProblem()
        {
            if (Page == 0 || Usage == 0)
                return Pair("Excluded because the collection usage is unknown.", "无法确认集合用途，已排除。", "無法確認集合用途，已排除。");
            if (IsKeyboardOrMouse(Page, Usage))
                return Pair("Keyboard, mouse and button collections are excluded.", "键鼠或按键集合，已排除。", "已排除鍵盤、滑鼠或按鍵集合。");
            return InputSize == 0 ? Pair("This collection has no input reports.", "此集合没有输入报告。", "此集合沒有輸入報告。") : null;
        }

        internal static bool IsKeyboardOrMouse(ushort page, ushort usage)
        {
            // Exclude keyboard, button, consumer control, pointer, mouse, keypad and system control collections.
            // 键盘、按键、消费控制、指针、鼠标、数字键盘和系统控制集合。
            return page == 0x07 || page == 0x09 || page == 0x0c
                || (page == 0x01 && (usage == 1 || usage == 2 || usage == 6 || usage == 7 || usage >= 0x80));
        }

        private static string DeviceId(uint node)
        {
            // Reserve MAX_DEVICE_ID_LEN characters for the device instance ID.
            // 为设备实例 ID 预留 MAX_DEVICE_ID_LEN 个字符。
            var id = new StringBuilder(200);
            return CM_Get_Device_IDW(node, id, id.Capacity, 0) == 0 ? id.ToString() : null;
        }

        private void Identify(uint node)
        {
            InstanceId = DeviceId(node);
            if (String.IsNullOrEmpty(InstanceId))
                throw new LocalizedIOException(Pair(
                    "Could not get the HID device instance. Refresh the list.",
                    "无法获取 HID 设备实例，请刷新。", "無法取得 HID 裝置執行個體，請重新整理。"));

            // Read interface and collection numbers from the device ID segment only. The instance suffix may contain similar text.
            // 只从设备标识段取接口和集合编号，实例尾部可能包含相同字符。
            GroupId = InstanceId;
            string[] parts = InstanceId.Split('\\');
            if (parts.Length < 2) return;
            string model = parts[1].ToUpperInvariant();
            InterfaceId = Regex.Match(model, @"(?:^|&)(MI_[0-9A-F]{2})(?:&|$)").Groups[1].Value;
            CollectionId = Regex.Match(model, @"(?:^|&)(COL[0-9A-F]{2})(?:&|$)").Groups[1].Value;
            var ids = Regex.Match(model, @"^VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&|$)");
            if (ids.Success)
            {
                // Keep the IDs if the attribute query fails. Revalidate the handle before reading.
                // 保留属性查询失败时可用于定位设备的标识，实际读取前仍须重新验证句柄。
                Vendor = Convert.ToUInt16(ids.Groups[1].Value, 16);
                Product = Convert.ToUInt16(ids.Groups[2].Value, 16);
            }

            uint parent;
            if (CM_Get_Parent(out parent, node, 0) != 0) return;
            string parentId = DeviceId(parent);
            if (String.IsNullOrEmpty(parentId)) return;
            parentId = parentId.ToUpperInvariant();
            var usb = Regex.Match(parentId, @"^(USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4})(?:&(MI_[0-9A-F]{2}))?\\");
            if (!usb.Success)
            {
                // Group Bluetooth and ACPI collections only when they share a parent and differ solely by collection number.
                // 非 USB 集合只合并同一蓝牙或 ACPI 设备下、仅集合号不同的项。
                if (CollectionId.Length != 0 && Regex.IsMatch(parentId, @"^(BTHENUM|BTHLEDEVICE|ACPI)\\"))
                    GroupId = parentId + "\\" + model.Replace("&" + CollectionId, "");
                return;
            }

            // Follow the USB interface to its composite device. The full parent instance ID distinguishes identical models.
            // HID 集合 -> USB 接口 -> USB 复合设备。保留父节点完整实例以区分同型号设备。
            GroupId = parentId;
            if (!usb.Groups[2].Success) return;
            if (InterfaceId.Length == 0) InterfaceId = usb.Groups[2].Value;
            uint physical;
            if (CM_Get_Parent(out physical, parent, 0) != 0) return;
            string physicalId = DeviceId(physical);
            if (physicalId != null && physicalId.StartsWith(usb.Groups[1].Value + "\\", StringComparison.OrdinalIgnoreCase))
                GroupId = physicalId;
        }

        internal static List<HidTarget> Enumerate()
        {
            return FindTargets(null);
        }

        private static List<HidTarget> FindTargets(string instanceId)
        {
            var targets = new List<HidTarget>();
            Guid guid;
            HidD_GetHidGuid(out guid);
            // List only present interfaces using DIGCF_PRESENT | DIGCF_DEVICEINTERFACE.
            // 使用 DIGCF_PRESENT | DIGCF_DEVICEINTERFACE，仅列出当前存在的设备接口。
            IntPtr devices = SetupDiGetClassDevsW(ref guid, instanceId, IntPtr.Zero, 0x12);
            if (devices == new IntPtr(-1))
                throw Failure("Could not list HID devices",
                    "无法枚举 HID 设备", "無法列出 HID 裝置", Marshal.GetLastWin32Error());
            try
            {
                for (uint i = 0; ; ++i)
                {
                    var iface = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
                    if (!SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref guid, i, ref iface))
                    {
                        int error = Marshal.GetLastWin32Error();
                        // ERROR_NO_MORE_ITEMS marks the end of the list.
                        // ERROR_NO_MORE_ITEMS 表示已到达列表末尾。
                        if (error == 259)
                            break;
                        // Skip devices unplugged after enumeration and continue with the next index.
                        // 设备在取得列表后被拔出，继续检查其余索引。
                        if (error == 433 || error == 1167 || (uint)error == 0xe000020b || (uint)error == 0xe0000225)
                            continue;
                        throw Failure("Could not list HID interfaces",
                            "无法枚举 HID 接口", "無法列出 HID 介面", error);
                    }

                    // Isolate disconnects, permission errors and descriptor failures to the current collection.
                    // 拔插、权限或描述符错误只影响当前集合。
                    var target = new HidTarget { GroupId = "unidentified-" + i };
                    targets.Add(target);
                    try
                    {
                        var info = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)) };
                        int size;
                        SetupDiGetDeviceInterfaceDetailW(devices, ref iface, IntPtr.Zero, 0, out size, ref info);
                        int status = Marshal.GetLastWin32Error();
                        // The size query should report ERROR_INSUFFICIENT_BUFFER.
                        // 查询所需缓冲区大小时，应返回 ERROR_INSUFFICIENT_BUFFER。
                        if (status != 122 || size < 6)
                            throw Failure("Could not get HID interface details. Refresh the list",
                                "无法获取 HID 接口信息，请刷新", "無法取得 HID 介面資訊，請重新整理", status);
                        target.Identify(info.Node);
                        IntPtr detail = Marshal.AllocHGlobal(size);
                        try
                        {
                            // The Unicode structure's cbSize varies by platform. Its path always follows the DWORD.
                            // Unicode 结构的 cbSize 随平台变化，路径从 DWORD 后开始。
                            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                            int needed;
                            if (!SetupDiGetDeviceInterfaceDetailW(devices, ref iface, detail, size, out needed, ref info))
                                throw Failure("Could not get the HID interface path. Refresh the list",
                                    "无法取得 HID 接口路径，请刷新", "無法取得 HID 介面路徑，請重新整理", Marshal.GetLastWin32Error());
                            target.Path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        }
                        finally { Marshal.FreeHGlobal(detail); }

                        using (var metadata = target.Open(false))
                            target.Describe(metadata, instanceId == null);
                    }
                    catch (IOException ex)
                    {
                        target.ProblemText = ErrorText(ex);
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(devices); }
            return targets;
        }

        private static IOException Failure(string en, string zh, string tw, int code)
        {
            return new LocalizedIOException(Pair(
                en + " (Windows error " + code + ").",
                zh + "（Windows 错误 " + code + "）。",
                tw + "（Windows 錯誤 " + code + "）。"));
        }

        private SafeFileHandle Open(bool reading)
        {
            if (String.IsNullOrEmpty(Path) || (reading && !CanRead))
                throw new LocalizedIOException(Pair(
                    "Could not verify that the HID interface is readable.", "未确认可读取的 HID 接口。", "無法確認此 HID 介面是否可讀取。"));

            // Query metadata without data access. Listen using GENERIC_READ and overlapped I/O, sharing reads and writes.
            // 查询属性不请求数据访问权。监听只申请 GENERIC_READ 和重叠 I/O，允许其他程序共享读写。
            var file = CreateFileW(Path, reading ? 0x80000000u : 0u, 3, IntPtr.Zero, 3,
                reading ? 0x40000000u : 0u, IntPtr.Zero);
            if (!file.IsInvalid)
                return file;

            int error = Marshal.GetLastWin32Error();
            file.Dispose();
            if (error == 5 || error == 32)
                throw Failure("Access denied or interface busy. Close other apps using the device and retry",
                    "接口拒绝访问或被占用，请关闭占用程序后重试", "介面拒絕存取或使用中，請關閉使用此介面的程式後再試一次", error);
            throw Failure("Could not open the HID interface. Check the connection",
                "无法打开 HID 接口，请检查连接", "無法開啟 HID 介面，請檢查連線", error);
        }

        private static string DeviceString(SafeFileHandle file, Func<SafeFileHandle, StringBuilder, int, bool> read)
        {
            var value = new StringBuilder(256);
            return read(file, value, value.Capacity * 2)
                ? Regex.Replace(value.ToString(), @"[\p{Cc}\p{Cf}]", " ").Trim() : "";
        }

        private void Describe(SafeFileHandle file, bool includeName)
        {
            var attributes = new Attributes { Size = Marshal.SizeOf(typeof(Attributes)) };
            if (!HidD_GetAttributes(file, ref attributes))
                throw Failure("Could not read the HID device attributes",
                    "无法获取 HID 设备属性", "無法取得 HID 裝置屬性", Marshal.GetLastWin32Error());
            Vendor = attributes.Vendor;
            Product = attributes.Product;
            Version = attributes.Version;
            if (includeName)
            {
                ProductName = DeviceString(file, HidD_GetProductString);
                Manufacturer = DeviceString(file, HidD_GetManufacturerString);
                SerialNumber = DeviceString(file, HidD_GetSerialNumberString);
            }

            IntPtr data;
            if (!HidD_GetPreparsedData(file, out data))
                throw Failure("Could not read the HID interface descriptor",
                    "无法获取接口描述", "無法取得介面描述元", Marshal.GetLastWin32Error());
            Caps caps;
            try
            {
                // HidP_GetCaps returns HIDP_STATUS_SUCCESS on success.
                // HidP_GetCaps 成功时返回 HIDP_STATUS_SUCCESS。
                if (HidP_GetCaps(data, out caps) != 0x00110000)
                    throw new LocalizedIOException(Pair(
                        "Could not determine HID interface capabilities.", "无法解析 HID 接口能力。", "無法解析 HID 介面功能。"));
            }
            finally { HidD_FreePreparsedData(data); }

            Page = caps.Page;
            Usage = caps.Usage;
            InputSize = caps.Input;
            OutputSize = caps.Output;
            FeatureSize = caps.Feature;
            ProblemText = InputProblem();
        }

        private void Verify(HidTarget current)
        {
            if (!current.CanRead || current.Vendor != Vendor || current.Product != Product
                || current.Version != Version || current.Page != Page || current.Usage != Usage
                || current.InputSize != InputSize || current.OutputSize != OutputSize || current.FeatureSize != FeatureSize)
                throw new LocalizedIOException(current.ProblemText ?? Pair(
                    "The device or its capabilities changed. Refresh the list and try again.",
                    "设备或接口能力已变化，请刷新后重新检测。", "裝置或介面功能已變更，請重新整理後再檢測一次。"));
        }

        internal void Read(WaitHandle stop, Action ready, Action<byte[]> report)
        {
            if (stop.WaitOne(0))
                return;
            if (!CanRead)
                throw new LocalizedIOException(ProblemText ?? Pair(
                    "Select a readable HID interface other than a keyboard or mouse.",
                    "请选择可读取的非键鼠 HID 接口。", "請選擇鍵盤及滑鼠以外的可讀取 HID 介面。"));

            // Recheck only the selected instance to avoid querying every device in each reader thread.
            // 仅复查所选实例，避免在每个读取线程重新访问所有设备。
            HidTarget current = FindTargets(InstanceId).Find(t =>
                String.Equals(t.InstanceId, InstanceId, StringComparison.OrdinalIgnoreCase)
                && String.Equals(t.Path, Path, StringComparison.OrdinalIgnoreCase)
                && String.Equals(t.GroupId, GroupId, StringComparison.OrdinalIgnoreCase));
            if (current == null)
                throw new LocalizedIOException(Pair(
                    "The selected HID interface was disconnected or replaced. Refresh the list.",
                    "所选 HID 接口已断开或已更换，请刷新。", "所選的 HID 介面已中斷連線或已更換，請重新整理。"));
            Verify(current);
            if (stop.WaitOne(0)) return;
            using (var file = current.Open(true))
            {
                current.Describe(file, false);
                Verify(current);
                ReadReports(file, stop, ready, report);
            }
        }

        private void ReadReports(SafeFileHandle file, WaitHandle stop, Action ready, Action<byte[]> report)
        {
            using (var done = new ManualResetEvent(false))
            {
                var wait = new WaitHandle[] { stop, done };
                var request = new Request { Event = done.SafeWaitHandle.DangerousGetHandle() };
                int header = Marshal.SizeOf(typeof(Request));
                // Keep the OVERLAPPED structure, byte count and buffer at fixed addresses until the read or cancellation completes.
                // OVERLAPPED、字节数、输入缓冲区须保持稳定，直到本次读取或取消真正完成。
                IntPtr block = Marshal.AllocHGlobal(header + 4 + InputSize);
                try
                {
                    IntPtr countPtr = IntPtr.Add(block, header);
                    IntPtr buffer = IntPtr.Add(countPtr, 4);
                    bool started = false;
                    while (!stop.WaitOne(0))
                    {
                        done.Reset();
                        Marshal.StructureToPtr(request, block, false);
                        bool complete = ReadFile(file, buffer, InputSize, countPtr, block);
                        if (!complete)
                        {
                            int error = Marshal.GetLastWin32Error();
                            // ERROR_IO_PENDING means the asynchronous read is still in progress.
                            // ERROR_IO_PENDING 表示异步读取仍在进行。
                            if (error != 997)
                                throw Failure("Could not read the HID interface. Check the device",
                                    "无法读取 HID 接口，请检查设备", "無法讀取 HID 介面，請檢查裝置", error);
                        }

                        int count, readError = 0;
                        bool cancelled;
                        try
                        {
                            if (!started)
                            {
                                started = true;
                                ready();
                            }
                            if (!complete)
                                complete = WaitHandle.WaitAny(wait) == 1;
                        }
                        finally
                        {
                            cancelled = !complete && CancelIoEx(file, block);
                            if (!GetOverlappedResult(file, block, out count, true))
                                readError = Marshal.GetLastWin32Error();
                        }
                        // Stop and disconnect can race. Ignore only our own ERROR_OPERATION_ABORTED.
                        // 停止和断线可能同时发生，仅忽略主动取消产生的 ERROR_OPERATION_ABORTED。
                        if (readError != 0 && !(cancelled && readError == 995))
                            throw Failure("HID read interrupted. Check the device connection",
                                "HID 读取中断，请检查设备连接", "HID 讀取中斷，請檢查裝置連線", readError);
                        if (!complete || stop.WaitOne(0))
                            return;
                        if (count <= 0 || count > InputSize)
                            throw new LocalizedIOException(Pair(
                                "Invalid input report length. Check the device connection.",
                                "输入报告长度异常，请检查设备连接。", "輸入報告長度異常，請檢查裝置連線。"));

                        var bytes = new byte[count];
                        // Keep the leading report ID and all padding bytes.
                        // 包含首字节报告 ID，保留所有填充字节。
                        Marshal.Copy(buffer, bytes, 0, count);
                        report(bytes);
                    }
                }
                finally { Marshal.FreeHGlobal(block); }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InterfaceData { public int Size; public Guid Guid; public uint Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInfo { public int Size; public Guid Guid; public uint Node; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Attributes { public int Size; public ushort Vendor, Product, Version; }
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct Caps { public ushort Usage, Page, Input, Output, Feature; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Request { public IntPtr Internal, InternalHigh; public uint Offset, OffsetHigh; public IntPtr Event; }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetAttributes(SafeFileHandle file, ref Attributes attributes);
        [DllImport("hid.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetProductString(SafeFileHandle file, [Out] StringBuilder name, int bytes);
        [DllImport("hid.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetManufacturerString(SafeFileHandle file, [Out] StringBuilder name, int bytes);
        [DllImport("hid.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetSerialNumberString(SafeFileHandle file, [Out] StringBuilder serial, int bytes);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle file, out IntPtr data);
        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr data, out Caps caps);

        [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid, string enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, uint index, ref InterfaceData iface);
        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData iface, IntPtr detail,
            int size, out int needed, ref DeviceInfo info);
        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, int size, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, int size, IntPtr bytesRead, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out int bytesRead, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
    }
}
