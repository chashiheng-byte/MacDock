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

        static string Unescape(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('\\') < 0) return value;
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\' && i + 1 < value.Length)
                {
                    char next = value[i + 1];
                    switch (next)
                    {
                        case '\\': sb.Append('\\'); i++; continue;
                        case 'n': sb.Append('\n'); i++; continue;
                        case 'r': sb.Append('\r'); i++; continue;
                        case 't': sb.Append('\t'); i++; continue;
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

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

        public static bool Use24Hour
        {
            get
            {
                string v = SetCfg.Get("weather-clock");
                if (v == "24") return true;
                if (v == "12") return false;
                return CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H");
            }
        }

        public static DayOfWeek FirstDayOfWeek
        {
            get { return IsChinese ? DayOfWeek.Monday : CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek; }
        }

        static readonly string[] ZhWeekInitial = { "日", "一", "二", "三", "四", "五", "六" };
        static readonly string[] ZhWeekShort = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
        static readonly string[] ZhWeekFull = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };

        public static string WeekdayInitial(DayOfWeek d)
        {
            if (IsChinese) return ZhWeekInitial[(int)d];
            string s = CultureInfo.CurrentCulture.DateTimeFormat.ShortestDayNames[(int)d];
            return string.IsNullOrEmpty(s) ? d.ToString().Substring(0, 1) : s.Substring(0, 1);
        }

        public static string WeekdayShort(DayOfWeek d)
        {
            return IsChinese ? ZhWeekShort[(int)d] : CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[(int)d];
        }

        public static string WeekdayFull(DayOfWeek d)
        {
            return IsChinese ? ZhWeekFull[(int)d] : CultureInfo.CurrentCulture.DateTimeFormat.DayNames[(int)d];
        }

        public static string MonthFull(DateTime d)
        {
            return IsChinese ? d.Month + "月" : d.ToString("MMMM", CultureInfo.CurrentCulture);
        }

        public static string MonthShort(DateTime d)
        {
            return IsChinese ? d.Month + "月" : d.ToString("MMM", CultureInfo.CurrentCulture);
        }

        public static string FormatDateYmd(DateTime d)
        {
            return IsChinese ? d.ToString("yyyy年M月d日", DisplayCulture) : d.ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string FormatDateYmdShort(DateTime d)
        {
            return IsChinese ? d.ToString("yyyy年M月d日", DisplayCulture) : d.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string FormatDateYm(DateTime d)
        {
            return IsChinese ? d.ToString("yyyy年M月", DisplayCulture) : d.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string FormatDateMd(DateTime d)
        {
            return IsChinese ? d.ToString("M月d日", DisplayCulture) : d.ToString("d MMMM", CultureInfo.CurrentCulture);
        }

        public static string FormatDateMdShort(DateTime d)
        {
            return IsChinese ? d.ToString("M月d日", DisplayCulture) : d.ToString("d MMM", CultureInfo.CurrentCulture);
        }

        public static string FormatDateWdMd(DateTime d)
        {
            return IsChinese ? d.ToString("M月d日", DisplayCulture) + " " + WeekdayFull(d.DayOfWeek) : d.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);
        }

        public static string FormatDateWdMdY(DateTime d)
        {
            return IsChinese ? d.ToString("yyyy年M月d日", DisplayCulture) + " " + WeekdayFull(d.DayOfWeek) : d.ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string FormatDateShortWdMd(DateTime d)
        {
            return IsChinese ? d.ToString("M月d日", DisplayCulture) + " " + WeekdayShort(d.DayOfWeek) : d.ToString("ddd, d MMM", CultureInfo.CurrentCulture);
        }

        public static string FormatDateShortWdMdY(DateTime d)
        {
            return IsChinese ? d.ToString("yyyy年M月d日", DisplayCulture) + " " + WeekdayShort(d.DayOfWeek) : d.ToString("ddd, d MMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string FormatTime(DateTime t, bool? force24 = null)
        {
            bool h24 = force24 ?? Use24Hour;
            if (h24) return t.ToString("HH:mm", CultureInfo.InvariantCulture);
            return IsChinese ? t.ToString("tth:mm", DisplayCulture) : t.ToString("h:mm tt", CultureInfo.CurrentCulture);
        }

        public static string FormatTimeSeconds(DateTime t, bool? force24 = null)
        {
            bool h24 = force24 ?? Use24Hour;
            if (h24) return t.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            return IsChinese ? t.ToString("tth:mm:ss", DisplayCulture) : t.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
        }

        public static string FormatHour(DateTime t, bool? force24 = null)
        {
            bool h24 = force24 ?? Use24Hour;
            if (h24) return IsChinese ? t.ToString("H时", DisplayCulture) : t.ToString("HH", CultureInfo.InvariantCulture);
            return IsChinese ? t.ToString("tth时", DisplayCulture) : t.ToString("h tt", CultureInfo.CurrentCulture);
        }

        public static string TopBarDate(DateTime t)
        {
            return IsChinese ? t.ToString("M月d日 ", DisplayCulture) + WeekdayShort(t.DayOfWeek) + "  " : t.ToString("ddd d MMM  ", CultureInfo.CurrentCulture);
        }

        public static string TopBarClock(DateTime t)
        {
            return TopBarDate(t) + FormatTime(t);
        }

        public static string FormatFileDate(DateTime t)
        {
            return IsChinese ? t.ToString("yyyy/M/d HH:mm", DisplayCulture) : t.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
        }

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
