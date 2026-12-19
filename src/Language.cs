using System;
using System.IO;
using System.Security;

namespace HidProbe
{
    internal enum LanguageMode { Simplified, Traditional, English }

    internal static class Language
    {
        internal static LanguageMode Mode { get; set; }
        internal static bool English { get { return Mode == LanguageMode.English; } }
        internal static bool Traditional { get { return Mode == LanguageMode.Traditional; } }

        internal static string T(string en, string zh, string tw)
        {
            return English ? en : Traditional ? tw : zh;
        }

        internal static LocalizedText Pair(string en, string zh, string tw)
        {
            return new LocalizedText(en, zh, tw);
        }

        internal static LocalizedText ErrorText(Exception error)
        {
            var localized = error as LocalizedIOException;
            return localized != null ? localized.Detail : error.Message;
        }

        internal static string PreferencePath
        {
            get {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return String.IsNullOrEmpty(root) ? null : Path.Combine(root, "HidProbe", "language.txt");
            }
        }

        // Use Simplified Chinese on first launch or when the preference is unreadable.
        // 首次启动或无法读取语言设置时，默认使用简体中文。
        internal static LanguageMode ReadPreference(string path)
        {
            if (String.IsNullOrEmpty(path)) return LanguageMode.Simplified;
            try {
                switch (File.ReadAllText(path).Trim()) {
                    case "en": return LanguageMode.English;
                    case "zh-Hant": return LanguageMode.Traditional;
                    default: return LanguageMode.Simplified;
                }
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException) {
                return LanguageMode.Simplified;
            }
        }

        internal static bool SavePreference(string path, LanguageMode mode)
        {
            if (String.IsNullOrEmpty(path)) return false;
            try {
                string folder = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.WriteAllText(path, mode == LanguageMode.Traditional ? "zh-Hant" : mode == LanguageMode.English ? "en" : "zh-Hans");
                return true;
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException) {
                return false;
            }
        }
    }

    // Keep all translations of stored messages so a language change can reuse the same capture.
    // 保留已记录消息的各语言译文，切换语言后可以继续使用同一次采集结果。
    internal sealed class LocalizedText
    {
        internal readonly string En, Zh, Tw;

        internal LocalizedText(string en, string zh, string tw)
        {
            En = en;
            Zh = zh;
            Tw = tw;
        }

        public override string ToString()
        {
            return Language.T(En, Zh, Tw);
        }

        // Device names and system messages are kept verbatim in every language.
        // 设备名称和系统消息在各语言下都保留原文。
        public static implicit operator LocalizedText(string text)
        {
            return text == null ? null : new LocalizedText(text, text, text);
        }
    }

    internal sealed class LocalizedIOException : IOException
    {
        internal readonly LocalizedText Detail;

        internal LocalizedIOException(LocalizedText message) : base(message.ToString())
        {
            Detail = message;
        }

        public override string Message { get { return Detail.ToString(); } }
    }
}
