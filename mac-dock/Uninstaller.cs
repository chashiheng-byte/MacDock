// Uninstall engine for Launchpad: works out what an app is (Store package, registered program, MSI product, broken
// entry, portable app, bare shortcut) and runs or removes it. UI is in UninstallFlow.cs. No shells are ever started.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace MacDock
{
    static class Uninstaller
    {
        public enum Kind { Protected, MacDockSelf, Store, Command, Msi, Broken, Portable, Shortcut, NotFound }

        public sealed class Entry
        {
            public RegistryHive Hive;
            public RegistryView View;
            public string Key; // the subkey name under Uninstall
            public string DisplayName, UninstallString, QuietString, InstallLocation, DisplayIcon, Publisher;
            public bool Msi, SystemComponent, NoRemove;
        }

        public sealed class Plan
        {
            public Kind Kind;
            public string Name, AppId;
            public Entry Entry;                // the registry entry, when one matched
            public string Exe, Args;           // what to run
            public string ProductCode;         // MSI
            public string Target;              // the app's program file, when known
            public string Folder;              // portable app folder that may be recycled
            public string Url;                 // a web link shortcut
            public string Reason;              // why it is protected / broken
            public string Warning;             // asks for a second confirmation
            public List<string> Shortcuts = new List<string>();
            public List<string> Packages = new List<string>();
        }

        public sealed class Result
        {
            public bool Ok, Reboot;
            public string Message;
        }

        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        // ---------- analysis (read only) ----------

        public static Plan Analyze(string name, string appId)
        {
            var p = new Plan { Name = name, AppId = appId ?? "" };
            string family = StoreFamily(p.AppId);
            if (family != null && AnalyzeStore(p, family)) return p;

            if (Regex.IsMatch(p.AppId, @"^[a-z][a-z0-9+.\-]+://", RegexOptions.IgnoreCase)) p.Url = p.AppId;
            string idPath = ExpandKnownFolder(p.AppId);
            if (idPath != null && !File.Exists(idPath)) idPath = null;

            var targets = new List<string>();
            string linkArgs = "";
            var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in FindShortcuts(name, arguments))
            {
                if (link.Value.Length > 0 && Regex.IsMatch(link.Value, @"^[a-z][a-z0-9+.\-]+://", RegexOptions.IgnoreCase))
                {
                    if (p.Url != null && !string.Equals(link.Value, p.Url, StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.Url == null) p.Url = link.Value;
                }
                else if (idPath != null && link.Value.Length > 0 && !Same(link.Value, idPath)) continue;
                else if (link.Value.Length > 2 && link.Value[1] == ':') targets.Add(link.Value);
                p.Shortcuts.Add(link.Key);
                string a;
                if (arguments.TryGetValue(link.Key, out a) && a.Length > 0) linkArgs = a;
            }
            if (idPath != null) targets.Insert(0, idPath);
            p.Target = targets.FirstOrDefault(File.Exists) ?? targets.FirstOrDefault();

            string own = System.Windows.Forms.Application.ExecutablePath;
            bool self = string.Equals(name, "MacDock", StringComparison.OrdinalIgnoreCase) || (p.Target != null && Same(p.Target, own));

            string windows = Env(Environment.SpecialFolder.Windows);
            // "cmd.exe /k C:\Program Files\...": a program's own shortcut that merely starts through a Windows tool.
            bool thirdParty = Regex.Matches(linkArgs, @"[A-Za-z]:\\[^""]*").Cast<Match>().Any(m => !Under(m.Value, windows));
            if (!self && ((!thirdParty && targets.Any(t => Under(t, windows) && !IsHostExe(t))) ||
                p.AppId.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase)))
            {
                p.Kind = Kind.Protected; p.Reason = name + " is part of Windows. It can't be uninstalled from here; optional parts of Windows are managed in Settings.";
                return p;
            }

            bool program = p.Target != null && p.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            // A web link or a help/document shortcut must never take the parent program with it, so only an exact name counts.
            bool linkOnly = p.Url != null || (p.Target != null && !program);
            // A shortcut that starts some other program with options (a web app, a script) must not take that program with it.
            bool borrowed = program && linkArgs.Length > 0 && Squash(Path.GetFileNameWithoutExtension(p.Target)) != Squash(name);
            List<Entry> entries = ReadEntries();
            var matches = entries.Select(e => new KeyValuePair<int, Entry>(Score(e, name, program && !borrowed ? targets : new List<string>()), e))
                .Where(m => m.Key >= (linkOnly ? 80 : 1))
                .OrderByDescending(m => m.Key + (Runnable(m.Value) ? 5 : 0) - (m.Value.SystemComponent ? 20 : 0)).Select(m => m.Value).ToList();

            if (self) p.Warning = "This removes MacDock itself: the dock, top bar and Launchpad will be gone.";

            Entry working = matches.FirstOrDefault(Runnable);
            if (working != null) { p.Entry = working; UseEntry(p, working); AddWarning(p, working); if (self) p.Kind = Kind.MacDockSelf; return p; }
            if (self) { p.Kind = Kind.Protected; p.Reason = "MacDock has no uninstall entry on this PC. Quit it and delete its folder to remove it."; return p; }

            if (p.Url == null && p.Target == null && matches.Count == 0 && p.Shortcuts.Count > 0 && FindMsiProduct(name) == null)
            {
                p.Kind = Kind.NotFound; p.Reason = "MacDock can't tell which program " + name + " belongs to. Look for it in Windows Settings.";
                return p;
            }

            if ((linkOnly || borrowed) && matches.Count == 0)
            {
                p.Kind = p.Shortcuts.Count > 0 ? Kind.Shortcut : Kind.NotFound;
                p.Reason = borrowed ? name + " is only a shortcut that opens " + p.Target + " with options. Removing it leaves that program installed."
                    : p.Url != null ? name + " is only a web link (" + p.Url + "). No program is installed for it."
                    : name + " is only a shortcut to a file (" + p.Target + "). No program is installed for it.";
                return p;
            }

            if (matches.Count > 0) { p.Entry = matches[0]; AddWarning(p, matches[0]); }

            // Broken or missing entry: an MSI product of the same name, then an uninstaller inside the install folder.
            string code = FindMsiProduct(p.Entry != null ? p.Entry.DisplayName : name) ?? (p.Entry != null ? FindMsiProduct(name) : null);
            if (code != null) { UseMsi(p, code); return p; }

            var folders = new List<string>();
            if (p.Entry != null && !string.IsNullOrEmpty(p.Entry.InstallLocation)) folders.Add(Clean(p.Entry.InstallLocation));
            if (program) folders.AddRange(targets.Select(SafeDirOf));
            foreach (string dir in folders)
            {
                if (dir == null || !IsAppFolder(dir)) continue;
                string un = FindFolderUninstaller(dir);
                if (un != null) { p.Kind = Kind.Command; p.Exe = un; p.Args = ""; return p; }
            }

            if (p.Entry != null)
            {
                p.Kind = Kind.Broken;
                p.Reason = "The uninstall entry for " + p.Entry.DisplayName + " is broken: " + (string.IsNullOrWhiteSpace(p.Entry.UninstallString)
                    ? "it has no uninstall command." : "its uninstaller is missing or can't be run (" + p.Entry.UninstallString + ").");
                if (!IsDead(p.Entry)) p.Entry = null; // only an entry that truly can't run may be deleted
                return p;
            }

            if (program && File.Exists(p.Target))
            {
                string dir = SafeDirOf(p.Target);
                if (dir != null && FolderRefusal(dir) == null && FolderBelongsTo(dir, name, p.Target)) p.Folder = dir;
                p.Kind = Kind.Portable;
                p.Reason = name + " has no uninstaller (a portable app). Program: " + p.Target;
                return p;
            }

            p.Kind = p.Shortcuts.Count > 0 ? Kind.Shortcut : Kind.NotFound;
            p.Reason = p.Shortcuts.Count > 0 ? "No program or uninstaller was found for " + name + "; only its shortcut is left."
                : "Nothing registered, no program file and no shortcut was found for " + name + ".";
            return p;
        }

        static void UseEntry(Plan p, Entry e)
        {
            string code = MsiCode(e);
            if (code != null) { UseMsi(p, code); return; }
            string cmd = !string.IsNullOrWhiteSpace(e.UninstallString) && CommandWorks(e.UninstallString) ? e.UninstallString : e.QuietString;
            ParseCommand(cmd, out p.Exe, out p.Args);
            p.Kind = Kind.Command;
        }

        static void UseMsi(Plan p, string code)
        {
            p.Kind = Kind.Msi; p.ProductCode = code;
            p.Exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe"); p.Args = "/X" + code + " /norestart";
        }

        static void AddWarning(Plan p, Entry e)
        {
            bool system = e.SystemComponent || e.NoRemove ||
                ((e.Publisher ?? "").IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 Regex.IsMatch(e.DisplayName ?? "", @"runtime|redistributable|\.NET|WebView2|driver|Windows|Edge|SDK", RegexOptions.IgnoreCase)) ||
                Regex.IsMatch(e.DisplayName ?? "", @"\bdrivers?\b|chipset", RegexOptions.IgnoreCase);
            if (system && p.Warning == null) p.Warning = e.DisplayName + " looks like a system component or driver. Other programs or Windows itself may stop working without it.";
        }

        // ---------- registry ----------

        public static List<Entry> ReadEntries()
        {
            var list = new List<Entry>();
            var places = new List<KeyValuePair<RegistryHive, RegistryView>>
            {
                new KeyValuePair<RegistryHive, RegistryView>(RegistryHive.CurrentUser, RegistryView.Registry64),
                new KeyValuePair<RegistryHive, RegistryView>(RegistryHive.LocalMachine, RegistryView.Registry64),
                new KeyValuePair<RegistryHive, RegistryView>(RegistryHive.LocalMachine, RegistryView.Registry32)
            };
            foreach (var place in places)
            {
                try
                {
                    using (var hive = RegistryKey.OpenBaseKey(place.Key, place.Value))
                    using (var root = hive.OpenSubKey(UninstallKey))
                    {
                        if (root == null) continue;
                        foreach (string n in root.GetSubKeyNames())
                        {
                            try { Entry e = ReadEntry(root, n, place.Key, place.Value); if (e != null) list.Add(e); }
                            catch (Exception ex) { Program.Log(ex); }
                        }
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            }
            return list;
        }

        static Entry ReadEntry(RegistryKey root, string n, RegistryHive hive, RegistryView view)
        {
            using (var k = root.OpenSubKey(n))
            {
                if (k == null) return null;
                string display = k.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(display) || k.GetValue("ParentKeyName") != null) return null; // updates have a parent
                return new Entry
                {
                    Hive = hive, View = view, Key = n, DisplayName = display.Trim(),
                    UninstallString = k.GetValue("UninstallString") as string, QuietString = k.GetValue("QuietUninstallString") as string,
                    InstallLocation = k.GetValue("InstallLocation") as string, DisplayIcon = k.GetValue("DisplayIcon") as string,
                    Publisher = k.GetValue("Publisher") as string, Msi = Flag(k, "WindowsInstaller"),
                    SystemComponent = Flag(k, "SystemComponent"), NoRemove = Flag(k, "NoRemove")
                };
            }
        }

        static bool Flag(RegistryKey k, string v) { object o = k.GetValue(v); return o is int && (int)o == 1; }

        public static bool EntryExists(Entry e)
        {
            try
            {
                using (var hive = RegistryKey.OpenBaseKey(e.Hive, e.View))
                using (var k = hive.OpenSubKey(UninstallKey + "\\" + e.Key))
                    return k != null && k.GetValue("DisplayName") != null;
            }
            catch { return true; }
        }

        // Deletes a dead entry. Throws UnauthorizedAccessException / SecurityException when it needs administrator rights.
        public static void DeleteEntry(Entry e)
        {
            using (var hive = RegistryKey.OpenBaseKey(e.Hive, e.View))
            using (var root = hive.OpenSubKey(UninstallKey, true))
                if (root != null) root.DeleteSubKeyTree(e.Key, false);
        }

        public static Entry FindEntry(RegistryHive hive, RegistryView view, string key)
        {
            return ReadEntries().FirstOrDefault(e => e.Hive == hive && e.View == view && e.Key == key);
        }

        // ---------- matching ----------

        static string Squash(string s) { return new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()); }

        // "Iriun Webcam version 2.8.10" and "OBS Studio (64-bit)" -> the plain name.
        static string PlainName(string s)
        {
            s = Regex.Replace(s ?? "", @"\s*[\(\[][^\)\]]*[\)\]]", "");
            s = Regex.Replace(s, @"\s+(-\s*)?(version\s*|ver\.?\s*|v)?\d+(\.\d+)+\S*\s*$", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+(x64|x86|64-bit|32-bit)\s*$", "", RegexOptions.IgnoreCase);
            return Squash(s);
        }

        static int Score(Entry e, string name, List<string> targets)
        {
            if (string.Equals(e.DisplayName, name, StringComparison.OrdinalIgnoreCase)) return 100;
            string n = Squash(name);
            if (n.Length >= 3 && Squash(e.DisplayName) == n) return 90;
            string icon = IconPath(e.DisplayIcon);
            if (icon != null && targets.Any(t => Same(t, icon))) return 85;
            if (n.Length >= 3 && PlainName(e.DisplayName) == PlainName(name)) return 80;
            foreach (string dir in new[] { Clean(e.InstallLocation), icon == null ? null : SafeDirOf(icon) })
                if (dir != null && IsAppFolder(dir) && targets.Any(t => Under(t, dir))) return 70;
            return 0;
        }

        static string IconPath(string icon)
        {
            if (string.IsNullOrEmpty(icon)) return null;
            string s = Regex.Replace(icon, @",\s*-?\d+\s*$", "").Trim().Trim('"');
            return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Environment.ExpandEnvironmentVariables(s) : null;
        }

        // ---------- commands ----------

        static string MsiCode(Entry e)
        {
            bool msiCmd = (e.UninstallString ?? "").IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!e.Msi && !msiCmd) return null;
            var m = Regex.Match(msiCmd ? e.UninstallString : e.Key, @"\{[0-9A-Fa-f\-]{36}\}");
            if (!m.Success) m = Regex.Match(e.Key, @"^\{[0-9A-Fa-f\-]{36}\}$");
            return m.Success && MsiInstalled(m.Value) ? m.Value : null;
        }

        static bool Runnable(Entry e)
        {
            if (MsiCode(e) != null) return true;
            if (e.Msi) return false;
            return CommandWorks(e.UninstallString) || CommandWorks(e.QuietString);
        }

        // True only when the entry cannot run at all: the one case where it may be deleted.
        public static bool IsDead(Entry e)
        {
            if (Runnable(e)) return false;
            foreach (string c in new[] { e.UninstallString, e.QuietString })
            {
                string exe, args;
                if (string.IsNullOrWhiteSpace(c)) continue;
                ParseCommand(c, out exe, out args);
                if (exe != null && File.Exists(exe) && !IsShell(exe) && !Path.GetFileName(exe).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        static bool CommandWorks(string cmd)
        {
            if (string.IsNullOrWhiteSpace(cmd)) return false;
            string exe, args;
            ParseCommand(cmd, out exe, out args);
            if (exe == null || !File.Exists(exe) || IsShell(exe)) return false;
            // msiexec lines are only good through MsiCode (the product must be installed).
            return !Path.GetFileName(exe).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsShell(string exe)
        {
            string n = Path.GetFileName(exe).ToLowerInvariant();
            return n == "cmd.exe" || n == "powershell.exe" || n == "pwsh.exe" || n == "wscript.exe" || n == "cscript.exe" || n == "mshta.exe" ||
                n.EndsWith(".bat") || n.EndsWith(".cmd") || n.EndsWith(".vbs") || n.EndsWith(".ps1") || n.EndsWith(".js");
        }

        // Splits an uninstall string into program and arguments: quoted, unquoted with spaces, or a bare system program name.
        public static void ParseCommand(string cmd, out string exe, out string args)
        {
            exe = null; args = "";
            if (string.IsNullOrWhiteSpace(cmd)) return;
            string c = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (c.StartsWith("\""))
            {
                int q = c.IndexOf('"', 1);
                if (q < 0) { exe = c.Trim('"'); }
                else { exe = c.Substring(1, q - 1); args = c.Substring(q + 1).Trim(); }
            }
            else
            {
                int cut = -1;
                foreach (Match m in Regex.Matches(c, @"\.(exe|com|bat|cmd)(?=\s|,|/|$)", RegexOptions.IgnoreCase))
                {
                    int end = m.Index + m.Length;
                    if (cut < 0) cut = end;
                    if (File.Exists(c.Substring(0, end))) { cut = end; break; }
                }
                if (cut < 0) { int sp = c.IndexOf(' '); cut = sp > 0 ? sp : c.Length; if (File.Exists(c)) cut = c.Length; }
                exe = c.Substring(0, cut); args = c.Substring(cut).Trim();
            }
            if (exe.IndexOf('\\') < 0)
            {
                string file = Path.HasExtension(exe) ? exe : exe + ".exe";
                string sys = Path.Combine(Environment.SystemDirectory, file);
                if (File.Exists(sys)) exe = sys;
            }
        }

        static string FindFolderUninstaller(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;
                foreach (string pat in new[] { "unins???.exe", "uninstall*.exe", "uninst*.exe", "*uninstaller.exe" })
                {
                    string f = Directory.GetFiles(dir, pat).FirstOrDefault();
                    if (f != null) return f;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return null;
        }

        // ---------- Windows Installer ----------

        [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern int MsiQueryProductState(string product);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiEnumProducts(uint index, StringBuilder product);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiGetProductInfo(string product, string property, StringBuilder value, ref uint size);

        static bool MsiInstalled(string code) { int s = MsiQueryProductState(code); return s == 5 || s == 1; } // default or advertised

        static string FindMsiProduct(string name)
        {
            string plain = PlainName(name), squashed = Squash(name);
            if (squashed.Length < 3) return null;
            var code = new StringBuilder(39);
            string loose = null;
            for (uint i = 0; MsiEnumProducts(i, code) == 0; i++)
            {
                var value = new StringBuilder(512); uint size = 512;
                if (MsiGetProductInfo(code.ToString(), "InstalledProductName", value, ref size) != 0) continue;
                if (Squash(value.ToString()) == squashed) return code.ToString();
                if (loose == null && PlainName(value.ToString()) == plain) loose = code.ToString();
            }
            return loose;
        }

        // ---------- Store / MSIX ----------

        public static string StoreFamily(string appId)
        {
            int bang = (appId ?? "").IndexOf('!');
            if (bang <= 0) return null;
            string family = appId.Substring(0, bang);
            return Regex.IsMatch(family, @"^[A-Za-z0-9.\-]+_[a-z0-9]{13}$") ? family : null;
        }

        static List<Windows.ApplicationModel.Package> Packages(string family)
        {
            var pm = new Windows.Management.Deployment.PackageManager();
            return pm.FindPackagesForUser(string.Empty, family).ToList();
        }

        static bool AnalyzeStore(Plan p, string family)
        {
            try
            {
                var found = Packages(family);
                if (found.Count == 0) return false;
                foreach (var pkg in found)
                {
                    bool system = pkg.IsFramework;
                    try { system |= pkg.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System; } catch { }
                    if (system)
                    {
                        p.Kind = Kind.Protected; p.Reason = p.Name + " is a built-in part of Windows and can't be uninstalled.";
                        return true;
                    }
                    p.Packages.Add(pkg.Id.FullName);
                }
                p.Kind = Kind.Store;
                if (family.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(family, @"Store|Runtime|Framework|Installer|SecHealth|Windows\.", RegexOptions.IgnoreCase))
                    p.Warning = p.Name + " is a Microsoft system app. Windows features may stop working without it.";
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                p.Kind = Kind.NotFound; p.Reason = "Windows did not let MacDock read this Store app: " + ex.Message;
            }
            return true;
        }

        static Result RemovePackages(Plan p)
        {
            var pm = new Windows.Management.Deployment.PackageManager();
            foreach (string full in p.Packages)
            {
                var op = pm.RemovePackageAsync(full);
                var clock = Stopwatch.StartNew();
                while (op.Status == Windows.Foundation.AsyncStatus.Started && clock.Elapsed.TotalMinutes < 10) Thread.Sleep(200);
                if (op.Status == Windows.Foundation.AsyncStatus.Completed) continue;
                if (op.Status == Windows.Foundation.AsyncStatus.Started) return Fail("Windows is still removing it. Check Installed apps in a few minutes.");
                string why = null;
                try { why = op.GetResults().ErrorText; } catch (Exception ex) { why = ex.Message; }
                if (string.IsNullOrWhiteSpace(why) && op.ErrorCode != null) why = op.ErrorCode.Message;
                return Fail("Windows could not remove the package. " + why);
            }
            string family = StoreFamily(p.AppId);
            return Packages(family).Count == 0 ? new Result { Ok = true, Message = p.Name + " was removed." } : Fail("The package is still installed.");
        }

        // ---------- running an uninstaller ----------

        static Result Fail(string why) { return new Result { Message = why }; }

        public static Result Run(Plan p)
        {
            try
            {
                if (p.Kind == Kind.Store) return RemovePackages(p);
                return RunProgram(p);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return Fail(ex.NativeErrorCode == 1223 ? "The administrator prompt was declined, so nothing was removed." : "The uninstaller could not start: " + ex.Message);
            }
            catch (Exception ex) { Program.Log(ex); return Fail(ex.Message); }
        }

        static bool StillInstalled(Plan p)
        {
            if (p.Kind == Kind.Msi) return MsiInstalled(p.ProductCode);
            if (p.Entry != null && Runnable0(p)) return EntryExists(p.Entry);
            return p.Target != null ? File.Exists(p.Target) : File.Exists(p.Exe);
        }

        // False when the command came from the install folder because the entry itself was broken.
        static bool Runnable0(Plan p) { return CommandWorks(p.Entry.UninstallString) || CommandWorks(p.Entry.QuietString); }

        static Result RunProgram(Plan p)
        {
            Program.Log("UNINSTALL run " + p.Name + ": " + p.Exe + " " + p.Args);
            var psi = new ProcessStartInfo(p.Exe, p.Args ?? "") { UseShellExecute = true };
            string dir = SafeDirOf(p.Exe);
            if (dir != null) psi.WorkingDirectory = Environment.SystemDirectory; // never hold the app folder open
            Process started;
            try { started = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode != 740) throw;
                psi.Verb = "runas"; // needs administrator rights: the normal UAC prompt
                started = Process.Start(psi);
            }

            int exit = 0;
            try
            {
                // Many uninstallers hand over to a copy of themselves and exit at once, so follow the whole process tree.
                var tree = new HashSet<int>();
                int startedPid = 0;
                long startedCreate = 0;
                if (started != null)
                {
                    try { startedPid = started.Id; } catch { }
                    if (startedPid > 0)
                    {
                        tree.Add(startedPid);
                        startedCreate = ProcessCreateTime(startedPid);
                    }
                }
                var clock = Stopwatch.StartNew();
                var idle = new Stopwatch();
                while (clock.Elapsed.TotalMinutes < 30)
                {
                    bool treeAlive = Grow(tree);
                    bool alive = treeAlive || (started != null && !HasExited(started, startedPid, startedCreate, treeAlive, ref exit));
                    if (!alive) { if (!idle.IsRunning) idle.Start(); } else idle.Reset();
                    if (!StillInstalled(p) && (!alive || clock.Elapsed.TotalSeconds > 5)) break;
                    if (idle.IsRunning && idle.Elapsed.TotalSeconds > 8) break;
                    Thread.Sleep(300);
                }
                if (started != null && exit == 0)
                {
                    int finalExit = 0;
                    if (HasExited(started, startedPid, startedCreate, false, ref finalExit)) exit = finalExit;
                }
            }
            finally
            {
                if (started != null) started.Dispose();
            }

            if (!StillInstalled(p))
            {
                bool reboot = exit == 3010 || exit == 1641;
                return new Result { Ok = true, Reboot = reboot, Message = p.Name + " was uninstalled." + (reboot ? " Restart Windows to finish." : "") };
            }
            if (p.Kind == Kind.Msi && (exit == 3010 || exit == 1641)) return new Result { Ok = true, Reboot = true, Message = p.Name + " will be removed after you restart Windows." };
            if (exit == 1602 || exit == 1223) return Fail("The uninstall was cancelled.");
            if (exit == 1618) return Fail("Another installation is running. Finish it, then retry.");
            if (exit != 0) return Fail("The uninstaller exited with code " + exit + " and " + p.Name + " is still installed.");
            return Fail("The uninstaller closed, but " + p.Name + " is still installed (it may have been cancelled).");
        }

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint SYNCHRONIZE = 0x00100000;
        const uint STILL_ACTIVE = 259;
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
        [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out long create, out long exit, out long kernel, out long user);

        static long ProcessCreateTime(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                long c, e, k, u;
                return GetProcessTimes(h, out c, out e, out k, out u) ? c : 0;
            }
            finally { CloseHandle(h); }
        }

        // Works across elevation boundaries (runas) without mistaking Access Denied for a live process.
        static bool HasExited(Process p, int pid, long createTime, bool inSnapshot, ref int exitCode)
        {
            try
            {
                if (!p.HasExited) return false;
                try { exitCode = p.ExitCode; } catch { }
                return true;
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }

            if (pid <= 0) return true;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, pid);
            bool canWait = h != IntPtr.Zero;
            if (!canWait) h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    if (createTime != 0)
                    {
                        long ct, et, kt, ut;
                        if (GetProcessTimes(h, out ct, out et, out kt, out ut) && ct != createTime) return true;
                    }
                    uint code;
                    if (canWait)
                    {
                        uint w = WaitForSingleObject(h, 0);
                        if (w == 0)
                        {
                            if (GetExitCodeProcess(h, out code) && code != STILL_ACTIVE) exitCode = (int)code;
                            return true;
                        }
                        if (w == 258) return false; // WAIT_TIMEOUT: still running
                    }
                    if (GetExitCodeProcess(h, out code))
                    {
                        if (code != STILL_ACTIVE) { exitCode = (int)code; return true; }
                        return !inSnapshot;
                    }
                    return !inSnapshot;
                }
                finally { CloseHandle(h); }
            }

            int err = Marshal.GetLastWin32Error();
            if (err == 87) return true; // ERROR_INVALID_PARAMETER: process no longer exists
            try
            {
                using (Process probe = Process.GetProcessById(pid))
                    return !inSnapshot;
            }
            catch (ArgumentException) { return true; }
            catch { return !inSnapshot; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCENTRY { public uint dwSize, cntUsage, th32ProcessID; public IntPtr heap; public uint module, cntThreads, th32ParentProcessID; public int pri; public uint flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string exe; }
        [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint f, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCENTRY e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCENTRY e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // Adds the children of processes already in the tree; true while any of them is alive.
        static bool Grow(HashSet<int> tree)
        {
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == (IntPtr)(-1)) return false;
            var all = new List<KeyValuePair<int, int>>();
            try
            {
                var e = new PROCENTRY { dwSize = (uint)Marshal.SizeOf(typeof(PROCENTRY)) };
                for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e)) all.Add(new KeyValuePair<int, int>((int)e.th32ProcessID, (int)e.th32ParentProcessID));
            }
            finally { CloseHandle(snap); }
            for (bool added = true; added; )
            {
                added = false;
                foreach (var x in all) if (tree.Contains(x.Value) && tree.Add(x.Key)) added = true;
            }
            return all.Any(x => tree.Contains(x.Key));
        }

        // ---------- shortcuts and folders ----------

        static IEnumerable<string> ShortcutRoots()
        {
            return new[] { Env(Environment.SpecialFolder.Programs), Env(Environment.SpecialFolder.CommonPrograms), Env(Environment.SpecialFolder.StartMenu),
                Env(Environment.SpecialFolder.CommonStartMenu), Env(Environment.SpecialFolder.DesktopDirectory), Env(Environment.SpecialFolder.CommonDesktopDirectory) }
                .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));
        }

        // Start Menu and desktop shortcuts with this name: path -> target (a file path, a URL, or "").
        static List<KeyValuePair<string, string>> FindShortcuts(string name, Dictionary<string, string> arguments)
        {
            var list = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            foreach (string root in ShortcutRoots())
            {
                bool desktop = root.EndsWith("Desktop", StringComparison.OrdinalIgnoreCase);
                var files = new List<string>();
                Walk(root, files, desktop ? 0 : 4);
                foreach (string f in files)
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".lnk" && ext != ".url" && ext != ".appref-ms") continue;
                    if (!string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase) || !seen.Add(f)) continue;
                    string target = "";
                    try
                    {
                        if (ext == ".url") target = (File.ReadAllLines(f).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) ?? "URL=").Substring(4).Trim();
                        else if (ext == ".lnk")
                        {
                            object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { f });
                            target = Environment.ExpandEnvironmentVariables(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string ?? "");
                            arguments[f] = Environment.ExpandEnvironmentVariables(sc.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null) as string ?? "").Trim();
                        }
                    }
                    catch (Exception ex) { Program.Log(ex); }
                    list.Add(new KeyValuePair<string, string>(f, target));
                }
            }
            return list;
        }

        static void Walk(string dir, List<string> files, int depth)
        {
            try
            {
                files.AddRange(Directory.GetFiles(dir));
                if (depth > 0) foreach (string d in Directory.GetDirectories(dir)) Walk(d, files, depth - 1);
            }
            catch { }
        }

        public static bool IsShortcutFile(string f)
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            return (ext == ".lnk" || ext == ".url" || ext == ".appref-ms") && ShortcutRoots().Any(r => Under(Path.GetFullPath(f), r));
        }

        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        // AppsFolder ids of desktop programs look like "{known folder guid}\App\app.exe", or are a plain path.
        static string ExpandKnownFolder(string id)
        {
            var m = Regex.Match(id ?? "", @"^(\{[0-9A-Fa-f\-]{36}\})\\(.+)$");
            if (!m.Success) return id != null && id.Length > 3 && id[1] == ':' && id[2] == '\\' ? id : null;
            Guid g = new Guid(m.Groups[1].Value); IntPtr ptr;
            if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out ptr) != 0) return null;
            try { return Path.Combine(Marshal.PtrToStringUni(ptr), m.Groups[2].Value); }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }

        static string Env(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }
        static string Clean(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string d = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'));
            return d.Length > 3 ? d.TrimEnd('\\') : null;
        }
        static string SafeDirOf(string file) { try { return Path.GetDirectoryName(file); } catch { return null; } }
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        public static bool Under(string path, string dir)
        {
            return !string.IsNullOrEmpty(dir) && path != null && path.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        // Windows-folder programs that only host something else (a shortcut to them says nothing about the app).
        static bool IsHostExe(string t)
        {
            string n = Path.GetFileName(t).ToLowerInvariant();
            return n == "msiexec.exe" || t.IndexOf(@"\Windows\Installer\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static readonly HashSet<string> SharedOrGenericFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "microsoft", "google", "adobe", "commonfiles", "windows", "users", "programfiles", "programfilesx86", "programdata",
            "appdata", "local", "locallow", "roaming", "programs", "desktop", "documents", "downloads", "pictures", "photos",
            "music", "videos", "movies", "media", "onedrive", "dropbox", "googledrive", "icloud", "temp", "tmp", "cache", "logs",
            "bin", "sbin", "lib", "src", "source", "sources", "code", "coding", "dev", "develop", "devlop", "development",
            "project", "projects", "workspace", "workspaces", "repo", "repos", "git", "github", "gitlab", "backup", "backups",
            "bak", "archive", "archives", "data", "work", "tools", "apps", "portable", "portableapps", "software", "games",
            "shared", "public", "private", "personal", "common", "system", "system32", "syswow64", "drivers", "recovery",
            "windowsapps", "nodemodules", "packages", "vendor", "dist", "build", "out", "output", "release", "debug", "artifacts"
        };

        static readonly HashSet<string> RootChildProtectedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "project", "projects", "backup", "backups", "bak", "workspace", "workspaces", "source", "sources", "src",
            "repo", "repos", "git", "github", "gitlab", "dev", "develop", "devlop", "development", "code", "coding",
            "archive", "archives", "data", "work", "workflow", "workflows", "personal", "private", "documents", "downloads",
            "desktop", "photos", "pictures", "videos", "music", "media", "software", "programs", "portable", "portableapps",
            "tools", "apps", "games", "steam", "steamlibrary", "sync", "cloud", "onedrive", "dropbox", "drive",
            "docker", "vm", "vms", "sdk", "sdks", "models", "datasets", "users", "windows", "programdata", "temp", "tmp"
        };

        static readonly HashSet<string> GenericAppTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "app", "apps", "bin", "run", "main", "start", "tool", "tools", "dev", "src", "test", "data", "work", "doc", "docs",
            "file", "files", "setup", "install", "client", "server", "launcher", "portable", "program", "programs", "software",
            "project", "projects", "backup", "backups", "temp", "tmp", "download", "downloads", "game", "games", "media",
            "video", "music", "photo", "photos", "image", "images", "code", "repo", "repos", "workspace", "release", "debug",
            "build", "dist", "out", "output", "bin64", "bin32", "win64", "win32", "x64", "x86", "pro", "new", "win", "all",
            "one", "web", "net", "sys", "old", "bak", "log", "set", "get", "zip", "exe"
        };

        static readonly string[] FixedDriveTopFolders =
        {
            "Users", "Program Files", "Program Files (x86)", "ProgramData", "Windows", "Recovery", "PerfLogs",
            "Tools", "Apps", "Portable", "PortableApps", "Software", "Programs", "Games", "Steam", "SteamLibrary",
            "Data", "Work", "Workspace", "Workspaces", "Dev", "Develop", "Devlop", "Development", "Project", "Projects",
            "Src", "Source", "Sources", "Code", "Coding", "Repo", "Repos", "Git", "GitHub", "GitLab",
            "Backup", "Backups", "Archive", "Archives", "Documents", "Downloads", "Desktop", "Pictures", "Photos",
            "Videos", "Music", "Media", "Temp", "Tmp", "OneDrive", "Dropbox", "GoogleDrive"
        };

        static readonly HashSet<string> ProjectDirMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", ".hg", ".bzr", "node_modules", ".vs", ".idea", ".vscode"
        };

        static readonly HashSet<string> ProjectRootFileMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".gitignore", ".gitattributes", ".editorconfig", "cargo.toml", "go.mod", "pom.xml",
            "build.gradle", "build.gradle.kts", "cmakelists.txt", "makefile", "pyproject.toml", "setup.py",
            "composer.json", "gemfile", "dockerfile", "docker-compose.yml", "docker-compose.yaml", "tsconfig.json"
        };

        static readonly HashSet<string> ProjectRootExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".sln", ".csproj", ".vbproj", ".fsproj", ".vcxproj"
        };

        // Folders shared by many programs or holding the user's own files.
        static List<string> BroadFolders()
        {
            string profile = Env(Environment.SpecialFolder.UserProfile), local = Env(Environment.SpecialFolder.LocalApplicationData);
            var l = new List<string> {
                Env(Environment.SpecialFolder.Windows), Env(Environment.SpecialFolder.ProgramFiles), Env(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetEnvironmentVariable("ProgramW6432"), Env(Environment.SpecialFolder.CommonProgramFiles), Env(Environment.SpecialFolder.CommonProgramFilesX86),
                Env(Environment.SpecialFolder.CommonApplicationData), profile, Env(Environment.SpecialFolder.DesktopDirectory), Env(Environment.SpecialFolder.MyDocuments),
                Env(Environment.SpecialFolder.MyPictures), Env(Environment.SpecialFolder.MyMusic), Env(Environment.SpecialFolder.MyVideos),
                Env(Environment.SpecialFolder.ApplicationData), local, Path.Combine(local, "Programs"), Path.Combine(local, "Temp"),
                Path.Combine(profile, "AppData"), Path.Combine(profile, "AppData\\LocalLow"), Path.Combine(profile, "Downloads"), Path.Combine(profile, "OneDrive"),
                Environment.GetEnvironmentVariable("PUBLIC"), Path.GetDirectoryName(profile),
                SafeDirOf(System.Windows.Forms.Application.ExecutablePath) };
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    if (di.DriveType != DriveType.Fixed) continue;
                    string root = di.Name;
                    foreach (string sub in FixedDriveTopFolders) l.Add(Path.Combine(root, sub));
                }
            }
            catch { }
            return l.Where(d => !string.IsNullOrEmpty(d)).Select(d => d.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // A folder that could belong to one program (used to match entries and to look for an uninstaller).
        static bool IsAppFolder(string dir)
        {
            string d = dir.TrimEnd('\\');
            return d.Length > 3 && !Under(d + "\\x", Env(Environment.SpecialFolder.Windows)) && !BroadFolders().Any(b => Same(b, d));
        }

        static bool IsProtectedDriveRootChild(string dir)
        {
            string parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent.Length > 3) return false;
            string raw = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(raw)) return true;
            if (SharedOrGenericFolders.Contains(Squash(raw))) return true;
            foreach (Match m in Regex.Matches(raw, "[A-Za-z0-9]+"))
            {
                if (RootChildProtectedTokens.Contains(m.Value)) return true;
            }
            return false;
        }

        static bool HasDirectProjectSignature(string dir)
        {
            try
            {
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (ProjectDirMarkers.Contains(name)) return true;
                }
                foreach (string file in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (ProjectRootFileMarkers.Contains(name) || string.Equals(name, "package.json", StringComparison.OrdinalIgnoreCase)) return true;
                    string ext = Path.GetExtension(name);
                    if (ProjectRootExtensions.Contains(ext)) return true;
                }
            }
            catch { return true; }
            return false;
        }

        // Inspects the folder and its descendants for reparse points (symlinks/junctions) and project/source markers.
        static string InspectFolderSafety(string rootDir)
        {
            const int MaxDepth = 16;
            const int MaxEntries = 20000;
            if ((File.GetAttributes(rootDir) & FileAttributes.ReparsePoint) != 0) return "it is a link to another folder";

            var stack = new Stack<KeyValuePair<string, int>>();
            stack.Push(new KeyValuePair<string, int>(rootDir, 0));
            int seen = 0;
            int projectSubdirs = 0;
            bool rootHasPackageJson = false;
            bool rootHasSrcOrLock = false;

            while (stack.Count > 0)
            {
                KeyValuePair<string, int> cur = stack.Pop();
                string dir = cur.Key;
                int depth = cur.Value;

                string[] files;
                string[] dirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    dirs = Directory.GetDirectories(dir);
                }
                catch (UnauthorizedAccessException) { return "some subfolders could not be inspected safely"; }
                catch (System.Security.SecurityException) { return "some subfolders could not be inspected safely"; }

                foreach (string f in files)
                {
                    if (++seen > MaxEntries) return "it contains too many files to recycle safely";
                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) return "it contains a symbolic link or junction";
                    if (depth == 0)
                    {
                        string fname = Path.GetFileName(f);
                        string ext = Path.GetExtension(fname);
                        if (ProjectRootFileMarkers.Contains(fname) || ProjectRootExtensions.Contains(ext))
                            return "it looks like a source code or project folder";
                        if (string.Equals(fname, "package.json", StringComparison.OrdinalIgnoreCase)) rootHasPackageJson = true;
                        else if (string.Equals(fname, "package-lock.json", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(fname, "yarn.lock", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(fname, "pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase)) rootHasSrcOrLock = true;
                    }
                    else if (depth <= 2)
                    {
                        string fname = Path.GetFileName(f);
                        if (string.Equals(fname, ".git", StringComparison.OrdinalIgnoreCase))
                            return "it looks like a source code or project folder";
                    }
                }

                foreach (string sub in dirs)
                {
                    if (++seen > MaxEntries) return "it contains too many files to recycle safely";
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) return "it contains a symbolic link or junction";
                    string dname = Path.GetFileName(sub);
                    if (depth <= 2 && ProjectDirMarkers.Contains(dname))
                        return "it looks like a source code or project folder";
                    if (depth == 0)
                    {
                        if (string.Equals(dname, "src", StringComparison.OrdinalIgnoreCase)) rootHasSrcOrLock = true;
                        if (HasDirectProjectSignature(sub) && ++projectSubdirs >= 2)
                            return "it contains multiple project folders";
                    }
                    if (depth + 1 > MaxDepth) return "it is too deeply nested to verify safely";
                    stack.Push(new KeyValuePair<string, int>(sub, depth + 1));
                }

                if (depth == 0 && rootHasPackageJson && rootHasSrcOrLock)
                    return "it looks like a source code or project folder";
            }
            return null;
        }

        // Why this folder must not be recycled, or null when it may be.
        public static string FolderRefusal(string dir)
        {
            try
            {
                string d = Path.GetFullPath(dir).TrimEnd('\\');
                if (!Directory.Exists(d)) return "the folder does not exist";
                if (d.Length <= 3 || new DriveInfo(Path.GetPathRoot(d)).DriveType != DriveType.Fixed) return "it is not a folder on a local disk";
                if (!IsAppFolder(d)) return "it is a shared or system folder";
                if (BroadFolders().Any(b => Under(b, d))) return "it contains system or personal folders";
                if (d.IndexOf(@"\WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) return "it is a Store app folder";
                string leaf = Squash(Path.GetFileName(d));
                if (SharedOrGenericFolders.Contains(leaf)) return "it is shared by several programs";
                if (IsProtectedDriveRootChild(d)) return "it is a top-level user, data, or project folder";
                string safety = InspectFolderSafety(d);
                if (safety != null) return safety;
                string parent = Path.GetDirectoryName(d);
                var programFiles = new[] { Env(Environment.SpecialFolder.ProgramFiles), Env(Environment.SpecialFolder.ProgramFilesX86), Environment.GetEnvironmentVariable("ProgramW6432") };
                if (programFiles.Any(f => Under(d, f)) && !programFiles.Any(f => Same(f, parent))) return "it is part of a larger program folder";
                foreach (Entry e in ReadEntries())
                {
                    string loc = Clean(e.InstallLocation);
                    if (loc != null && (Same(loc, d) || Under(loc, d)) && !IsDead(e)) return "another installed program (" + e.DisplayName + ") lives in it";
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        static bool StartsWithBoundary(string text, string prefix)
        {
            if (text.Length <= prefix.Length || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            char next = text[prefix.Length];
            return next == ' ' || next == '-' || next == '_' || next == '.' || next == '(' || next == '[';
        }

        // The folder is named after the app or its program, so it is not just a place the program was dropped into.
        static bool FolderBelongsTo(string dir, string name, string target)
        {
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(target)) return false;
            string fullDir;
            string fullTarget;
            try { fullDir = Path.GetFullPath(dir).TrimEnd('\\'); fullTarget = Path.GetFullPath(target); }
            catch { return false; }
            if (!Same(SafeDirOf(fullTarget), fullDir) && !Under(fullTarget, fullDir)) return false;

            string rawLeaf = (Path.GetFileName(fullDir) ?? "").Trim();
            string leafSquashed = Squash(rawLeaf);
            string leafPlain = PlainName(rawLeaf);
            if (rawLeaf.Length == 0 || leafSquashed.Length < 3 || SharedOrGenericFolders.Contains(leafSquashed)) return false;

            string[] candidates = new[] { name, Path.GetFileNameWithoutExtension(fullTarget) };
            foreach (string rawCand in candidates)
            {
                string cand = (rawCand ?? "").Trim();
                string sq = Squash(cand);
                if (cand.Length < 3 || sq.Length < 3 || GenericAppTokens.Contains(sq)) continue;
                if (string.Equals(rawLeaf, cand, StringComparison.OrdinalIgnoreCase)) return true;
                if (leafSquashed == sq) return true;
                string candPlain = PlainName(cand);
                if (candPlain.Length >= 3 && !GenericAppTokens.Contains(candPlain) && leafPlain == candPlain) return true;
                if (StartsWithBoundary(rawLeaf, cand)) return true;
            }
            return false;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        public static string RunningFrom(string dir)
        {
            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    IntPtr h = OpenProcess(0x1000, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    var sb = new StringBuilder(1024); int size = sb.Capacity;
                    bool ok = QueryFullProcessImageName(h, 0, sb, ref size);
                    CloseHandle(h);
                    if (ok && Under(sb.ToString(), dir)) return p.ProcessName;
                }
            }
            return null;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FileOp { public IntPtr hwnd; public uint func; public string from; public string to; public ushort flags; [MarshalAs(UnmanagedType.Bool)] public bool aborted; public IntPtr mappings; public string title; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOp op);

        // To the Recycle Bin without prompts; Windows still asks if it could only delete for good.
        public static bool Recycle(string path)
        {
            var op = new FileOp { func = 3, from = path + "\0\0", flags = 0x40 | 0x10 | 0x4 | 0x400 | 0x4000 };
            return SHFileOperationW(ref op) == 0 && !op.aborted && !File.Exists(path) && !Directory.Exists(path);
        }

        // Removes the Start Menu folder a removed shortcut leaves empty.
        public static void PruneEmpty(string shortcut)
        {
            try
            {
                string dir = Path.GetDirectoryName(shortcut);
                if (ShortcutRoots().Any(r => Same(r.TrimEnd('\\'), dir)) || !ShortcutRoots().Any(r => Under(dir, r))) return;
                if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir);
            }
            catch { }
        }
    }
}
