using System;
using System.Collections.Generic;
using System.Linq;
using static HidProbe.Language;

namespace HidProbe
{
    // Group by device instance. Use VID/PID for the label and the initial recommendation.
    // 设备实例用于分组。VID/PID 只用于显示和确定首次打开时的推荐项。
    internal sealed class HidDevice
    {
        internal readonly List<HidTarget> Channels;
        internal readonly List<HidPort> Ports = new List<HidPort>();
        internal readonly HidPort DefaultPort;
        internal readonly string HardwareId;
        internal readonly bool IsOy26;
        private readonly string title;
        private int number;

        private HidDevice(IEnumerable<HidTarget> channels)
        {
            Channels = channels.OrderBy(c => c.InterfaceId).ThenBy(c => c.CollectionId)
                .ThenBy(c => c.InstanceId, StringComparer.OrdinalIgnoreCase).ToList();
            var first = Channels.FirstOrDefault(c => c.Vendor != 0 || c.Product != 0) ?? Channels[0];
            HardwareId = String.Format("VID_{0:X4}&PID_{1:X4}", first.Vendor, first.Product);
            IsOy26 = first.Vendor == 0x1eab && first.Product == 0x3303;
            title = Channels.Select(c => c.ProductName)
                .FirstOrDefault(n => !String.IsNullOrWhiteSpace(n)) ?? (IsOy26 ? "OY26-RF" : null);

            foreach (var group in Channels.GroupBy(c => c.InterfaceId, StringComparer.OrdinalIgnoreCase)) {
                // Let users read one HID collection or all readable collections on the same USB interface.
                // 同一 USB 接口可能公开多个 HID 集合。可按接口读取，也可只选一个集合。
                if (!String.IsNullOrEmpty(group.Key) && group.Count(c => c.CanRead) > 1)
                    Ports.Add(new HidPort(this, group.Where(c => c.CanRead).ToList()));
                foreach (var channel in group)
                    Ports.Add(new HidPort(this, new List<HidTarget> { channel }));
            }
            var preferred = Ports.Where(p => p.IsPreferred).ToList();
            DefaultPort = preferred.FirstOrDefault(p => p.Readable) ?? preferred.FirstOrDefault()
                ?? Ports.FirstOrDefault(p => p.Readable && p.IsScanner && p.Targets.Count == 1)
                ?? Ports.FirstOrDefault(p => p.Readable) ?? Ports[0];
        }

        internal static List<HidDevice> Group(List<HidTarget> targets)
        {
            var devices = targets.GroupBy(c => c.GroupId, StringComparer.OrdinalIgnoreCase)
                .Select(g => new HidDevice(g)).OrderByDescending(d => d.DefaultPort.IsPreferred)
                .ThenByDescending(d => d.IsOy26).ThenByDescending(d => d.DefaultPort.Readable)
                .ThenBy(d => d.HardwareId).ThenBy(d => d.Channels[0].GroupId, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var sameModel in devices.GroupBy(d => d.HardwareId).Where(g => g.Count() > 1)) {
                int i = 0;
                foreach (var device in sameModel) device.number = ++i;
            }
            return devices;
        }

        internal static HidPort Select(List<HidDevice> devices, HidPort previous)
        {
            // Restore the original device and collections on refresh. Never substitute another unit of the same model.
            // 刷新后仅恢复原设备和原集合。原目标已拔除时，不改选另一台同型号设备。
            if (previous != null)
                return devices.SelectMany(d => d.Ports).FirstOrDefault(p => p.SameAs(previous));
            return devices.Where(d => d.DefaultPort.IsPreferred).Select(d => d.DefaultPort)
                .OrderByDescending(p => p.Readable).FirstOrDefault();
        }

        public override string ToString()
        {
            return HardwareId + (number > 0 ? "  #" + number : "") + "    " + (title ?? T("HID device", "HID 设备", "HID 裝置"));
        }
    }

    internal sealed class HidPort
    {
        internal readonly HidDevice Device;
        internal readonly List<HidTarget> Targets;
        internal readonly LocalizedText NameText;
        internal bool Readable { get { return Targets.Any(t => t.CanRead); } }
        internal bool IsScanner { get { return Targets.Any(t => t.IsScanner); } }
        internal string UsageName
        {
            get { return Targets.Count > 1 ? T("Multiple collections", "多个可读集合", "多個可讀集合") : Targets[0].UsageName; }
        }
        internal bool IsPreferred { get { return Device.IsOy26 && Targets[0].InterfaceId == "MI_01"; } }
        internal string Name { get { return NameText.ToString(); } }

        internal HidPort(HidDevice device, List<HidTarget> targets)
        {
            Device = device;
            Targets = targets;
            NameText = String.IsNullOrEmpty(targets[0].InterfaceId)
                ? Pair("No MI number", "无 MI 编号", "無 MI 編號") : targets[0].InterfaceId;
        }

        internal bool SameAs(HidPort previous)
        {
            return Device.HardwareId == previous.Device.HardwareId && Targets.Count == previous.Targets.Count &&
                Targets.Zip(previous.Targets, (a, b) =>
                    String.Equals(a.GroupId, b.GroupId, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(a.InstanceId, b.InstanceId, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) &&
                    a.InterfaceId == b.InterfaceId && a.CollectionId == b.CollectionId &&
                    a.Page == b.Page && a.Usage == b.Usage).All(same => same);
        }

        public override string ToString()
        {
            if (Targets.Count > 1)
                return String.Format(T(
                    "{0}    All readable collections ({1})", "{0}    全部可读集合（{1} 个）", "{0}    全部可讀集合（{1} 個）"),
                    Name, Targets.Count);
            var t = Targets[0];
            string collection = !String.IsNullOrEmpty(t.CollectionId) ? t.CollectionId :
                "HID-" + (Device.Channels.IndexOf(t) + 1);
            string access = HidTarget.IsKeyboardOrMouse(t.Page, t.Usage) ? T("Protected", "键鼠保护", "鍵盤與滑鼠保護") :
                !t.CanRead ? T("Unreadable", "不可读", "無法讀取") : t.InputSize + " B";
            return String.Format("{0} {1}   {2:X4}/{3:X4}   {4}   {5}", Name, collection, t.Page, t.Usage, access, t.UsageName);
        }
    }
}
