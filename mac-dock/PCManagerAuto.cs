// Auto Boost: the same two steps as Boost (temporary files older than a day, idle memory), run on a timer. Off until
// chosen, and choosing it asks first, since later runs don't.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class PcAuto
    {
        public static readonly int[] Choices = { 0, 30, 60, 180, 360, 1440 };
        public static string Label(int m) { return m == 0 ? AppLanguage.Text("Off") : m < 60 ? AppLanguage.Format("Every {0} minutes", m) : m == 60 ? AppLanguage.Text("Every hour") : m == 1440 ? AppLanguage.Text("Every day") : AppLanguage.Format("Every {0} hours", m / 60); }

        public static int Minutes
        {
            get { int m; return int.TryParse(SetCfg.Get("pcmanager-auto"), out m) && Choices.Contains(m) ? m : 0; }
        }

        static System.Windows.Forms.Timer timer;
        static int busy;
        static string StateFile { get { return Path.Combine(AppPaths.DataDir, "pcmanager-auto.txt"); } }

        // "ticks|bytes freed" of the last run (or of switching it on)
        static void Read(out DateTime last, out long freed)
        {
            last = DateTime.MinValue; freed = -1;
            try
            {
                if (!File.Exists(StateFile)) return;
                string[] p = File.ReadAllText(StateFile).Split('|');
                last = new DateTime(long.Parse(p[0], CultureInfo.InvariantCulture), DateTimeKind.Utc);
                freed = long.Parse(p[1], CultureInfo.InvariantCulture);
            }
            catch (Exception ex) { Program.Log("PC Manager auto boost: " + ex.Message); }
        }

        static void Write(long freed)
        {
            try { Directory.CreateDirectory(AppPaths.DataDir); File.WriteAllText(StateFile, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + freed.ToString(CultureInfo.InvariantCulture)); }
            catch (Exception ex) { Program.Log("PC Manager auto boost: " + ex.Message); }
        }

        public static string Status
        {
            get
            {
                int m = Minutes;
                if (m == 0) return "Cleans old temporary files and frees memory by itself";
                DateTime last; long freed;
                Read(out last, out freed);
                if (last == DateTime.MinValue) return "Starts shortly";
                string next = "Next about " + last.AddMinutes(m).ToLocalTime().ToString("HH:mm");
                return freed < 0 ? next : "Last freed " + StorageInfo.Size(freed) + " at " + last.ToLocalTime().ToString("HH:mm") + "  ·  " + next;
            }
        }

        public static void Choose(int minutes)
        {
            SetCfg.Set("pcmanager-auto", minutes == 0 ? null : minutes.ToString(CultureInfo.InvariantCulture), false);
            if (minutes > 0) Write(-1); // the first run is one interval from now
        }

        // Call on the UI thread, once.
        public static void Start()
        {
            if (timer != null) return;
            timer = new System.Windows.Forms.Timer { Interval = 60000 };
            timer.Tick += (s, e) => Tick();
            timer.Start();
            PcGame.Watch();
        }

        static void Tick()
        {
            try
            {
                int m = Minutes;
                if (m == 0 || !PCManagerApp.Enabled || PcGame.Playing != null) return; // never mid-game
                DateTime last; long freed;
                Read(out last, out freed);
                if (DateTime.UtcNow - last < TimeSpan.FromMinutes(m)) return;
                if (Interlocked.Exchange(ref busy, 1) == 1) return;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        long total = 0;
                        foreach (PcJunk j in PcData.JunkKinds().Take(2)) { PcData.Measure(j); total += PcData.Clean(j); }
                        total += PcData.FreeMemory();
                        Write(total);
                        Program.Log("PC Manager auto boost freed " + StorageInfo.Size(total));
                    }
                    catch (Exception ex) { Program.Log(ex); }
                    finally { busy = 0; }
                });
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    sealed partial class PCManagerApp
    {
        void AutoMenu()
        {
            ShowMenu(PcAuto.Choices.Select(each =>
            {
                int m = each;
                return new MenuEntry { Text = PcAuto.Label(m), Checked = PcAuto.Minutes == m, Action = () => { if (!IsDisposed) BeginInvoke((Action)(() => SetAuto(m))); } };
            }).ToList(), Cursor.Position);
        }

        void SetAuto(int m)
        {
            if (m == PcAuto.Minutes) return;
            if (m > 0 && !Sure(AppLanguage.Format("Boost automatically {0}?", AppLanguage.Text(PcAuto.Label(m)).ToLowerInvariant()), "Each run permanently deletes temporary files older than a day and frees idle memory, without asking again. Personal files are kept.", "Turn On")) return;
            PcAuto.Choose(m);
            Invalidate();
        }
    }
}
