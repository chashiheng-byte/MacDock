// Keeps copies of the person's settings across updates. Nothing is ever put back: a damaged file stays as it is. Everything they choose lives in
// AppPaths.DataDir (never in the install folder). backups\good holds the last readable copy of every settings file (to look at or copy by hand);
// backups\before-update-* holds the files as they were when a new build first started.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace MacDock
{
    static class SettingsStore
    {
        static System.Threading.Timer timer;
        static readonly object gate = new object();

        static string Backups { get { return Path.Combine(AppPaths.DataDir, "backups"); } }
        static string Good { get { return Path.Combine(Backups, "good"); } }

        // Replaces a file in one step, so a crash or power cut leaves either the old or the new content.
        public static void WriteLines(string path, System.Collections.Generic.IEnumerable<string> lines, Encoding encoding = null)
        {
            if (IsProtected(path))
                throw new IOException("Settings file is damaged and protected from overwriting: " + Path.GetFileName(path));
            string tmp = path + ".tmp";
            lock (gate)
            {
                File.WriteAllLines(tmp, lines, encoding ?? new UTF8Encoding(false));
                try
                {
                    for (int attempt = 1; ; attempt++)
                        try
                        {
                            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                            return;
                        }
                        catch (IOException) { if (attempt >= 8) throw; System.Threading.Thread.Sleep(30); } // a reader holds it for a moment
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
            }
        }

        public static object Gate { get { return gate; } }

        // The settings text, or null when the file stays missing or blank. Waits out our own and other writers, so a
        // save in progress is never taken for "no settings".
        public static string[] ReadSettled(string path)
        {
            bool lockedByProtect = IsProtected(path);
            int maxAttempts = lockedByProtect ? 1 : 8;
            lock (gate)
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            string[] lines = File.ReadAllLines(path);
                            if (lines.Any(l => l.Trim().Length > 0)) return lines;
                        }
                    }
                    catch (IOException) { if (attempt >= maxAttempts) throw; }
                    if (attempt >= maxAttempts) return null;
                    System.Threading.Thread.Sleep(30);
                }
        }

        // The only place the default settings are ever written: a true first install (no settings and no backups
        // folder yet). CreateNew can't replace an existing file.
        static void FirstInstall()
        {
            if (File.Exists(AppPaths.Config) || Directory.Exists(Backups)) return;
            using (var w = new StreamWriter(new FileStream(AppPaths.Config, FileMode.CreateNew), new UTF8Encoding(false)))
            foreach (string line in DockForm.DefaultConfig) w.WriteLine(line);
        }

        // Once, by the running dock, before anything reads a setting.
        public static void Start()
        {
            try
            {
                FirstInstall();
                Directory.CreateDirectory(Good);
                Protect();
                BeforeUpdate();
                Keep();
                timer = new System.Threading.Timer(_ => Keep(), null, 120000, 120000);
            }
            catch (Exception e) { Program.Log("Settings backup: " + e.Message); }
        }

        static bool IsSetting(string file)
        {
            string name = Path.GetFileName(file).ToLowerInvariant(), ext = Path.GetExtension(name);
            if (ext != ".txt" && ext != ".json" && ext != ".ics") return false;
            // Downloaded caches and live state are not settings.
            return !(name.StartsWith("desktop-widget-") || name.StartsWith("quick-notes.bad-") || name == "fx-rates.json" || name == "island-live.txt");
        }

        // False for what a crash or a full disk leaves behind: zero bytes, a block of zeros, half a JSON file.
        public static bool Readable(string file)
        {
            byte[] b = File.ReadAllBytes(file);
            string name = Path.GetFileName(file).ToLowerInvariant();
            bool json = name.EndsWith(".json");
            if (b.Length == 0) return !json && name != "dock.txt";
            bool utf16 = b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF)); // saved by an editor
            if (!utf16 && Array.IndexOf(b, (byte)0) >= 0) return false;
            if (name == "dock.txt") return File.ReadAllText(file).Trim().Length > 0;
            if (!json) return true;
            try { new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)); return true; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        // held open while the dock runs, so nothing can write over, replace or delete a damaged file
        static readonly System.Collections.Generic.List<FileStream> held = new System.Collections.Generic.List<FileStream>();
        static readonly System.Collections.Generic.HashSet<string> protectedFiles =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsProtected(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch { full = path; }
            lock (gate) return protectedFiles.Contains(full);
        }

        static void Protect()
        {
            foreach (string f in Directory.GetFiles(AppPaths.DataDir).Where(IsSetting))
                try
                {
                    if (Readable(f)) continue;
                    held.Add(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read));
                    lock (gate) protectedFiles.Add(Path.GetFullPath(f));
                    Program.Log("Settings file is damaged and is left as it is (nothing writes to it while MacDock runs): " + f);
                    Notice(f);
                }
                catch (Exception e) { Program.Log("Settings check " + Path.GetFileName(f) + ": " + e.Message); }
            foreach (string copy in Directory.GetFiles(Good).Where(IsSetting))
                if (!File.Exists(Path.Combine(AppPaths.DataDir, Path.GetFileName(copy)))) Program.Log("Settings file is missing and is not brought back (last copy: " + copy + ")");
        }

        // Nothing is repaired or brought back: the person is told, and decides.
        static void Notice(string file)
        {
            var show = new System.Threading.Thread(() =>
            {
                if (MacBox.Show(AppLanguage.Format("The settings file {0} is damaged. MacDock has left it untouched.\n\nOpen the folder with the saved copies, so you can choose what to put back?", Path.GetFileName(file)),
                    "MacDock", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Warning) != System.Windows.Forms.DialogResult.Yes) return;
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + Backups + "\""); } catch (Exception e) { Program.Log(e); }
            }) { IsBackground = true };
            show.SetApartmentState(System.Threading.ApartmentState.STA);
            show.Start();
        }

        static void BeforeUpdate()
        {
            var exe = new FileInfo(System.Windows.Forms.Application.ExecutablePath);
            string build = exe.Length + " " + exe.LastWriteTimeUtc.Ticks, mark = Path.Combine(Backups, "build.txt");
            if (File.Exists(mark) && File.ReadAllText(mark) == build) return;
            string to = Path.Combine(Backups, "before-update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(AppPaths.DataDir).Where(IsSetting)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            File.WriteAllText(mark, build);
        }

        // Refreshes the last good copies. An unreadable file never replaces a good one.
        static void Keep()
        {
            lock (gate)
                try
                {
                    foreach (string f in Directory.GetFiles(AppPaths.DataDir).Where(IsSetting))
                        try
                        {
                            var from = new FileInfo(f); var to = new FileInfo(Path.Combine(Good, from.Name));
                            if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc) continue;
                            if (!Readable(f)) continue;
                            File.Copy(f, to.FullName + ".tmp", true);
                            if (to.Exists) File.Replace(to.FullName + ".tmp", to.FullName, null); else File.Move(to.FullName + ".tmp", to.FullName);
                        }
                        catch (IOException) { } // being written: next round
                }
                catch (Exception e) { Program.Log("Settings backup: " + e.Message); }
        }
    }
}
