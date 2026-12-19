using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace HidProbe
{
    internal sealed class HidTarget
    {
        internal string Path, InstanceId, GroupId, Problem;
        internal string InterfaceId = "", CollectionId = "", ProductName = "";
        internal ushort Vendor, Product, Page, Usage, InputSize, OutputSize, FeatureSize, Version;

        internal bool CanRead
        {
            get
            {
                return String.IsNullOrEmpty(Problem) && !String.IsNullOrEmpty(Path)
                    && !String.IsNullOrEmpty(InstanceId) && !String.IsNullOrEmpty(GroupId)
                    && InputProblem() == null;
            }
        }

        // USB HID POS，条码扫描器应用集合。用途声明与实际收到的扫码数据分开判读。
        internal bool IsScanner { get { return Page == 0x8C && Usage == 0x02; } }

        internal string UsageName
        {
            get
            {
                if (Page == 0 || Usage == 0) return "用途未知";
                if (IsScanner) return "条码扫描器";
                if (Page == 0x8C) return "条码设备";
                if (Page >= 0xFF00) return "厂商自定义";
                if (Page == 1 && Usage == 6) return "键盘";
                if (Page == 1 && Usage == 2) return "鼠标";
                if (IsKeyboardOrMouse(Page, Usage)) return "按键或系统控制";
                return "其他 HID 集合";
            }
        }

        private string InputProblem()
        {
            if (Page == 0 || Usage == 0)
                return "无法确认集合用途，已排除。";
            if (IsKeyboardOrMouse(Page, Usage))
                return "键鼠或按键集合，已排除。";
            return InputSize == 0 ? "此集合没有输入报告。" : null;
        }

        internal static bool IsKeyboardOrMouse(ushort page, ushort usage)
        {
            // 键盘、按键、消费控制、指针、鼠标、数字键盘和系统控制集合。
            return page == 0x07 || page == 0x09 || page == 0x0c
                || (page == 0x01 && (usage == 1 || usage == 2 || usage == 6 || usage == 7 || usage >= 0x80));
        }

        private static string DeviceId(uint node)
        {
            var id = new StringBuilder(200); // MAX_DEVICE_ID_LEN
            return CM_Get_Device_IDW(node, id, id.Capacity, 0) == 0 ? id.ToString() : null;
        }

        private void Identify(uint node)
        {
            InstanceId = DeviceId(node);
            if (String.IsNullOrEmpty(InstanceId))
                throw new IOException("无法获取 HID 设备实例，请刷新。");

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
                // 非 USB 集合只合并同一蓝牙或 ACPI 设备下、仅集合号不同的项。
                if (CollectionId.Length != 0 && Regex.IsMatch(parentId, @"^(BTHENUM|BTHLEDEVICE|ACPI)\\"))
                    GroupId = parentId + "\\" + model.Replace("&" + CollectionId, "");
                return;
            }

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
            IntPtr devices = SetupDiGetClassDevsW(ref guid, instanceId, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
            if (devices == new IntPtr(-1))
                throw Failure("无法枚举 HID 设备", Marshal.GetLastWin32Error());
            try
            {
                for (uint i = 0; ; ++i)
                {
                    var iface = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
                    if (!SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref guid, i, ref iface))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 259) // ERROR_NO_MORE_ITEMS
                            break;
                        // 设备在取得列表后被拔出，继续检查其余索引。
                        if (error == 433 || error == 1167 || (uint)error == 0xe000020b || (uint)error == 0xe0000225)
                            continue;
                        throw Failure("无法枚举 HID 接口", error);
                    }

                    // 拔插、权限或描述符错误只影响当前集合。
                    var target = new HidTarget { GroupId = "unidentified-" + i };
                    targets.Add(target);
                    try
                    {
                        var info = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)) };
                        int size;
                        SetupDiGetDeviceInterfaceDetailW(devices, ref iface, IntPtr.Zero, 0, out size, ref info);
                        int status = Marshal.GetLastWin32Error();
                        if (status != 122 || size < 6) // ERROR_INSUFFICIENT_BUFFER
                            throw Failure("无法获取 HID 接口信息，请刷新", status);
                        target.Identify(info.Node);
                        IntPtr detail = Marshal.AllocHGlobal(size);
                        try
                        {
                            // Unicode 结构的 cbSize 随平台变化，路径从 DWORD 后开始。
                            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                            int needed;
                            if (!SetupDiGetDeviceInterfaceDetailW(devices, ref iface, detail, size, out needed, ref info))
                                throw Failure("无法取得 HID 接口路径，请刷新", Marshal.GetLastWin32Error());
                            target.Path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        }
                        finally { Marshal.FreeHGlobal(detail); }

                        using (var metadata = target.Open(false))
                            target.Describe(metadata, instanceId == null);
                    }
                    catch (IOException ex)
                    {
                        target.Problem = ex.Message;
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(devices); }
            return targets;
        }

        private static IOException Failure(string message, int code)
        {
            return new IOException(message + "（Windows 错误 " + code + "）。");
        }

        private SafeFileHandle Open(bool reading)
        {
            if (String.IsNullOrEmpty(Path) || (reading && !CanRead))
                throw new IOException("未确认可读取的 HID 接口。");

            // 查询属性不请求数据访问权。监听只申请 GENERIC_READ 和重叠 I/O，允许其他程序共享读写。
            var file = CreateFileW(Path, reading ? 0x80000000u : 0u, 3, IntPtr.Zero, 3,
                reading ? 0x40000000u : 0u, IntPtr.Zero);
            if (!file.IsInvalid)
                return file;

            int error = Marshal.GetLastWin32Error();
            file.Dispose();
            if (error == 5 || error == 32)
                throw Failure("接口拒绝访问或被占用，请关闭占用程序后重试", error);
            throw Failure("无法打开 HID 接口，请检查连接", error);
        }

        private void Describe(SafeFileHandle file, bool includeName)
        {
            var attributes = new Attributes { Size = Marshal.SizeOf(typeof(Attributes)) };
            if (!HidD_GetAttributes(file, ref attributes))
                throw Failure("无法获取 HID 设备属性", Marshal.GetLastWin32Error());
            Vendor = attributes.Vendor;
            Product = attributes.Product;
            Version = attributes.Version;
            if (includeName)
            {
                var name = new StringBuilder(256);
                if (HidD_GetProductString(file, name, name.Capacity * 2))
                    ProductName = Regex.Replace(name.ToString(), @"[\p{Cc}\p{Cf}]", " ").Trim();
            }

            IntPtr data;
            if (!HidD_GetPreparsedData(file, out data))
                throw Failure("无法获取接口描述", Marshal.GetLastWin32Error());
            Caps caps;
            try
            {
                if (HidP_GetCaps(data, out caps) != 0x00110000) // HIDP_STATUS_SUCCESS
                    throw new IOException("无法解析 HID 接口能力。");
            }
            finally { HidD_FreePreparsedData(data); }

            Page = caps.Page;
            Usage = caps.Usage;
            InputSize = caps.Input;
            OutputSize = caps.Output;
            FeatureSize = caps.Feature;
            Problem = InputProblem();
        }

        private void Verify(HidTarget current)
        {
            if (!current.CanRead || current.Vendor != Vendor || current.Product != Product
                || current.Version != Version || current.Page != Page || current.Usage != Usage
                || current.InputSize != InputSize || current.OutputSize != OutputSize || current.FeatureSize != FeatureSize)
                throw new IOException(current.Problem ?? "设备或接口能力已变化，请刷新后重新检测。");
        }

        internal void Read(WaitHandle stop, Action ready, Action<byte[]> report)
        {
            if (stop.WaitOne(0))
                return;
            if (!CanRead)
                throw new IOException(Problem ?? "请选择可读取的非键鼠 HID 接口。");

            // 仅复查所选实例，避免在每个读取线程重新访问所有设备。
            HidTarget current = FindTargets(InstanceId).Find(t =>
                String.Equals(t.InstanceId, InstanceId, StringComparison.OrdinalIgnoreCase)
                && String.Equals(t.Path, Path, StringComparison.OrdinalIgnoreCase)
                && String.Equals(t.GroupId, GroupId, StringComparison.OrdinalIgnoreCase));
            if (current == null)
                throw new IOException("所选 HID 接口已断开或已更换，请刷新。");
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
                            if (error != 997) // ERROR_IO_PENDING
                                throw Failure("无法读取 HID 接口，请检查设备", error);
                        }

                        int count;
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
                            if (!complete)
                                CancelIoEx(file, block);
                            if (!GetOverlappedResult(file, block, out count, true) && complete)
                                throw Failure("HID 读取中断，请检查设备连接", Marshal.GetLastWin32Error());
                        }
                        if (!complete || stop.WaitOne(0))
                            return;
                        if (count <= 0 || count > InputSize)
                            throw new IOException("输入报告长度异常，请检查设备连接。");

                        var bytes = new byte[count];
                        Marshal.Copy(buffer, bytes, 0, count); // 包含首字节报告 ID，保留所有填充字节。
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
