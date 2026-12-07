// Continued conversations: the last few turns, kept in memory only (never written to disk), forgotten after an idle
// spell or on "New conversation". They give the on-device model its context and let short follow-ups ("what about
// tomorrow?", "a bit more") mean something. Settings (dock.txt): siri-continue, siri-idle-min.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MacDock
{
    sealed class SiriTurn { public string Q, A; }

    static class SiriTalk
    {
        const int Keep = 6;
        static readonly List<SiriTurn> turns = new List<SiriTurn>();
        static DateTime last;
        static string topic; // what the last command was about

        public static bool On { get { return SetCfg.GetBool("siri-continue", true); } }
        public static readonly int[] IdleChoices = { 1, 2, 5, 10 };
        public static int IdleMinutes
        {
            get { int n; return int.TryParse(SetCfg.Get("siri-idle-min"), out n) && n >= 1 && n <= 60 ? n : 2; }
        }

        public static List<SiriTurn> Turns { get { Expire(); return turns.ToList(); } }

        static void Expire() { if (!On || (turns.Count > 0 || topic != null) && (DateTime.UtcNow - last).TotalMinutes >= IdleMinutes) Clear(); }

        public static void Add(string q, string a)
        {
            if (!On || string.IsNullOrEmpty(q) || string.IsNullOrEmpty(a)) return;
            turns.Add(new SiriTurn { Q = q, A = a });
            if (turns.Count > Keep) turns.RemoveAt(0);
            last = DateTime.UtcNow;
        }

        public static void Clear() { turns.Clear(); topic = null; }
        public static string Topic { get { Expire(); return topic; } }

        // Turns a follow-up into the full command it stands for, and notes what each command is about. "day" is how many
        // days ahead a weather follow-up asks about, else -1.
        public static string Resolve(string s, out int day)
        {
            Expire();
            day = -1;
            string was = On ? topic : null, bare = Regex.Replace(s, @"^(and|also|then|ok|okay)\s+|^(what|how) about\s+", "");
            if (was == "weather")
            {
                if (bare == "tomorrow") day = 1;
                else if (bare == "today") day = 0;
                else if (bare == "day after tomorrow" || bare == "the day after tomorrow") day = 2;
                else
                {
                    DayOfWeek d;
                    string name = Regex.Replace(bare, @"^on\s+", "");
                    if (name.Length > 0 && !char.IsDigit(name[0]) && Enum.TryParse(name, true, out d)) day = ((int)d - (int)DateTime.Today.DayOfWeek + 7) % 7;
                }
                if (day >= 0) { last = DateTime.UtcNow; return s; }
            }
            if (was == "volume" || was == "brightness")
            {
                Match n = Regex.Match(bare, @"^(?:(?:set|make|turn) it )?(?:to )?(\d{1,3})\s*(?:%|percent)?$");
                if (n.Success) s = "set " + was + " to " + n.Groups[1].Value;
                else if (Regex.IsMatch(bare, @"^(a (bit|little) )?(more|higher|louder|brighter|up)$|^(turn|make) it (up|louder|brighter)$")) s = was + " up";
                else if (Regex.IsMatch(bare, @"^(a (bit|little) )?(less|lower|quieter|softer|dimmer|down)$|^(turn|make) it (down|quieter|dimmer)$")) s = was + " down";
            }
            else if (was == "timer")
            {
                Match n = Regex.Match(bare, @"^(?:(?:make|change|set) it (?:to )?)?(\d+ (?:hours?|minutes?|mins?|seconds?|secs?))(?: instead)?$");
                if (n.Success) s = "set a timer for " + n.Groups[1].Value;
                else if (Regex.IsMatch(bare, @"^(cancel|stop) it$")) s = "cancel the timer";
            }
            else if (was == "dark mode" || was == "do not disturb")
            {
                Match n = Regex.Match(bare, @"^(?:turn |switch )?it (?:back )?(on|off)$|^(?:turn|switch) (on|off) again$");
                if (n.Success) s = was + " " + n.Groups[1].Value + n.Groups[2].Value;
            }
            else if (was == "open")
            {
                Match n = Regex.Match(s, @"^(?:and|also)\s+(.+?)(?: too| as well)?$");
                if (n.Success) s = "open " + n.Groups[1].Value;
            }
            topic = Regex.IsMatch(s, @"\b(weather|forecast|temperature)\b") ? "weather" : Regex.IsMatch(s, @"\b(volume|mute|louder|quieter)\b") ? "volume"
                : Regex.IsMatch(s, @"\b(brightness|brighter|dimmer)\b") ? "brightness" : s.Contains("timer") ? "timer" : Regex.IsMatch(s, @"\b(dark|light) mode\b") ? "dark mode"
                : Regex.IsMatch(s, @"\b(do not disturb|dnd|focus)\b") ? "do not disturb" : s.StartsWith("open ") ? "open" : null;
            last = DateTime.UtcNow;
            return s;
        }
    }

    sealed partial class IslandForm
    {
        // A later day from the saved forecast.
        static void SiriForecast(int day, Action<string> say)
        {
            WxData d = WeatherFeed.Data;
            if (d == null || d.DMax == null || d.DMin == null || d.DCode == null || day >= Math.Min(d.DMax.Length, Math.Min(d.DMin.Length, d.DCode.Length))) { say("The saved forecast doesn't reach that day."); return; }
            string when = day == 0 ? AppLanguage.Text("Today") : day == 1 ? AppLanguage.Text("Tomorrow") : AppLanguage.WeekdayFull(DateTime.Today.AddDays(day).DayOfWeek);
            say(AppLanguage.Format("{0}: {1}, high {2}°, low {3}°.", when, AppLanguage.Text(WidgetCondition(d.DCode[day])), WeatherFeed.Deg(d.DMax[day]), WeatherFeed.Deg(d.DMin[day])));
        }
    }
}
