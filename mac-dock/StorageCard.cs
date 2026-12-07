// The Storage card, styled like iOS "iPhone Storage": the stack card, the expanded view, the drive list and the
// optional category breakdown of the system drive. Setting: island-storage-categories.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacDock
{
    sealed class VolumeRow
    {
        public string Root, Label;
        public DriveType Kind;
        public bool Usb, System;
        public long Free, Total;
        public long Used { get { return Math.Max(0, Total - Free); } }
        public double Fraction { get { return Total <= 0 ? 0 : (double)Used / Total; } }
        public string Letter { get { return Root.TrimEnd('\\'); } }
        public string Title
        {
            get
            {
                string name = !string.IsNullOrEmpty(Label) ? Label : Kind == DriveType.Network ? "Network Drive" : Usb ? "USB Drive" : "Local Disk";
                return name + " (" + Letter + ")";
            }
        }
    }

    // Every ready drive, system drive first; read on a worker at most every 30 s.
    static class Volumes
    {
        public static volatile VolumeRow[] Rows = new VolumeRow[0];
        static long next;
        static int busy;

        public static void Want()
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref next) || Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string system = Path.GetPathRoot(Environment.SystemDirectory);
                    var rows = new List<VolumeRow>();
                    var slow = new List<DriveInfo>(); // network shares can take seconds: local drives show first
                    foreach (DriveInfo d in DriveInfo.GetDrives())
                        if (d.DriveType == DriveType.Network) slow.Add(d);
                        else if (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable) Add(rows, d, system);
                    if (Rows.Length == 0 && rows.Count > 0) Rows = rows.ToArray();
                    foreach (DriveInfo d in slow) Add(rows, d, system);
                    Rows = rows.ToArray();
                }
                catch (Exception ex) { Program.Log("Island storage card: " + ex.Message); }
                finally { Interlocked.Exchange(ref next, DateTime.UtcNow.AddSeconds(30).Ticks); Interlocked.Exchange(ref busy, 0); }
            });
        }

        static void Add(List<VolumeRow> rows, DriveInfo d, string system)
        {
            try
            {
                if (!d.IsReady || d.TotalSize <= 0) return;
                bool isSystem = string.Equals(d.Name, system, StringComparison.OrdinalIgnoreCase);
                bool usb = d.DriveType == DriveType.Removable;
                if (!usb && !isSystem && d.DriveType == DriveType.Fixed) { StorageDrive s = StorageInfo.Read(d); usb = s != null && s.External; }
                var row = new VolumeRow { Root = d.Name, Label = d.VolumeLabel, Kind = d.DriveType, Usb = usb, System = isSystem, Free = d.AvailableFreeSpace, Total = d.TotalSize };
                if (isSystem) rows.Insert(0, row); else rows.Add(row);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Sizes of the system drive's categories. One low-priority thread, bounded in time and file count, at most every
    // 6 hours, never on battery saver, battery power or a busy CPU. The result is kept on this PC.
    static class StorageCategories
    {
        public static readonly string[] Names = { "Apps", "Documents", "Media", "System" };
        public static volatile long[] Sizes;
        public static volatile bool Scanning;
        static long next, scanned;
        static int busy;
        static bool loaded;

        public static bool On { get { return SetCfg.GetBool("island-storage-categories", true); } }
        static string CacheFile { get { return Path.Combine(Path.GetDirectoryName(AppPaths.Config), "storage-categories.txt"); } }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern bool SetThreadPriority(IntPtr thread, int priority);

        public static void Want()
        {
            if (!On || DateTime.UtcNow.Ticks < Interlocked.Read(ref next) || Interlocked.Exchange(ref busy, 1) == 1) return;
            var t = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "Storage categories" };
            t.Start();
        }

        static bool PowerLimited { get { return BatterySaver.Live || (SystemInfo.HasBattery && !SystemInfo.OnAc && !SystemInfo.Charging); } }

        static void Run()
        {
            long wait = TimeSpan.FromMinutes(2).Ticks;
            try
            {
                if (!loaded) { loaded = true; Load(); }
                long age = DateTime.UtcNow.Ticks - scanned;
                if (Sizes != null && age >= 0 && age < TimeSpan.FromHours(6).Ticks) { wait = TimeSpan.FromHours(6).Ticks - age; return; }
                GlanceSampler.Want(); Thread.Sleep(2500); // a fresh CPU reading
                if (PowerLimited || GlanceSampler.Data.Cpu > 80) { Program.Log("Storage categories: waiting (CPU " + GlanceSampler.Data.Cpu + "% or on battery)"); return; }
                Scanning = true;
                SetThreadPriority(GetCurrentThread(), 0x10000); // background mode: low disk and memory priority too
                var watch = Stopwatch.StartNew();
                string root = Path.GetPathRoot(Environment.SystemDirectory), user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                Func<Environment.SpecialFolder, string> at = Environment.GetFolderPath;
                string[][] folders =
                {
                    new[] { at(Environment.SpecialFolder.ProgramFiles), at(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(at(Environment.SpecialFolder.LocalApplicationData), "Programs") },
                    new[] { at(Environment.SpecialFolder.MyDocuments), at(Environment.SpecialFolder.DesktopDirectory), Path.Combine(user, "Downloads") },
                    new[] { at(Environment.SpecialFolder.MyPictures), at(Environment.SpecialFolder.MyVideos), at(Environment.SpecialFolder.MyMusic) },
                    new[] { at(Environment.SpecialFolder.Windows) }
                };
                var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string[] group in folders) foreach (string f in group) if (f.Length > 0) all.Add(f);
                // WinSxS is mostly hard links to files already counted.
                var skip = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase) { Path.Combine(at(Environment.SpecialFolder.Windows), "WinSxS") };
                var sizes = new long[Names.Length];
                var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < folders.Length; i++)
                {
                    long deadline = watch.ElapsedMilliseconds + 60000;
                    int left = 200000;
                    foreach (string f in folders[i])
                        if (f.Length > 0 && f.StartsWith(root, StringComparison.OrdinalIgnoreCase) && done.Add(f))
                            sizes[i] += Measure(f, skip, watch, deadline, ref left);
                }
                foreach (FileInfo f in new DirectoryInfo(root).GetFiles("*.sys")) sizes[3] += f.Length; // page and hibernation files
                if (PowerLimited) return; // stopped part way: try again later
                Sizes = sizes; scanned = DateTime.UtcNow.Ticks; wait = TimeSpan.FromHours(6).Ticks;
                File.WriteAllText(CacheFile, scanned + "|" + string.Join("|", Array.ConvertAll(sizes, v => v.ToString(CultureInfo.InvariantCulture))));
                Program.Log("Storage categories measured in " + watch.ElapsedMilliseconds / 1000 + " s");
            }
            catch (Exception ex) { Program.Log("Storage categories: " + ex.Message); }
            finally { Scanning = false; Interlocked.Exchange(ref next, DateTime.UtcNow.Ticks + wait); Interlocked.Exchange(ref busy, 0); }
        }

        static void Load()
        {
            try
            {
                if (!File.Exists(CacheFile)) return;
                string[] p = File.ReadAllText(CacheFile).Split('|');
                if (p.Length != Names.Length + 1) return;
                var sizes = new long[Names.Length];
                for (int i = 0; i < sizes.Length; i++) sizes[i] = long.Parse(p[i + 1], CultureInfo.InvariantCulture);
                scanned = long.Parse(p[0], CultureInfo.InvariantCulture); Sizes = sizes;
            }
            catch (Exception ex) { Program.Log("Storage categories cache: " + ex.Message); }
        }

        // Bytes stored locally under a folder. Links and online-only cloud files are left out.
        static long Measure(string folder, HashSet<string> skip, Stopwatch watch, long deadline, ref int left)
        {
            long total = 0;
            var stack = new Stack<KeyValuePair<DirectoryInfo, int>>();
            stack.Push(new KeyValuePair<DirectoryInfo, int>(new DirectoryInfo(folder), 0));
            int seen = 0;
            while (stack.Count > 0 && left > 0 && watch.ElapsedMilliseconds < deadline)
            {
                var top = stack.Pop();
                try
                {
                    foreach (FileSystemInfo e in top.Key.EnumerateFileSystemInfos())
                    {
                        if (--left <= 0) break;
                        if (++seen % 500 == 0)
                        {
                            Thread.Sleep(10);
                            if (watch.ElapsedMilliseconds >= deadline || PowerLimited) return total;
                        }
                        var file = e as FileInfo;
                        if (file != null) { if (((int)file.Attributes & 0x401000) == 0) total += file.Length; }
                        else if ((e.Attributes & FileAttributes.ReparsePoint) == 0 && top.Value < 24 && !skip.Contains(e.FullName))
                            stack.Push(new KeyValuePair<DirectoryInfo, int>((DirectoryInfo)e, top.Value + 1));
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            return total;
        }
    }

    sealed partial class IslandForm
    {
        static Color FreeTint(VolumeRow d) { return d.Fraction >= 0.95 ? SysRed : d.Fraction >= 0.85 ? SysOrange : Color.White; }
        static Color BarTint(VolumeRow d) { return d.Fraction >= 0.95 ? SysRed : d.Fraction >= 0.85 ? SysOrange : SysBlue; }

        void DrawStorageCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            Volumes.Want();
            CardHeader(c, r, "drive", "Storage", SysTeal);
            VolumeRow[] rows = Volumes.Rows;
            if (rows.Length == 0) { CardText(c, "Reading drives…", bodyFont, Secondary, r.Left + 18, r.Top + 34 * s, r.Width - 36, 20 * s); return; }
            VolumeRow sys = rows[0];
            float dia = 54 * s, w = 6 * s, top = r.Top + 30 * s;
            var ring = new RectangleF(r.Left + 18 + w / 2, top + w / 2, dia - w, dia - w);
            Ring(c.G, ring, sys.Fraction, BarTint(sys), w, c.Alpha);
            CardText(c, (int)Math.Round(sys.Fraction * 100) + "%", nameFont, Color.White, r.Left + 10, top, dia + 16, dia, StringAlignment.Center);
            int others = Math.Min(3, rows.Length - 1);
            float x = r.Left + 28 + dia, side = others > 0 ? 100 * s : 0, mid = r.Right - 18 - side - x;
            CardText(c, StorageInfo.Size(sys.Free), bigFont, FreeTint(sys), x, r.Top + 30 * s, mid, 32 * s);
            CardText(c, AppLanguage.Format("free of {0} on {1}", StorageInfo.Size(sys.Total), sys.Letter), nameFont, Secondary, x, r.Top + 63 * s, mid, 18 * s);
            float rx = r.Right - 18 - side, y = r.Top + 29 * s + (3 - others) * 9.5f * s;
            for (int i = 1; i <= others; i++, y += 19 * s)
            {
                CardText(c, rows[i].Letter, nameFont, Secondary, rx, y, 26 * s, 18 * s);
                CardText(c, StorageInfo.Size(rows[i].Free), nameFont, FreeTint(rows[i]), rx + 24 * s, y, side - 24 * s, 18 * s, StringAlignment.Far);
            }
        }

        internal sealed class StorageView : SheetView
        {
            const double GrowSeconds = 0.6;
            Stopwatch grow;
            public override string Title { get { return "Storage"; } }
            public override string Symbol { get { return "drive"; } }
            public override Color Tint { get { return SysTeal; } }
            public override int RefreshMs { get { return 2000; } }
            public override bool Animating { get { return grow != null && grow.Elapsed.TotalSeconds < GrowSeconds + 0.05; } }
            public override void Opened() { grow = null; Volumes.Want(); StorageCategories.Want(); }

            // Ease-out from empty to full once the drives are known; offscreen pictures show the end state.
            float Progress()
            {
                if (!S.Visible) return 1;
                if (grow == null) grow = Stopwatch.StartNew();
                double left = 1 - Math.Min(1, grow.Elapsed.TotalSeconds / GrowSeconds);
                return (float)(1 - left * left * left);
            }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                Volumes.Want();
                StorageCategories.Want();
                VolumeRow[] rows = Volumes.Rows;
                if (rows.Length == 0) { S.Empty(g, p, "Reading drives…", a); return; }
                float s = S.Ds, left = p.Left + 18, w = p.Width - 36, y = p.Top + 4 * s, grown = Progress();
                var area = new RectangleF(left, y, w, p.Height - 54 * s);
                var state = g.Save();
                g.SetClip(area, CombineMode.Intersect);
                y -= S.Scroll;
                float from = y;
                y = Summary(g, rows[0], left, y, w, grown, a);
                foreach (VolumeRow d in rows)
                {
                    var r = new RectangleF(left, y, w, 68 * s);
                    y += 76 * s;
                    if (r.Bottom >= area.Top && r.Top <= area.Bottom) DriveCard(g, d, r, area, grown, a);
                }
                S.ScrollLimit(y - 8 * s - from - area.Height);
                g.Restore(state);
                S.Button(g, new RectangleF(left, p.Bottom - 40 * s, w, 30 * s), "Storage settings", SysBlue, a, () => SheetOpen(S, "ms-settings:storagesense"));
            }

            // The system drive's headline, segmented bar and legend; returns the next free line.
            float Summary(Graphics g, VolumeRow sys, float left, float y, float w, float grown, int a)
            {
                float s = S.Ds;
                var card = new RectangleF(left, y, w, 0);
                long[] sizes = StorageCategories.On ? StorageCategories.Sizes : null;
                var parts = new List<Tuple<string, long, Color>>();
                if (sizes == null) parts.Add(Tuple.Create("Used", sys.Used, BarTint(sys)));
                else
                {
                    Color[] colors = { SysBlue, SysOrange, SysPink, Color.FromArgb(142, 142, 147) };
                    long room = sys.Used;
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        long v = Math.Max(0, Math.Min(room, sizes[i]));
                        room -= v;
                        if (v > 0) parts.Add(Tuple.Create(StorageCategories.Names[i], v, colors[i]));
                    }
                    if (room > 0) parts.Add(Tuple.Create("Other", room, SysIndigo));
                }
                parts.Add(Tuple.Create("Free", sys.Free, Color.FromArgb(60, 255, 255, 255)));
                string note = StorageCategories.On && sizes == null ? (StorageCategories.Scanning ? "Calculating categories…" : "Categories appear when the PC is idle and plugged in") : null;
                int lines = sizes == null ? 0 : (parts.Count + 2) / 3;
                card.Height = (76 + lines * 18 + (lines > 0 ? 4 : 0) + (note != null ? 20 : 0)) * s;
                S.Round(g, card, 16 * s, S.Fill(a));
                float x = left + 12, inner = w - 24;
                S.Say(g, AppLanguage.Format("{0} of {1} used", StorageInfo.Size(sys.Used), StorageInfo.Size(sys.Total)), S.TitleFont, S.White(a), new RectangleF(x, y + 8 * s, inner, 26 * s));
                S.Say(g, sys.Title, S.Caption, S.Gray(a), new RectangleF(x, y + 34 * s, inner, 17 * s));
                S.Say(g, AppLanguage.Format("{0} free", StorageInfo.Size(sys.Free)), S.Row, IslandSheet.A(FreeTint(sys), a), new RectangleF(x, y + 33 * s, inner, 18 * s), StringAlignment.Far);
                var bar = new RectangleF(x, y + 56 * s, inner, 12 * s);
                S.Round(g, bar, bar.Height / 2, IslandSheet.A(Color.FromArgb(50, 255, 255, 255), a));
                float at = 0;
                for (int i = 0; i < parts.Count - 1; i++)
                {
                    float width = (float)((double)parts[i].Item2 / sys.Total) * bar.Width * grown;
                    float gap = i < parts.Count - 2 ? Math.Min(1.5f * s, width / 2) : 0;
                    Segment(g, bar, bar.Left + at, width - gap, IslandSheet.A(parts[i].Item3, a));
                    at += width;
                }
                float ly = y + 76 * s;
                for (int i = 0; i < (lines > 0 ? parts.Count : 0); i++)
                {
                    float lx = x + i % 3 * inner / 3, row = ly + i / 3 * 18 * s;
                    S.Dot(g, IslandSheet.A(parts[i].Item3, a), lx + 4 * s, row + 8 * s, 8 * s);
                    S.Say(g, parts[i].Item1 + "  " + StorageInfo.Size(parts[i].Item2), S.Small, S.Gray(a), new RectangleF(lx + 12 * s, row, inner / 3 - 12 * s, 16 * s));
                }
                if (note != null) S.Say(g, note, S.Caption, S.Gray(a), new RectangleF(x, y + 72 * s, inner, 18 * s));
                return y + card.Height + 8 * s;
            }

            // One stretch of a capsule bar, rounded only where it meets the capsule's ends.
            static void Segment(Graphics g, RectangleF bar, float x, float width, Color color)
            {
                if (width < 0.5f) return;
                var state = g.Save();
                g.SetClip(new RectangleF(x, bar.Top - 1, width, bar.Height + 2), CombineMode.Intersect);
                using (var path = Layered.RoundedRect(bar, bar.Height / 2))
                using (var b = new SolidBrush(color)) g.FillPath(b, path);
                g.Restore(state);
            }

            void DriveCard(Graphics g, VolumeRow d, RectangleF r, RectangleF area, float grown, int a)
            {
                float s = S.Ds;
                bool hover = r.Contains(S.Pointer) && area.Contains(S.Pointer);
                S.Round(g, r, 16 * s, hover ? IslandSheet.A(Color.FromArgb(46, 255, 255, 255), a) : S.Fill(a));
                float cx = r.Left + 28 * s, cy = r.Top + r.Height / 2;
                S.Dot(g, IslandSheet.A(Color.FromArgb(32, 255, 255, 255), a), cx, cy, 34 * s);
                Color tint = IslandSheet.A(SysTeal, a);
                if (d.Kind == DriveType.Network) StackSymbols.Draw(g, "network", cx, cy, 0.8f * s, tint);
                else if (d.Usb) UsbGlyph(g, cx, cy, s, tint);
                else StackSymbols.Draw(g, "drive", cx, cy, 0.8f * s, tint);
                float x = r.Left + 54 * s, w = r.Right - 12 - x;
                S.Say(g, d.Title, S.Row, S.White(a), new RectangleF(x, r.Top + 7 * s, w - 104 * s, 20 * s));
                S.Say(g, StorageInfo.Size(d.Free) + " free", S.Row, IslandSheet.A(FreeTint(d), a), new RectangleF(x + w - 104 * s, r.Top + 7 * s, 104 * s, 20 * s), StringAlignment.Far);
                S.Slider(g, new RectangleF(x, r.Top + 32 * s, w, 6 * s), (float)d.Fraction * grown, IslandSheet.A(BarTint(d), a), a, null);
                S.Say(g, StorageInfo.Size(d.Used) + " of " + StorageInfo.Size(d.Total) + " used", S.Caption, S.Gray(a), new RectangleF(x, r.Top + 43 * s, w - 70 * s, 18 * s));
                string root = d.Root;
                S.AddHit(Rectangle.Round(RectangleF.Intersect(r, area)), () => SheetOpen(S, root));
                if (d.Fraction <= 0.9) return;
                var clean = new RectangleF(x + w - 70 * s, r.Top + 43 * s, 70 * s, 18 * s);
                S.Say(g, "Clean up", S.Row, IslandSheet.A(SysBlue, a), clean, StringAlignment.Far);
                S.AddHit(Rectangle.Round(RectangleF.Intersect(clean, area)), () => SheetOpen(S, "ms-settings:storagesense"));
            }

            static void UsbGlyph(Graphics g, float cx, float cy, float s, Color c)
            {
                using (var pen = new Pen(c, IslandTheme.GlyphStroke * s * 0.9f) { LineJoin = LineJoin.Round })
                using (var body = Layered.RoundedRect(new RectangleF(cx - 5 * s, cy - 2 * s, 10 * s, 11 * s), 2.5f * s))
                {
                    g.DrawPath(pen, body);
                    g.DrawRectangle(pen, cx - 3 * s, cy - 8 * s, 6 * s, 6 * s);
                }
            }
        }
    }
}
