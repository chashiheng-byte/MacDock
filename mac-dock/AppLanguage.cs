using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace MacDock
{
    // UI language is independent of Windows' display language. Keep translations in locales/*.tsv;
    // unknown text passes through unchanged so paths, app names, lyrics and user content stay intact.
    static class AppLanguage
    {
        const string ResourceName = "locales.zh-CN.tsv";
        static bool loaded, chinese;
        static readonly Dictionary<string, string> zh = new Dictionary<string, string>(StringComparer.Ordinal);
        static readonly List<KeyValuePair<string, string>> zhPrefixes = new List<KeyValuePair<string, string>>();

        static AppLanguage()
        {
            Load("zh-CN", zh, zhPrefixes);
            zhPrefixes.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
        }

        static void Load(string locale, Dictionary<string, string> result, List<KeyValuePair<string, string>> prefixes)
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
                {
                    if (stream == null) return;
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0 || line[0] == '#') continue;
                            int tab = line.IndexOf('\t');
                            if (tab <= 0 || tab == line.Length - 1) continue;
                            string key = Unescape(line.Substring(0, tab));
                            string value = Unescape(line.Substring(tab + 1));
                            if (key.StartsWith("@prefix:", StringComparison.Ordinal))
                            {
                                string prefix = key.Substring(8);
                                if (prefix.Length > 0) prefixes.Add(new KeyValuePair<string, string>(prefix, value));
                                continue;
                            }
                            if (key.Length > 0 && !result.ContainsKey(key)) result.Add(key, value);
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log("language resource " + locale + ": " + ex.Message); }
        }

        static string Unescape(string value) { return value.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\"); }

        public static bool IsChinese
        {
            get
            {
                if (loaded) return chinese;
                string setting = SetCfg.Get("language");
                // Simplified Chinese is the out-of-box language. Only an explicit English
                // choice switches the UI back, so a fresh install is Chinese on any Windows locale.
                chinese = !string.Equals(setting, "en", StringComparison.OrdinalIgnoreCase);
                loaded = true;
                return chinese;
            }
        }

        public static CultureInfo DisplayCulture
        {
            get { return IsChinese ? CultureInfo.GetCultureInfo("zh-CN") : CultureInfo.CurrentCulture; }
        }

        public static void Reload() { loaded = false; }

        public static string Text(string value)
        {
            if (!IsChinese || string.IsNullOrEmpty(value)) return value;
            string translated;
            if (zh.TryGetValue(value, out translated)) return translated;
            for (int i = 0; i < zhPrefixes.Count; i++)
            {
                KeyValuePair<string, string> p = zhPrefixes[i];
                if (value.StartsWith(p.Key, StringComparison.Ordinal)) return p.Value + value.Substring(p.Key.Length);
            }
            return value;
        }

        public static string Format(string template, params object[] args)
        {
            if (template == null) return null;
            string localized = Text(template);
            try { return string.Format(IsChinese ? CultureInfo.GetCultureInfo("zh-CN") : CultureInfo.CurrentCulture, localized, args ?? new object[0]); }
            catch (FormatException) { return localized; }
        }
    }
}
