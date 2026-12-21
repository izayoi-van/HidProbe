using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace HidProbe
{
    internal sealed class RawPacket
    {
        private readonly byte[] data;
        internal readonly int Channel;
        internal readonly long Time;
        internal byte Id { get { return data.Length == 0 ? (byte)0 : data[0]; } }
        internal readonly int Length;

        internal RawPacket(int channel, long time, byte[] data)
        {
            Channel = channel;
            Time = time;
            Length = data.Length;
            // Each completed read owns a new array. Retain only the displayed part of long reports.
            // 每次读取都有独立的数组，长报告只保留可显示的部分。
            if (Length > 512) Array.Resize(ref data, 512);
            this.data = data;
        }

        public override string ToString()
        {
            var line = new StringBuilder();
            line.AppendFormat("+{0,6} ms  HID-{1}  len={2}  ID={3}  HEX={4}", Time,
                Channel, Length, Length == 0 ? "--" : Id.ToString("X2"), BitConverter.ToString(data).Replace('-', ' '));
            if (data.Length < Length) line.Append(" ...");
            line.Append("  ASCII=");
            for (int i = 1; i < data.Length; i++) line.Append(data[i] >= 32 && data[i] < 127 ? (char)data[i] : '.');
            return line.ToString();
        }

        internal static bool TryFilter(string text, bool hex, out byte[] pattern)
        {
            if (!hex) {
                pattern = Encoding.UTF8.GetBytes(text ?? "");
                return true;
            }
            text = (text ?? "").Trim();
            var bytes = new List<byte>();
            int consumed = 0;
            // Start each byte where the last one ended. A comma or dash cannot end the filter.
            // 每个字节必须紧接上一次匹配的位置，逗号或短横线不能作为结尾。
            foreach (Match m in Regex.Matches(text, @"\G(?:0[xX])?([0-9a-fA-F]{2})\s*(?:[,-](?!\z)\s*)?")) {
                bytes.Add(Convert.ToByte(m.Groups[1].Value, 16));
                consumed += m.Length;
            }
            pattern = consumed == text.Length ? bytes.ToArray() : null;
            return pattern != null;
        }

        internal bool Matches(int id, byte[] pattern, bool hex)
        {
            if (id != -1 && (Length == 0 || id != Id)) return false;
            if (pattern == null || pattern.Length == 0) return true;
            int last = data.Length - pattern.Length;
            for (int i = hex ? 0 : 1; i <= last; i++) {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return true;
            }
            return false;
        }
    }
}
