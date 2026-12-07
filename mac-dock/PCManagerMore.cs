// Three extras: Space Map (folder sizes you click through, read only), Steam games not played for two months
// (uninstalled by Steam only) and the "Your call" cleanup tier (never ticked, never near personal folders).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace MacDock
{
    sealed class PcDir
    {
        public string Path; public long Size, Rest; public int RestCount; public PcDir Up;
        public readonly List<PcDir> Dirs = new List<PcDir>();
        public readonly List<PcFile> Files = new List<PcFile>(); // only the big ones; the others are summed in Rest
    }

    sealed class PcMap { public PcDir Root; public volatile bool Cancel, Done; public volatile int Seen; }

    sealed class PcGame2 { public string Id, Name; public long Size; public DateTime Played; }

    static partial class PcData
    {
        // ---------- space map ----------
        public static void ScanMap(PcMap m)
        {
            var all = new List<PcDir> { m.Root };
            for (int i = 0; i < all.Count && !m.Cancel; i++)
            {
                PcDir d = all[i];
                try
                {
                    foreach (FileSystemInfo e in new DirectoryInfo(d.Path).EnumerateFileSystemInfos())
                    {
                        if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue; // links and junctions are never followed
                        var f = e as FileInfo;
                        if (f == null) { var sub = new PcDir { Path = e.FullName, Up = d }; d.Dirs.Add(sub); all.Add(sub); continue; }
                        m.Seen++;
                        long n = (f.Attributes & FileAttributes.Offline) != 0 ? 0 : f.Length; // cloud-only files take no room
                        d.Size += n;
                        if (n >= 50L << 20) d.Files.Add(new PcFile { Path = f.FullName, Size = n });
                        else { d.Rest += n; d.RestCount++; }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
            }
            if (m.Cancel) return;
            for (int i = all.Count - 1; i > 0; i--) all[i].Up.Size += all[i].Size; // children come after their parent
            m.Done = true;
        }

        // ---------- Steam games ----------
        static string Vdf(string text, string key)
        {
            Match m = Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        static IEnumerable<string> SteamLibraries()
        {
            var roots = new List<string>();
            string steam = Text(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
            if (!string.IsNullOrEmpty(steam))
            {
                steam = steam.Replace('/', '\\');
                roots.Add(steam);
                string list = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                if (File.Exists(list))
                    foreach (Match m in Regex.Matches(File.ReadAllText(list), "\"path\"\\s*\"([^\"]*)\"")) roots.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            return roots.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // Installed games whose last play (or, if never played, last update) is over 60 days old. Reads only.
        public static List<PcGame2> UnplayedGames(IEnumerable<string> libraries = null)
        {
            var found = new List<PcGame2>();
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc), limit = DateTime.UtcNow.AddDays(-60);
            foreach (string lib in libraries ?? SteamLibraries())
                try
                {
                    string apps = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(apps)) continue;
                    foreach (string file in Directory.GetFiles(apps, "appmanifest_*.acf"))
                    {
                        string text = File.ReadAllText(file), id = Vdf(text, "appid"), name = Vdf(text, "name");
                        long played, updated, size, number;
                        if (name == null || !long.TryParse(id, out number) || number == 228980) continue; // 228980: shared redistributables
                        long.TryParse(Vdf(text, "LastPlayed"), out played);
                        long.TryParse(Vdf(text, "LastUpdated"), out updated);
                        long.TryParse(Vdf(text, "SizeOnDisk"), out size);
                        long last = played > 0 ? played : updated;
                        if (last <= 0 || epoch.AddSeconds(last) > limit || found.Any(g => g.Id == id)) continue;
                        found.Add(new PcGame2 { Id = id, Name = name, Size = size, Played = played > 0 ? epoch.AddSeconds(played) : DateTime.MinValue });
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
            return found.OrderByDescending(g => g.Size).ToList();
        }

        // ---------- your call ----------
        // Never the user folder or a drive itself, and nothing in (or holding) the user's own folders.
        static bool Blocked(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd('\\'), home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (full.Length <= 2 || Under(home, full)) return true;
            var own = new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Path.Combine(home, "Documents"), Path.Combine(home, "Desktop"),
                Path.Combine(home, "Pictures"), Path.Combine(home, "Videos"), Path.Combine(home, "Music"), Path.Combine(home, "Downloads"), Environment.GetEnvironmentVariable("OneDrive") };
            return own.Any(d => !string.IsNullOrEmpty(d) && (Under(full, d) || Under(d, full)));
        }

        static void AddYourCall(List<PcJunk> kinds)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                drive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            Action<string, string, string[], string[]> add = (name, note, running, folders) =>
            {
                string[] there = folders.Where(d => !Blocked(d) && Directory.Exists(d) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).ToArray();
                if (there.Length == 0) return;
                kinds.Add(new PcJunk { Name = name, Note = Running(running) ? AppLanguage.Format("Quit {0} first. Skipped while it is open", running[0]) : note, Folders = there, MinAgeHours = 168, Apps = running, Cache = true, YourCall = true });
            };
            add("Gradle and Cargo caches", "Downloaded again by the next build, which will be slow", new[] { "java", "cargo" }, new[] { Path.Combine(home, @".gradle\caches"), Path.Combine(home, @".cargo\registry\cache") });
            add("Maven and NuGet packages", "Downloaded again. Packages you installed by hand are lost", new[] { "java", "devenv" }, new[] { Path.Combine(home, @".m2\repository"), Path.Combine(home, @".nuget\packages") });
            add("Adobe media cache", "Premiere and After Effects rebuild it when a project opens", new[] { "Adobe Premiere Pro", "AfterFX" }, new[] { Path.Combine(roaming, @"Adobe\Common\Media Cache Files"), Path.Combine(roaming, @"Adobe\Common\Media Cache") });
            add("Driver installer leftovers", "NVIDIA and AMD setup files. Needed only to reinstall a driver", null, new[] { Path.Combine(drive, @"NVIDIA\DisplayDriver"), Path.Combine(drive, "AMD") });
        }
    }

    sealed partial class PCManagerApp
    {
        // ---------- Space Map page ----------
        PcMap map;
        PcDir at;

        bool Mapping { get { return map != null && !map.Done && !map.Cancel; } }

        void MapDrive(string root)
        {
            if (map != null) map.Cancel = true;
            PcMap m = map = new PcMap { Root = new PcDir { Path = root } };
            at = null;
            new Thread(() =>
            {
                try { PcData.ScanMap(m); }
                catch (Exception ex) { Program.Log(ex); m.Cancel = true; }
                try { BeginInvoke((Action)(() => { if (map == m && m.Done) at = m.Root; Invalidate(); })); }
                catch (InvalidOperationException) { } // the window has gone
            }) { IsBackground = true, Priority = ThreadPriority.Lowest }.Start();
            Animate(); Invalidate();
        }

        void Into(PcDir d) { at = d; scroll = 0; bar.Reset(); Invalidate(); }

        void AddMap(List<Item> l)
        {
            if (Mapping)
            {
                l.Add(new Item { Title = AppLanguage.Format("Measuring {0}", map.Root.Path), Sub = AppLanguage.Format("{0} files", map.Seen.ToString("N0")), Sweep = true, Bar = 0, Button = "Cancel", Run = () => { map.Cancel = true; map = null; Invalidate(); } });
                return;
            }
            if (at == null)
            {
                l.Add(Head("Choose a drive. Nothing is changed or deleted here"));
                foreach (VolumeRow each in Volumes.Rows)
                {
                    VolumeRow v = each;
                    if (!CanClean(v.Root)) continue;
                    l.Add(new Item { Title = v.Title, Sub = AppLanguage.Format("{0} used of {1}", Size_(v.Used), Size_(v.Total)), Bar = v.Fraction, Button = "Map", Run = () => MapDrive(v.Root) });
                }
                return;
            }
            PcDir here = at;
            l.Add(new Item { Title = here.Path, Sub = "Measured size of what this account can read", Value = Size_(here.Size), Button = here.Up == null ? "Drives" : "Back", Run = () => Into(here.Up), Second = "Show", Run2 = () => Reveal(here.Path) });
            var rows = here.Dirs.Select(d => new { Size = d.Size, Dir = d, File = (PcFile)null }).Concat(here.Files.Select(f => new { Size = f.Size, Dir = (PcDir)null, File = f })).OrderByDescending(r => r.Size).Take(100);
            foreach (var each in rows)
            {
                var r = each;
                if (r.Size <= 0) continue;
                string full = r.Dir != null ? r.Dir.Path : r.File.Path;
                l.Add(new Item
                {
                    Title = Path.GetFileName(full), Sub = r.Dir != null ? "Folder" : "File", Value = Size_(r.Size), Bar = here.Size > 0 ? (double)r.Size / here.Size : 0,
                    Button = r.Dir != null ? "Open" : "Show", Run = r.Dir != null ? (Action)(() => Into(r.Dir)) : () => Reveal(full)
                });
            }
            if (here.RestCount > 0) l.Add(new Item { Title = AppLanguage.Format("{0} smaller files", here.RestCount.ToString("N0")), Value = Size_(here.Rest) });
        }

        // ---------- games not played lately ----------
        List<PcGame2> unplayed;

        void AddUnplayed(List<Item> l)
        {
            if (unplayed == null || unplayed.Count == 0) return;
            l.Add(Head("Steam games not played for 2 months"));
            foreach (PcGame2 each in unplayed)
            {
                PcGame2 g = each;
                l.Add(new Item
                {
                    Title = g.Name, Sub = g.Played == DateTime.MinValue ? "No play recorded" : AppLanguage.Format("Last played {0}", AppLanguage.FormatDateYmdShort(g.Played.ToLocalTime())),
                    Value = Size_(g.Size), Button = "Uninstall", Run = () => UninstallGame(g)
                });
            }
        }

        void UninstallGame(PcGame2 g)
        {
            if (!Sure(AppLanguage.Format("Uninstall “{0}”?", g.Name), AppLanguage.Format("Steam opens and does the uninstall ({0}). Saves kept only on this PC may be lost.", Size_(g.Size)), "Open Steam")) return;
            try { Process.Start("steam://uninstall/" + g.Id); status = "Finish in Steam, then press F5."; }
            catch (Exception ex) { Program.Log(ex); status = "Steam couldn't be opened."; }
            Invalidate();
        }
    }
}
