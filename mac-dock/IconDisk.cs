// On-disk cache of finished dock icons (%APPDATA%\MacDock\iconcache\*.png), so a cold start (e.g. right after login,
// when the machine is busy) does not rebuild every icon from the shell. The file name carries a stamp of everything the
// icon depends on (this exe, light/dark mode, icon-pack folders, the target's own file time), so stale entries are just ignored.

using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MacDock
{
    static class IconDisk
    {
        static readonly string Dir = Path.Combine(AppPaths.DataDir, "iconcache");
        static readonly object stampGate = new object();
        static readonly System.Diagnostics.Stopwatch stampClock = System.Diagnostics.Stopwatch.StartNew();
        static long exeTicks = -1;
        static string cachedDirKey;
        static string cachedDirStamp;
        static long cachedDirAt = -10000;

        static string BaseStamp()
        {
            bool light = Theme.Light;
            bool packOn = false;
            string customDir = null;
            try { packOn = IconPack.Enabled; } catch { }
            try { customDir = IconPack.CustomDir; } catch { }

            string dirStamp;
            long ticks;
            lock (stampGate)
            {
                if (exeTicks < 0)
                {
                    try { exeTicks = File.GetLastWriteTimeUtc(System.Windows.Forms.Application.ExecutablePath).Ticks; }
                    catch { exeTicks = 0; }
                }
                ticks = exeTicks;
                long now = stampClock.ElapsedMilliseconds;
                string dirKey = (customDir ?? "") + "|" + IconChoice.Version;
                if (cachedDirStamp == null || cachedDirKey != dirKey || now - cachedDirAt >= 2000)
                {
                    var dsb = new StringBuilder();
                    try
                    {
                        foreach (string d in new[] { AppPaths.IconsDir, customDir, Path.Combine(AppPaths.IconsDir, "dark"), Path.GetFullPath(Path.Combine(AppPaths.ExeDir, "..", "icons")), Path.GetFullPath(Path.Combine(AppPaths.ExeDir, "..", "dark-icons")), Path.Combine(AppPaths.ExeDir, "icons-theme") })
                            if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dsb.Append(d).Append(Directory.GetLastWriteTimeUtc(d).Ticks).Append('|');
                        if (File.Exists(AppPaths.IconMap)) dsb.Append(File.GetLastWriteTimeUtc(AppPaths.IconMap).Ticks);
                    }
                    catch { }
                    cachedDirKey = dirKey;
                    cachedDirStamp = dsb.ToString();
                    cachedDirAt = now;
                }
                dirStamp = cachedDirStamp;
            }

            var sb = new StringBuilder("v1|");
            if (ticks != 0) sb.Append(ticks).Append('|');
            sb.Append(light).Append('|').Append(packOn).Append('|').Append(customDir ?? "").Append('|').Append(dirStamp);
            return sb.ToString();
        }

        static string PathFor(string key, string target)
        {
            string stamp = BaseStamp() + "|ic" + IconChoice.Version + IconChoice.GlobalOriginal + "|" + DockForm.IconSourcePx + "|" + key;
            // A slow drive: the last known file time, so a cached icon shows without touching that drive.
            long known = AppInfo.Slow(target) ? DockScan.RecalledStamp(target) : 0;
            if (known == 0) known = DockForm.FileStamp(target);
            if (known != 0) stamp += "|" + known;
            using (var sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(stamp));
                return Path.Combine(Dir, BitConverter.ToString(h).Replace("-", "").ToLowerInvariant() + ".png");
            }
        }

        public static Bitmap TryLoad(string key, string target)
        {
            try
            {
                string p = PathFor(key, target);
                if (!File.Exists(p) || File.GetLastWriteTimeUtc(p) < DateTime.UtcNow.AddDays(-1)) return null; // daily refresh, so a one-off fallback icon doesn't stick
                using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var img = Image.FromStream(fs, false, false))
                    return new Bitmap(img); // detached copy: no file lock, no stream dependency
            }
            catch { return null; }
        }

        public static void Save(string key, string target, Bitmap bmp)
        {
            if (bmp == null) return;
            try
            {
                Directory.CreateDirectory(Dir);
                string p = PathFor(key, target);
                string tmp = p + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var copy = new Bitmap(bmp)) copy.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                    if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
                // keep the folder from growing forever: drop files not touched for 60 days
                if ((Environment.TickCount & 7) == 0)
                    foreach (string f in Directory.GetFiles(Dir, "*.png"))
                        if (File.GetLastAccessTimeUtc(f) < DateTime.UtcNow.AddDays(-60) && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-60)) File.Delete(f);
            }
            catch { }
        }
    }
}
