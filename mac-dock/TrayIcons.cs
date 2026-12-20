// Windows notification-area (system tray) icons in the menu bar.
//
// On Windows 11, hidden tray icons are read silently from HKCU\Control Panel\NotifyIconSettings (matched against
// running processes, with native transparent PNG IconSnapshot / executable icons) plus UI Automation on Shell_TrayWnd,
// so refreshing Background Apps never opens or flashes Windows' hidden overflow flyout (Win+B). Falls back to the
// flyout only on older Windows builds without NotifyIconSettings, or when forwarding a right-click to a native menu.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32;

namespace MacDock
{
    sealed class TrayItem
    {
        public string Key;      // stable id saved in config (first words of the tooltip, lower case)
        public string Title;    // readable name
        public bool Hidden;     // lives in the overflow flyout
        public Bitmap Icon;
        public string ExePath;  // resolved executable path (optional, for instant window focus without opening flyout)
    }

    static class TrayIcons
    {
        [DllImport("user32")] static extern void keybd_event(byte v, byte s, uint f, UIntPtr e);
        [DllImport("user32")] static extern void mouse_event(uint f, int dx, int dy, uint d, UIntPtr e);
        [DllImport("user32")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32")] static extern bool GetCursorPos(out Pt p);
        [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32")] static extern bool ShowWindow(IntPtr h, int cmd);
        [StructLayout(LayoutKind.Sequential)] struct Pt { public int X, Y; }

        static readonly object gate = new object();
        static readonly object busy = new object();
        static List<TrayItem> cache;
        static int version = 1;
        static volatile bool scanning;
        static long scanEndedTicks;
        static DateTime lastScanUtc = DateTime.MinValue;
        static string Dir { get { return Path.Combine(AppPaths.DataDir, "tray"); } }
        static string Marker { get { return Path.Combine(Dir, "v4-full"); } }
        static string IndexFile { get { return Path.Combine(Dir, "index.txt"); } }

        public static int Version { get { return version; } }
        public static bool Scanning { get { return scanning; } }
        public static bool SuppressEscape { get { return scanning || (DateTime.UtcNow.Ticks - Interlocked.Read(ref scanEndedTicks)) < TimeSpan.TicksPerMillisecond * 450; } }
        public static bool NeedsUpgrade { get { return !File.Exists(Marker); } }
        public static bool ShouldAutoRefresh { get { return !scanning && (Cached.Count == 0 || NeedsUpgrade || (DateTime.UtcNow - lastScanUtc).TotalSeconds >= 8); } }
        static void Bump() { Interlocked.Increment(ref version); }

        static bool? silentScanSupported;
        static string lastSignature = "";
        static MenuPopup activeMenu;

        // True on Windows 11 where HKCU\Control Panel\NotifyIconSettings lets us refresh without opening the overflow flyout.
        public static bool CanSilentScan
        {
            get
            {
                if (!silentScanSupported.HasValue)
                {
                    try
                    {
                        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                            silentScanSupported = k != null;
                    }
                    catch { silentScanSupported = false; }
                }
                return silentScanSupported.Value;
            }
        }

        // Called periodically by TopBar so pinned tray apps appear/disappear in the status bar automatically
        // without needing to click the chevron first. Only runs silently on Windows 11.
        public static void AutoRefreshIfNeeded()
        {
            if (scanning || !CanSilentScan || Fullscreen.Active || Fullscreen.Exclusive() || PcGame.Quiet) return;
            if (!BarOn && !Arrow) return;
            if (lastScanUtc != DateTime.MinValue && (DateTime.UtcNow - lastScanUtc).TotalSeconds < 3.5) return;
            Scan(null);
        }

        // ---------- key / persistence ----------

        static string Clean(string name)
        {
            if (name == null) return "";
            name = name.Replace("\r", "").Split('\n')[0].Trim();
            int i = name.IndexOf(':'); if (i > 0) name = name.Substring(0, i);
            i = name.IndexOf(" - "); if (i > 0) name = name.Substring(0, i);
            var rawWords = name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var words = rawWords.Where(w => !w.Any(char.IsDigit)).Take(2).ToArray();
            if (words.Length == 0) words = rawWords.Take(2).ToArray();
            return string.Join(" ", words).Trim();
        }

        static string Key(string clean) { return clean.ToLowerInvariant(); }
        static string FileFor(string key) { return Path.Combine(Dir, new string(key.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()) + ".png"); }

        public static List<TrayItem> Cached
        {
            get
            {
                lock (gate)
                {
                    if (cache == null) cache = LoadIndex();
                    return cache;
                }
            }
        }

        static List<TrayItem> LoadIndex()
        {
            var list = new List<TrayItem>();
            try
            {
                if (!File.Exists(IndexFile)) return list;
                foreach (string line in File.ReadAllLines(IndexFile))
                {
                    string[] p = line.Split('|');
                    if (p.Length < 3 || p[0].Length == 0) continue;
                    Bitmap bmp = null;
                    try
                    {
                        string f = FileFor(p[0]);
                        if (File.Exists(f)) using (var raw = new Bitmap(f)) bmp = new Bitmap(raw);
                    }
                    catch { }
                    list.Add(new TrayItem { Key = p[0], Title = p[1], Hidden = p[2] == "1", Icon = bmp, ExePath = p.Length >= 4 ? p[3] : null });
                }
            }
            catch { }
            return list;
        }

        // ---------- selection (config: @tray-bar on/off, @tray-icons key|key|...) ----------

        public static bool Arrow { get { return SetCfg.GetBool("tray-arrow", true); } set { SetCfg.SetBool("tray-arrow", value); Bump(); } }

        static bool? collapsible, collapsed;
        static DateTime cfgAt = DateTime.MinValue;
        static void Fresh() { if ((DateTime.UtcNow - cfgAt).TotalMilliseconds > 1000) { collapsible = null; collapsed = null; cfgAt = DateTime.UtcNow; } }
        public static bool Collapsible
        {
            get { Fresh(); if (collapsible == null) collapsible = SetCfg.GetBool("tray-collapsible", false); return collapsible.Value; }
            set { collapsible = value; SetCfg.SetBool("tray-collapsible", value); Bump(); }
        }
        public static bool Collapsed
        {
            get { Fresh(); if (collapsed == null) collapsed = SetCfg.GetBool("tray-collapsed", true); return collapsed.Value; }
            set { collapsed = value; SetCfg.SetBool("tray-collapsed", value); Bump(); }
        }

        public static bool BarOn        {
            get { return SetCfg.GetBool("tray-bar", false); }
            set
            {
                SetCfg.SetBool("tray-bar", value);
                Bump();
                if (value && Cached.Count == 0) Scan(null);
            }
        }

        public static HashSet<string> Selected()
        {
            var set = new HashSet<string>();
            string v = SetCfg.Get("tray-icons");
            if (!string.IsNullOrEmpty(v)) foreach (string k in v.Split('|')) if (k.Trim().Length > 0) set.Add(k.Trim());
            return set;
        }

        public static bool IsPinned(string key) { return !string.IsNullOrEmpty(key) && Selected().Contains(key); }

        public static void SetSelected(string key, bool on)
        {
            var set = Selected();
            if (on) set.Add(key); else set.Remove(key);
            SetCfg.Set("tray-icons", set.Count == 0 ? null : string.Join("|", set), false);
            if (on && !BarOn) SetCfg.SetBool("tray-bar", true);
            Bump();
        }

        public static bool ToggleSelected(string key)
        {
            bool next = !IsPinned(key);
            SetSelected(key, next);
            return next;
        }

        // Opens Windows' own overflow flyout (Win+B, Enter) as a fallback when needed.
        public static void OpenNativeOverflow()
        {
            WinUtil.Combo(WinUtil.VK_LWIN, (byte)'B');
            System.Threading.Tasks.Task.Delay(220).ContinueWith(t => WinUtil.Combo(0x0D));
        }

        // ---------- UI Automation helpers ----------

        static void Press(byte k) { keybd_event(k, 0, 0, UIntPtr.Zero); keybd_event(k, 0, 2, UIntPtr.Zero); }

        static AutomationElement Top(string cls)
        {
            try
            {
                IntPtr h = FindWindow(cls, null);
                if (h != IntPtr.Zero) return AutomationElement.FromHandle(h);
            }
            catch { }
            try { return AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, cls)); }
            catch { return null; }
        }

        static bool IsSystemTrayBuiltin(AutomationElement e)
        {
            try
            {
                string aid = (e.Current.AutomationId ?? "").ToLowerInvariant();
                if (aid == "notifyitemicon") return false; // third-party / app tray icon
                if (aid.Contains("chevron") || aid.Contains("clock") || aid.Contains("controlcenter") || aid.Contains("actioncenter")
                    || aid.Contains("language") || aid.Contains("input") || aid.Contains("pen") || aid.Contains("touchkeyboard")
                    || aid.Contains("virtualtouchpad") || aid.Contains("showdesktop") || aid.Contains("notification"))
                    return true;
                string nm = (e.Current.Name ?? "").Trim().ToLowerInvariant();
                if (nm.Length == 0) return true;
                if (nm.Contains("show hidden") || nm.Contains("显示隐藏") || nm.Contains("通知区域") || nm.Contains("控制中心")
                    || nm.Contains("系统时钟") || nm.Contains("输入指示器") || nm.Contains("触摸键盘") || nm.Contains("通知中心")
                    || nm.StartsWith("network") || nm.StartsWith("internet") || nm.StartsWith("speakers") || nm.StartsWith("volume")
                    || nm.StartsWith("battery") || nm.StartsWith("网络") || nm.StartsWith("扬声器") || nm.StartsWith("音量") || nm.StartsWith("电池"))
                    return true;
            }
            catch { }
            return false;
        }

        static List<AutomationElement> Buttons(AutomationElement top) { return Buttons(top, false); }

        static List<AutomationElement> Buttons(AutomationElement top, bool filterSystem)
        {
            var list = new List<AutomationElement>();
            if (top == null) return list;
            try
            {
                var seenIds = new HashSet<string>();
                foreach (AutomationElement e in top.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "SystemTray.NormalButton")))
                {
                    if (filterSystem && IsSystemTrayBuiltin(e)) continue;
                    string id = "";
                    try { id = string.Join(",", e.GetRuntimeId()); } catch { }
                    if (id.Length == 0 || seenIds.Add(id)) list.Add(e);
                }
                foreach (AutomationElement e in top.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon")))
                {
                    string id = "";
                    try { id = string.Join(",", e.GetRuntimeId()); } catch { }
                    if (id.Length == 0 || seenIds.Add(id)) list.Add(e);
                }
            }
            catch { }
            return list;
        }

        // Opens the overflow flyout (Win+B, Enter, like clicking the ^) and returns it, or null.
        static AutomationElement OpenFlyout()
        {
            AutomationElement fly = Top("TopLevelWindowForOverflowXamlIsland");
            if (fly != null && Buttons(fly).Count > 0) return fly;
            keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event((byte)'B', 0, 0, UIntPtr.Zero);
            keybd_event((byte)'B', 0, 2, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero);
            Thread.Sleep(220);
            Press(0x0D);
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(80);
                fly = Top("TopLevelWindowForOverflowXamlIsland");
                if (fly != null && Buttons(fly).Count > 0) return fly;
            }
            return null;
        }

        static Bitmap Snapshot(AutomationElement button, AutomationElement host)
        {
            try
            {
                var r = button.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width < 8) return null;
                Point c = Center(button, host);
                float sc = Dpi.Of(new Rectangle(c.X, c.Y, 1, 1)); // capture exactly the icon's physical pixels (16 DIP), centred, no padding
                int size = Math.Max(16, (int)Math.Round(16 * sc)), x = c.X - size / 2, y = c.Y - size / 2;
                var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new Size(size, size));
                return bmp;
            }
            catch { return null; }
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegOpenKeyEx(IntPtr hKey, string subKey, int options, int sam, out IntPtr result);
        [DllImport("advapi32.dll")]
        static extern int RegQueryInfoKey(IntPtr hKey, IntPtr lpClass, IntPtr lpcClass, IntPtr lpReserved,
            IntPtr lpcSubKeys, IntPtr lpcMaxSubKeyLen, IntPtr lpcMaxClassLen, IntPtr lpcValues,
            IntPtr lpcMaxValueNameLen, IntPtr lpcMaxValueLen, IntPtr lpcbSecurityDescriptor, out long lpftLastWriteTime);
        [DllImport("advapi32.dll")]
        static extern int RegCloseKey(IntPtr hKey);
        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);
        [DllImport("kernel32.dll")]
        static extern ulong GetTickCount64();

        static DateTime RegKeyWriteTimeUtc(string subKey)
        {
            IntPtr h;
            if (RegOpenKeyEx(new IntPtr(unchecked((int)0x80000001)), subKey, 0, 0x20019 /*KEY_READ*/, out h) != 0)
                return DateTime.MinValue;
            try
            {
                long ft;
                if (RegQueryInfoKey(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out ft) == 0)
                    return DateTime.FromFileTimeUtc(ft);
            }
            catch { }
            finally { RegCloseKey(h); }
            return DateTime.MinValue;
        }

        // Expands Windows KnownFolder GUID prefixes like "{6D809377-...}\App\foo.exe" used in NotifyIconSettings.
        static string ExpandKnownFolderPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string s = Environment.ExpandEnvironmentVariables(path.Trim());
            if (s.Length > 38 && s[0] == '{')
            {
                int close = s.IndexOf('}');
                if (close > 1)
                {
                    Guid g;
                    if (Guid.TryParse(s.Substring(1, close - 1), out g))
                    {
                        IntPtr ptr;
                        if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
                        {
                            try
                            {
                                string baseDir = Marshal.PtrToStringUni(ptr);
                                string tail = s.Substring(close + 1).TrimStart('\\');
                                return string.IsNullOrEmpty(tail) ? baseDir : Path.Combine(baseDir, tail);
                            }
                            finally { Marshal.FreeCoTaskMem(ptr); }
                        }
                    }
                }
            }
            return s;
        }

        static Bitmap DecodePng(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 16) return null;
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms))
                    return new Bitmap(img);
            }
            catch { return null; }
        }

        static Bitmap ExtractIconFromPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                using (Icon ic = System.Drawing.Icon.ExtractAssociatedIcon(path))
                    return ic == null ? null : ic.ToBitmap();
            }
            catch { return null; }
        }

        static string ReverseAliasName(string procName)
        {
            string pn = Norm(procName);
            if (pn.Length == 0) return null;
            foreach (var kv in KnownAliases)
                foreach (string a in kv.Value)
                    if (string.Equals(Norm(a), pn, StringComparison.OrdinalIgnoreCase)) return kv.Key;
            return null;
        }

        static string FriendlyRegistryTitle(string tooltip, string exePath, string procName)
        {
            string tip = Clean(tooltip);
            if (tip.Length > 0) return tip;
            string alias = ReverseAliasName(procName);
            if (!string.IsNullOrEmpty(alias)) return alias;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exePath);
                    string desc = (vi.FileDescription ?? "").Trim();
                    string prod = (vi.ProductName ?? "").Trim();
                    if (desc.Length > 0 && desc.Length <= 32) { string c = Clean(desc); if (c.Length > 0) return c; }
                    if (prod.Length > 0 && prod.Length <= 32) { string c = Clean(prod); if (c.Length > 0) return c; }
                }
                catch { }
            }
            return Clean(procName);
        }

        static bool IsSystemHostProcess(string procNorm)
        {
            return procNorm == "explorer" || procNorm == "svchost" || procNorm == "applicationframehost"
                || procNorm == "textinputhost" || procNorm == "shellexperiencehost" || procNorm == "startmenuexperiencehost"
                || procNorm == "searchhost" || procNorm == "runtimebroker" || procNorm == "dllhost" || procNorm == "conhost"
                || procNorm == "macdock";
        }

        // Silent Windows 11 scan via HKCU\Control Panel\NotifyIconSettings: never opens or flashes the overflow flyout.
        // Returns true if NotifyIconSettings exists (Windows 11); false on older Windows that require UIA flyout fallback.
        static bool ScanRegistryHidden(HashSet<string> seen, List<Tuple<string, string, bool, Bitmap, string, string>> captured)
        {
            const string RootPath = @"Control Panel\NotifyIconSettings";
            using (RegistryKey root = Registry.CurrentUser.OpenSubKey(RootPath))
            {
                if (root == null) return false;

                // Snapshot currently running user processes once so lookups are O(1).
                var byFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var byFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                uint me = SelfPid;
                try
                {
                    foreach (Process p in Process.GetProcesses())
                    {
                        try
                        {
                            uint pid = (uint)p.Id;
                            if (pid == me) continue;
                            string pn = Norm(p.ProcessName);
                            if (pn.Length == 0 || IsSystemHostProcess(pn)) continue;
                            string exe = DockForm.ProcessPath(pid);
                            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) continue;
                            byFullPath[exe] = exe;
                            string fn = Path.GetFileName(exe);
                            if (!string.IsNullOrEmpty(fn) && !byFileName.ContainsKey(fn)) byFileName[fn] = exe;
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }

                DateTime bootUtc = DateTime.UtcNow.AddMilliseconds(-(double)GetTickCount64());
                var seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using (RegistryKey sub = root.OpenSubKey(subName))
                        {
                            if (sub == null) continue;
                            string rawExe = sub.GetValue("ExecutablePath") as string;
                            if (string.IsNullOrEmpty(rawExe)) continue;

                            string expanded = ExpandKnownFolderPath(rawExe);
                            string runningExe = null;
                            if (!string.IsNullOrEmpty(expanded) && !byFullPath.TryGetValue(expanded, out runningExe))
                            {
                                string fn = Path.GetFileName(expanded);
                                if (!string.IsNullOrEmpty(fn)) byFileName.TryGetValue(fn, out runningExe);
                            }
                            if (string.IsNullOrEmpty(runningExe)) continue;

                            string procName = Path.GetFileNameWithoutExtension(runningExe);
                            string procNorm = Norm(procName);
                            if (IsSystemHostProcess(procNorm)) continue;

                            object promObj = sub.GetValue("IsPromoted") ?? sub.GetValue("isPromoted");
                            int? promoted = promObj is int ? (int?)(int)promObj : null;
                            string tooltip = sub.GetValue("InitialTooltip") as string ?? "";
                            DateTime writeUtc = RegKeyWriteTimeUtc(RootPath + "\\" + subName);
                            bool afterBoot = writeUtc >= bootUtc;

                            // Skip stale historical registrations of apps that are running normally without an active tray icon.
                            if (!afterBoot && tooltip.Trim().Length == 0 && (!promoted.HasValue || promoted.Value != 0)) continue;

                            string title = FriendlyRegistryTitle(tooltip, runningExe, procName);
                            if (title.Length == 0) continue;
                            string key = Key(title);
                            if (seen.Contains(key)) continue;
                            if (!seenExe.Add(runningExe)) continue;
                            seen.Add(key);

                            // Prefer native transparent PNG from Windows' IconSnapshot when crisp, or the executable's icon.
                            byte[] snapBytes = sub.GetValue("IconSnapshot") as byte[];
                            Bitmap snapBmp = DecodePng(snapBytes);
                            Bitmap exeBmp = null;
                            if (snapBmp == null || (snapBmp.Width < 24 && snapBmp.Height < 24))
                                exeBmp = ExtractIconFromPath(runningExe);
                            Bitmap icon = exeBmp ?? snapBmp;
                            if (exeBmp != null && snapBmp != null) snapBmp.Dispose();

                            bool hidden = !promoted.HasValue || promoted.Value == 0;
                            captured.Add(Tuple.Create(key, title, hidden, icon, tooltip, runningExe));
                        }
                    }
                    catch { }
                }
            }
            return true;
        }

        // Scans the taskbar tray and hidden overflow icons, then stores names and transparent icon snapshots.
        // Silent on Windows 11 (reads HKCU\Control Panel\NotifyIconSettings without opening the native overflow flyout).
        public static void Scan(Action done)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (busy)
                {
                    scanning = true;
                    Bump();
                    try
                    {
                        Directory.CreateDirectory(Dir);
                        var captured = new List<Tuple<string, string, bool, Bitmap, string, string>>();
                        var seen = new HashSet<string>();

                        // 1. Read visible taskbar buttons directly from Shell_TrayWnd (no popup, no keystrokes).
                        IntPtr trayHwnd = FindWindow("Shell_TrayWnd", null);
                        bool trayVisible = trayHwnd != IntPtr.Zero && IsWindowVisible(trayHwnd);
                        AutomationElement bar = Top("Shell_TrayWnd");
                        foreach (AutomationElement b in Buttons(bar, true))
                        {
                            string rawName = "";
                            try { rawName = b.Current.Name ?? ""; } catch { }
                            string title = Clean(rawName);
                            if (title.Length == 0) continue;
                            string key = Key(title);
                            if (!seen.Add(key)) continue;
                            Bitmap raw = trayVisible ? Snapshot(b, bar) : null;
                            string exe = FindAppExePath(key, rawName);
                            Bitmap icon = ExtractIconFromPath(exe) ?? (raw != null ? RemoveBackdrop(raw) : null);
                            if (raw != null) raw.Dispose();
                            captured.Add(Tuple.Create(key, title, false, icon, rawName, exe ?? ""));
                        }

                        // 2. If the user already happens to have the overflow flyout open, read it without sending Win+B / Esc.
                        AutomationElement existingFly = Top("TopLevelWindowForOverflowXamlIsland");
                        bool flyWasVisible = false;
                        try
                        {
                            if (existingFly != null)
                            {
                                IntPtr flyHwnd = new IntPtr(existingFly.Current.NativeWindowHandle);
                                flyWasVisible = flyHwnd != IntPtr.Zero && IsWindowVisible(flyHwnd);
                            }
                        }
                        catch { }

                        if (flyWasVisible)
                        {
                            foreach (AutomationElement b in Buttons(existingFly, false))
                            {
                                string rawName = "";
                                try { rawName = b.Current.Name ?? ""; } catch { }
                                string title = Clean(rawName);
                                if (title.Length == 0) continue;
                                string key = Key(title);
                                if (!seen.Add(key)) continue;
                                Bitmap raw = Snapshot(b, existingFly);
                                string exe = FindAppExePath(key, rawName);
                                Bitmap icon = ExtractIconFromPath(exe) ?? (raw != null ? RemoveBackdrop(raw) : null);
                                if (raw != null) raw.Dispose();
                                captured.Add(Tuple.Create(key, title, true, icon, rawName, exe ?? ""));
                            }
                        }
                        else if (!ScanRegistryHidden(seen, captured))
                        {
                            // 3. Fallback for Windows 10 (no NotifyIconSettings): briefly open the overflow flyout via UIA.
                            AutomationElement fly = OpenFlyout();
                            if (fly != null)
                            {
                                var cloak = new FlyoutCloak();
                                var rawItems = new List<Tuple<string, string, Bitmap, string>>();
                                try
                                {
                                    cloak.Hide(fly);
                                    foreach (AutomationElement b in Buttons(fly, false))
                                    {
                                        string rawName = "";
                                        try { rawName = b.Current.Name ?? ""; } catch { }
                                        string title = Clean(rawName);
                                        if (title.Length == 0) continue;
                                        string key = Key(title);
                                        if (!seen.Add(key)) continue;
                                        rawItems.Add(Tuple.Create(key, title, Snapshot(b, fly), rawName));
                                    }
                                }
                                finally
                                {
                                    try { Press(0x1B); } catch { }
                                    cloak.Restore();
                                }
                                foreach (var it in rawItems)
                                {
                                    string exe = FindAppExePath(it.Item1, it.Item4);
                                    Bitmap icon = ExtractIconFromPath(exe) ?? (it.Item3 != null ? RemoveBackdrop(it.Item3) : null);
                                    if (it.Item3 != null) it.Item3.Dispose();
                                    captured.Add(Tuple.Create(it.Item1, it.Item2, true, icon, it.Item4, exe ?? ""));
                                }
                            }
                        }

                        var lines = new List<string>();
                        var sigParts = new List<string>();
                        foreach (var item in captured)
                        {
                            string key = item.Item1, title = item.Item2, exePath = item.Item6 ?? "";
                            bool hidden = item.Item3;
                            string line = key + "|" + title + "|" + (hidden ? "1" : "0") + (exePath.Length > 0 ? "|" + exePath : "");
                            lines.Add(line);
                            sigParts.Add(line);
                        }
                        string sig = string.Join("\n", sigParts.ToArray());
                        bool unchanged = sig == lastSignature && cache != null && File.Exists(IndexFile) && File.Exists(Marker);
                        if (unchanged)
                        {
                            foreach (var item in captured) if (item.Item4 != null) item.Item4.Dispose();
                            lastScanUtc = DateTime.UtcNow;
                        }
                        else
                        {
                            foreach (var item in captured)
                            {
                                Bitmap icon = item.Item4;
                                if (icon != null)
                                {
                                    try { icon.Save(FileFor(item.Item1), ImageFormat.Png); } catch { }
                                    icon.Dispose();
                                }
                            }
                            if (lines.Count > 0 || CanSilentScan)
                            {
                                File.WriteAllLines(IndexFile, lines.ToArray());
                                File.WriteAllText(Marker, "4");
                            }
                            lastSignature = sig;
                            lastScanUtc = DateTime.UtcNow;
                            lock (gate) cache = null;
                        }
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref scanEndedTicks, DateTime.UtcNow.Ticks);
                        scanning = false;
                        Bump();
                    }
                }
                if (done != null) done();
            });
        }

        // Closes or force-quits the background app behind a tray item, then silently refreshes the tray list.
        public static void QuitApp(TrayItem t, bool force)
        {
            if (t == null) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string exe = !string.IsNullOrEmpty(t.ExePath) && File.Exists(t.ExePath) ? t.ExePath : FindAppExePath(t.Key, t.Title);
                    string targetProc = !string.IsNullOrEmpty(exe) ? Norm(Path.GetFileNameWithoutExtension(exe)) : "";
                    var aliasTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in KnownAliases)
                        if ((t.Key != null && t.Key.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (t.Title != null && t.Title.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0))
                            foreach (string a in kv.Value) aliasTargets.Add(Norm(a));

                    uint me = SelfPid;
                    var targets = new List<Process>();
                    Process[] allProcs = Process.GetProcesses();
                    try
                    {
                        for (int i = 0; i < allProcs.Length; i++)
                        {
                            Process p = allProcs[i];
                            bool keep = false;
                            try
                            {
                                uint pid = (uint)p.Id;
                                if (pid == me) continue;
                                string pn = Norm(p.ProcessName);
                                if (pn.Length == 0 || IsSystemHostProcess(pn) || pn == "csrss" || pn == "winlogon" || pn == "lsass" || pn == "dwm") continue;
                                string pth = DockForm.ProcessPath(pid);
                                if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(pth) && string.Equals(pth, exe, StringComparison.OrdinalIgnoreCase))
                                    keep = true;
                                else if (targetProc.Length >= 2 && pn == targetProc)
                                    keep = true;
                                else if (aliasTargets.Contains(pn))
                                    keep = true;
                            }
                            catch { }
                            if (keep)
                            {
                                targets.Add(p);
                                allProcs[i] = null;
                            }
                        }
                    }
                    finally
                    {
                        for (int i = 0; i < allProcs.Length; i++)
                        {
                            if (allProcs[i] != null) { try { allProcs[i].Dispose(); } catch { } }
                        }
                    }

                    try
                    {
                        if (!force)
                        {
                            // Graceful quit only: send CloseMainWindow / WM_CLOSE and never auto-escalate to Kill().
                            var closedHwnds = new HashSet<IntPtr>();
                            var fallbackPids = new HashSet<uint>();
                            foreach (Process p in targets)
                            {
                                try
                                {
                                    uint pid = (uint)p.Id;
                                    if (pid == me || p.HasExited) continue;
                                    IntPtr mainHwnd = p.MainWindowHandle;
                                    if (mainHwnd != IntPtr.Zero)
                                    {
                                        closedHwnds.Add(mainHwnd);
                                        p.CloseMainWindow();
                                    }
                                    else
                                    {
                                        fallbackPids.Add(pid);
                                    }
                                }
                                catch { }
                            }
                            if (fallbackPids.Count > 0)
                            {
                                EnumWindows((h, l) =>
                                {
                                    if (closedHwnds.Contains(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                                    uint pid; GetWindowThreadProcessId(h, out pid);
                                    if (pid != me && fallbackPids.Contains(pid))
                                        Win32.PostMessage(h, WinUtil.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                                    return true;
                                }, IntPtr.Zero);
                            }
                            Thread.Sleep(450);
                        }
                        else
                        {
                            // Explicit Force Quit only: terminate matched non-self processes.
                            foreach (Process p in targets)
                            {
                                try
                                {
                                    if ((uint)p.Id != me && !p.HasExited) p.Kill();
                                }
                                catch { }
                            }
                            Thread.Sleep(250);
                        }
                    }
                    finally
                    {
                        foreach (Process p in targets)
                        {
                            try { p.Dispose(); } catch { }
                        }
                    }
                    lastScanUtc = DateTime.MinValue;
                    lastSignature = "";
                    Scan(null);
                }
                catch { }
            });
        }

        // Shows a macOS-style frosted context menu right at the cursor without jumping the pointer to Windows' bottom tray.
        public static void ShowContextMenu(TrayItem ti, Point screenPos, Action afterAction = null)
        {
            if (ti == null) return;
            try
            {
                if (activeMenu != null && !activeMenu.IsDisposed) activeMenu.Close();
            }
            catch { }
            bool pinned = IsPinned(ti.Key);
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item("Open", null, () => { Click(ti, 0); if (afterAction != null) afterAction(); }),
                MenuEntry.Item(pinned ? "Unpin from menu bar" : "Pin to menu bar", null, () => { ToggleSelected(ti.Key); if (afterAction != null) afterAction(); }),
                MenuEntry.Sep(),
                MenuEntry.Item("Quit", null, () => { QuitApp(ti, false); if (afterAction != null) afterAction(); }),
                MenuEntry.Item("Force Quit", null, () => { QuitApp(ti, true); if (afterAction != null) afterAction(); }),
                MenuEntry.Sep(),
                MenuEntry.Item("Native tray menu", null, () => { Click(ti, 1); if (afterAction != null) afterAction(); })
            };
            var menu = new MenuPopup(entries, screenPos, 0, () => { activeMenu = null; });
            activeMenu = menu;
            menu.Show();
        }

        // Attempts to extract a crisp native transparent icon from the matching app's executable.
        static Bitmap ExtractAppIcon(string key, string rawName)
        {
            try
            {
                string path = FindAppExePath(key, rawName);
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (Icon ic = Icon.ExtractAssociatedIcon(path))
                {
                    if (ic == null) return null;
                    return ic.ToBitmap();
                }
            }
            catch { return null; }
        }

        static readonly Dictionary<string, string[]> KnownAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "微信", new[] { "weixin", "wechat" } },
            { "企业微信", new[] { "wxwork" } },
            { "向日葵", new[] { "sunloginclient", "sunlogin" } },
            { "网易云音乐", new[] { "cloudmusic" } },
            { "汽水音乐", new[] { "sodamusic", "soda" } },
            { "钉钉", new[] { "dingtalk" } },
            { "飞书", new[] { "feishu", "lark" } },
            { "腾讯会议", new[] { "wemeetapp", "wemeet" } },
            { "百度网盘", new[] { "baidunetdisk" } },
            { "迅雷", new[] { "thunder" } },
            { "壁纸", new[] { "wallpaper64", "wallpaper32" } },
            { "游戏加加", new[] { "gamepp" } },
            { "图吧工具箱", new[] { "tbgj" } },
            { "英伟达", new[] { "nvcontainer", "nvidia" } },
            { "nvidia", new[] { "nvidiaapp", "nvcontainer", "nvdisplay" } },
            { "火绒", new[] { "usysdiag", "hipsdaemon", "huorong" } },
            { "剪映", new[] { "jianyingpro" } },
            { "酷狗", new[] { "kugou" } },
            { "qq音乐", new[] { "qqmusic" } }
        };

        static string FindAppExePath(string key, string rawName)
        {
            string k = Norm(key);
            string first = Norm((key ?? "").Split(' ')[0]);
            string rawNorm = Norm(rawName);
            if (k.Length < 2 && rawNorm.Length < 2) return null;

            var aliasTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in KnownAliases)
            {
                if ((key != null && key.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (rawName != null && rawName.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0))
                    foreach (string a in kv.Value) aliasTargets.Add(a);
            }

            // Skip generic host runtimes whose executable icon rarely matches the tray app.
            var generic = new HashSet<string> { "explorer", "applicationframehost", "textinputhost", "svchost", "rundll32", "dllhost", "python", "pythonw", "javaw", "java", "node", "electron", "conhost", "cmd", "powershell", "pwsh", "wscript", "cscript" };
            uint me = SelfPid;

            string bestPath = null;
            int bestScore = 0;
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        uint pid = (uint)p.Id;
                        if (pid == me) continue;
                        string pn = Norm(p.ProcessName);
                        if (pn.Length < 2 || generic.Contains(pn)) continue;
                        int sc = 0;
                        if (aliasTargets.Contains(pn)) sc = 5;
                        else if (pn == k) sc = 4;
                        else if (first.Length >= 3 && pn == first) sc = 3;
                        else if (pn.Length >= 4 && (k.StartsWith(pn) || (first.Length >= 4 && pn.StartsWith(first)))) sc = 2;
                        if (sc == 0 && k.Length >= 2)
                        {
                            string exeCheck = DockForm.ProcessPath(pid);
                            if (!string.IsNullOrEmpty(exeCheck) && File.Exists(exeCheck))
                            {
                                try
                                {
                                    FileVersionInfo vi = FileVersionInfo.GetVersionInfo(exeCheck);
                                    string desc = Norm(vi.FileDescription);
                                    string prod = Norm(vi.ProductName);
                                    if ((desc.Length >= 2 && (desc == k || desc.Contains(k) || k.Contains(desc))) ||
                                        (prod.Length >= 2 && (prod == k || prod.Contains(k) || k.Contains(prod))))
                                    {
                                        sc = 3;
                                        if (sc > bestScore) { bestScore = sc; bestPath = exeCheck; }
                                        continue;
                                    }
                                }
                                catch { }
                            }
                        }
                        if (sc > bestScore)
                        {
                            string exe = DockForm.ProcessPath(pid);
                            if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) { bestScore = sc; bestPath = exe; }
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return bestPath;
        }

        // Removes the solid/translucent Windows tray flyout backdrop around a screen-captured icon using border flood-fill.
        static Bitmap RemoveBackdrop(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            if (w < 6 || h < 6) return new Bitmap(src);

            var px = new Color[w, h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    px[x, y] = src.GetPixel(x, y);

            // Sample border pixels and find the dominant backdrop colour.
            var border = new List<Color>();
            for (int x = 0; x < w; x++) { border.Add(px[x, 0]); border.Add(px[x, h - 1]); }
            for (int y = 1; y < h - 1; y++) { border.Add(px[0, y]); border.Add(px[w - 1, y]); }

            Color bg = border[0];
            int bestCount = 0;
            for (int i = 0; i < border.Count; i++)
            {
                Color c = border[i];
                int cnt = 0;
                for (int j = 0; j < border.Count; j++)
                    if (ColorDist(c, border[j]) <= 26) cnt++;
                if (cnt > bestCount) { bestCount = cnt; bg = c; }
            }

            // Average the matching border cluster for a cleaner reference backdrop colour.
            if (bestCount >= border.Count * 35 / 100)
            {
                int sr = 0, sg = 0, sb = 0, sc = 0;
                for (int i = 0; i < border.Count; i++)
                    if (ColorDist(bg, border[i]) <= 26) { sr += border[i].R; sg += border[i].G; sb += border[i].B; sc++; }
                if (sc > 0) bg = Color.FromArgb(255, sr / sc, sg / sc, sb / sc);
            }
            else
            {
                return RoundClip(src, Math.Max(2f, w * 0.18f));
            }

            // BFS flood-fill from border pixels close to bg so interior regions of the icon are untouched.
            var visited = new bool[w, h];
            var alpha = new byte[w, h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    alpha[x, y] = 255;

            var q = new Queue<Point>();
            Action<int, int> trySeed = (sx, sy) =>
            {
                if (visited[sx, sy]) return;
                int d = ColorDist(px[sx, sy], bg);
                if (d <= 36)
                {
                    visited[sx, sy] = true;
                    q.Enqueue(new Point(sx, sy));
                }
            };
            for (int x = 0; x < w; x++) { trySeed(x, 0); trySeed(x, h - 1); }
            for (int y = 1; y < h - 1; y++) { trySeed(0, y); trySeed(w - 1, y); }

            int[] dx = { -1, 1, 0, 0 };
            int[] dy = { 0, 0, -1, 1 };
            while (q.Count > 0)
            {
                Point pt = q.Dequeue();
                int d = ColorDist(px[pt.X, pt.Y], bg);
                if (d <= 20) alpha[pt.X, pt.Y] = 0;
                else alpha[pt.X, pt.Y] = (byte)Math.Max(0, Math.Min(255, (d - 20) * 255 / 26));

                if (d <= 32)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int nx = pt.X + dx[k], ny = pt.Y + dy[k];
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h || visited[nx, ny]) continue;
                        int nd = ColorDist(px[nx, ny], bg);
                        if (nd <= 42)
                        {
                            visited[nx, ny] = true;
                            q.Enqueue(new Point(nx, ny));
                        }
                    }
                }
            }

            // Safety check: if nearly everything became transparent, keep the original with soft rounded corners.
            int opaque = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (alpha[x, y] >= 96) opaque++;
            if (opaque < w * h * 8 / 100) return RoundClip(src, Math.Max(2f, w * 0.18f));

            var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    byte a = alpha[x, y];
                    Color c = px[x, y];
                    if (a == 0) dst.SetPixel(x, y, Color.FromArgb(0, 0, 0, 0));
                    else dst.SetPixel(x, y, Color.FromArgb(a, c.R, c.G, c.B));
                }
            }
            return dst;
        }

        static int ColorDist(Color a, Color b)
        {
            int dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
            return (int)Math.Sqrt(dr * dr + dg * dg + db * db);
        }

        static Bitmap RoundClip(Bitmap src, float radius)
        {
            var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (GraphicsPath path = Layered.RoundedRect(new RectangleF(0, 0, src.Width, src.Height), radius))
                {
                    g.SetClip(path);
                    g.DrawImage(src, 0, 0, src.Width, src.Height);
                }
            }
            return dst;
        }

        // ---------- clicks ----------

        // Sends a real click to the original tray button (opens the flyout for an instant when the icon is hidden).
        // mode 0 left, 1 right, 2 double. The button is re-located by name on every attempt (positions change when the
        // flyout re-lays out), the point is checked with FromPoint, and the search is retried if another icon is there.
        public static void Click(TrayItem t, bool right) { Click(t, right ? 1 : 0); }
        public static void Click(TrayItem t, int mode)
        {
            // Left click / double click: bring the app's own window forward instead of opening the tray flyout.
            if (mode != 1 && FindAppWindow(t) != IntPtr.Zero)
            {
                // Activate off the UI thread, after the bar's own mouse-up has finished, so the bar can't take the
                // foreground back; then re-assert it once more.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(150);
                    bool ok = ActivateApp(t);
                    Thread.Sleep(250);
                    IntPtr w = FindAppWindow(t);
                    if (w != IntPtr.Zero && Win32.GetForegroundWindow() != w) { WinUtil.Focus(w); Thread.Sleep(150); }
                    Log("click " + t.Key + " mode=" + mode + " activated=" + ok + " fg=" + WinUtil.TitleOf(Win32.GetForegroundWindow()));
                });
                return;
            }
            Log("click " + t.Key + " mode=" + mode + " windowless");
            if (mode == 0)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    lock (busy)
                    {
                        var before = new HashSet<IntPtr>(TopWindows());
                        bool ok = InvokeHidden(t);
                        Log("invoke " + t.Key + " ok=" + ok);
                        // bring whatever window the app opened in response to its tray click to the front
                        for (int i = 0; i < 30; i++)
                        {
                            Thread.Sleep(100);
                            IntPtr nw = TopWindows().FirstOrDefault(h => !before.Contains(h));
                            if (nw != IntPtr.Zero) { WinUtil.Focus(nw); Thread.Sleep(150); WinUtil.Focus(nw); Log("front new window of " + t.Key); return; }
                            if (i == 12 && ActivateApp(t)) { Log("front by name " + t.Key); return; }
                        }
                    }
                });
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (busy)
                {
                    bool flyout = false;
                    IntPtr revealedTray = IntPtr.Zero;
                    try
                    {
                        for (int attempt = 0; attempt < 4; attempt++)
                        {
                            AutomationElement host = Top("Shell_TrayWnd"), button = Find(host, t.Key);
                            if (button != null)
                            {
                                IntPtr th = FindWindow("Shell_TrayWnd", null);
                                if (th != IntPtr.Zero && !IsWindowVisible(th))
                                {
                                    ShowWindow(th, 4); // SW_SHOWNOACTIVATE so the tray button has valid screen coordinates
                                    revealedTray = th;
                                    Thread.Sleep(120);
                                    button = Find(host, t.Key);
                                }
                            }
                            if (button == null)
                            {
                                AutomationElement fly = OpenFlyout();
                                if (fly != null) flyout = true;
                                host = fly; button = Find(fly, t.Key);
                            }
                            if (button == null) { Thread.Sleep(200); continue; }
                            Point c = Center(button, host);
                            // wait until the layout is stable (the flyout animates / re-lays out while it opens)
                            for (int s = 0; s < 8; s++)
                            {
                                Thread.Sleep(120);
                                AutomationElement b2 = Find(host, t.Key);
                                if (b2 == null) { button = null; break; }
                                Point c2 = Center(b2, host);
                                bool same = Math.Abs(c2.X - c.X) < 2 && Math.Abs(c2.Y - c.Y) < 2;
                                button = b2; c = c2;
                                if (same) break;
                            }
                            if (button == null || (c.X <= 0 && c.Y <= 0)) { Thread.Sleep(200); continue; }
                            if (!UnderPointIs(c, t.Key)) { Thread.Sleep(250); continue; }
                            Pt old; GetCursorPos(out old);
                            SetCursorPos(c.X, c.Y);
                            Thread.Sleep(80);
                            uint dn = mode == 1 ? 0x08u : 0x02u, up = mode == 1 ? 0x10u : 0x04u;
                            for (int n = 0; n < (mode == 2 ? 2 : 1); n++)
                            {
                                mouse_event(dn, 0, 0, 0, UIntPtr.Zero);
                                mouse_event(up, 0, 0, 0, UIntPtr.Zero);
                                if (n == 0 && mode == 2) Thread.Sleep(60);
                            }
                            Thread.Sleep(120);
                            SetCursorPos(old.X, old.Y);
                            if (revealedTray != IntPtr.Zero && TaskbarControl.IsHidden) ShowWindow(revealedTray, 0);
                            return;
                        }
                        if (flyout) Press(0x1B);
                    }
                    catch { }
                    finally { if (revealedTray != IntPtr.Zero && TaskbarControl.IsHidden) try { ShowWindow(revealedTray, 0); } catch { } }
                }
            });
        }

        [DllImport("user32")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint k, byte a, uint f);
        [DllImport("user32")] static extern bool GetLayeredWindowAttributes(IntPtr h, out uint k, out byte a, out uint f);
        [DllImport("user32")] static extern bool IsWindow(IntPtr h);

        // Temporarily makes the overflow flyout transparent and reliably restores its alpha and WS_EX_LAYERED state.
        sealed class FlyoutCloak
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_LAYERED = 0x80000;
            const uint LWA_ALPHA = 2;

            IntPtr hwnd;
            bool hadLayered;
            uint origKey;
            byte origAlpha = 255;
            uint origFlags = LWA_ALPHA;

            public void Hide(AutomationElement fly)
            {
                if (fly == null) return;
                try
                {
                    IntPtr h = new IntPtr(fly.Current.NativeWindowHandle);
                    if (h == IntPtr.Zero || !IsWindow(h)) return;
                    if (hwnd != h)
                    {
                        if (hwnd != IntPtr.Zero) Restore();
                        int ex = GetWindowLong(h, GWL_EXSTYLE);
                        hadLayered = (ex & WS_EX_LAYERED) != 0;
                        origKey = 0;
                        origAlpha = 255;
                        origFlags = LWA_ALPHA;
                        if (hadLayered)
                        {
                            uint k, f;
                            byte a;
                            if (GetLayeredWindowAttributes(h, out k, out a, out f) && a > 0 && f != 0)
                            {
                                origKey = k;
                                origAlpha = a;
                                origFlags = f;
                            }
                        }
                        else
                        {
                            SetWindowLong(h, GWL_EXSTYLE, ex | WS_EX_LAYERED);
                        }
                        hwnd = h;
                    }
                    SetLayeredWindowAttributes(h, 0, 0, LWA_ALPHA);
                }
                catch { }
            }

            public void Restore()
            {
                IntPtr h = hwnd;
                hwnd = IntPtr.Zero;
                if (h == IntPtr.Zero) return;
                try
                {
                    if (!IsWindow(h)) return;
                    if (hadLayered)
                    {
                        SetLayeredWindowAttributes(h, origKey, origAlpha, origFlags);
                    }
                    else
                    {
                        SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
                        int curEx = GetWindowLong(h, GWL_EXSTYLE);
                        if ((curEx & WS_EX_LAYERED) != 0)
                            SetWindowLong(h, GWL_EXSTYLE, curEx & ~WS_EX_LAYERED);
                    }
                }
                catch { }
            }
        }

        // Left click for apps without a window: the button is invoked through UI Automation while the flyout is
        // made fully transparent, so the app gets its tray click and the Windows flyout never shows.
        static bool InvokeHidden(TrayItem t)
        {
            bool flyout = false;
            var cloak = new FlyoutCloak();
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    AutomationElement host = Top("Shell_TrayWnd"), button = Find(host, t.Key);
                    if (button == null)
                    {
                        AutomationElement fly = OpenFlyout();
                        if (fly == null) { Thread.Sleep(200); continue; }
                        flyout = true;
                        cloak.Hide(fly);
                        button = Find(fly, t.Key);
                    }
                    if (button == null) { Thread.Sleep(200); continue; }
                    ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    Thread.Sleep(400);
                    return true;
                }
            }
            catch { }
            finally
            {
                if (flyout)
                {
                    try
                    {
                        // dismiss the (invisible) flyout so it doesn't keep focus and swallow the next click
                        // Esc only while the flyout itself holds the foreground; once the app's window has focus an Esc
                        // would close that window ("shows for a sec then hides").
                        for (int k = 0; k < 4 && FlyoutFocused(); k++) { Press(0x1B); Thread.Sleep(150); }
                    }
                    catch { }
                }
                cloak.Restore();
            }
            return false;
        }

        static bool FlyoutFocused()
        {
            try
            {
                AutomationElement f = Top("TopLevelWindowForOverflowXamlIsland");
                if (f == null) return false;
                IntPtr fg = Win32.GetForegroundWindow(), h = new IntPtr(f.Current.NativeWindowHandle);
                if (fg == h || fg == IntPtr.Zero) return fg == h;
                uint p1, p2; GetWindowThreadProcessId(fg, out p1); GetWindowThreadProcessId(h, out p2);
                return p1 == p2;
            }
            catch { return false; }
        }

        static readonly uint SelfPid = GetSelfPid();
        static uint GetSelfPid() { using (Process cur = Process.GetCurrentProcess()) return (uint)cur.Id; }

        [DllImport("user32")] static extern bool EnumWindows(EnumProcCb p, IntPtr l);
        [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        delegate bool EnumProcCb(IntPtr h, IntPtr l);

        static void Log(string s) { try { File.AppendAllText(Path.Combine(Dir, "click.log"), DateTime.Now.ToString("HH:mm:ss ") + s + "\r\n"); } catch { } }

        // Visible, titled, non-tool top-level windows of other processes.
        static List<IntPtr> TopWindows()
        {
            var list = new List<IntPtr>();
            uint me = SelfPid;
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                if ((GetWindowLong(h, -20) & 0x80) != 0) return true;
                if (WinUtil.TitleOf(h).Length == 0) return true;
                uint pid; GetWindowThreadProcessId(h, out pid); if (pid == me) return true;
                list.Add(h); return true;
            }, IntPtr.Zero);
            return list;
        }

        static string Norm(string s) { return new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant(); }

        // Finds the app's main window (by process name or window title matching the tray name) and focuses it.
        static bool ActivateApp(TrayItem t)
        {
            IntPtr w = FindAppWindow(t); if (w == IntPtr.Zero) return false;
            WinUtil.Focus(w); Thread.Sleep(120);
            if (Win32.GetForegroundWindow() != w) WinUtil.Focus(w);
            return true;
        }

        static IntPtr FindAppWindow(TrayItem t)
        {
            try
            {
                string key = Norm(t.Key), first = Norm(t.Key.Split(' ')[0]);
                string exeTarget = t.ExePath;
                var aliasTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in KnownAliases)
                    if ((t.Key != null && t.Key.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (t.Title != null && t.Title.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0))
                        foreach (string a in kv.Value) aliasTargets.Add(Norm(a));
                if (string.IsNullOrEmpty(exeTarget) && aliasTargets.Count == 0 && key.Length < 2) return IntPtr.Zero;
                uint me = SelfPid;
                IntPtr best = IntPtr.Zero; int bestScore = 0;
                var names = new Dictionary<uint, string>();
                var paths = new Dictionary<uint, string>();
                EnumWindows((h, l) =>
                {
                    if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true; // owned popups
                    if ((GetWindowLong(h, -20) & 0x80) != 0) return true;                   // tool windows
                    string rawTitle = WinUtil.TitleOf(h); if (rawTitle.Length == 0) return true;
                    uint pid; GetWindowThreadProcessId(h, out pid); if (pid == me) return true;
                    string title = Norm(rawTitle), pn, pth;
                    if (!names.TryGetValue(pid, out pn))
                    {
                        try { using (Process proc = System.Diagnostics.Process.GetProcessById((int)pid)) pn = Norm(proc.ProcessName); } catch { pn = ""; }
                        names[pid] = pn;
                    }
                    if (pn == "explorer" || pn == "applicationframehost" || pn == "textinputhost") return true;
                    int sc = 0;
                    if (!string.IsNullOrEmpty(exeTarget))
                    {
                        if (!paths.TryGetValue(pid, out pth)) { pth = DockForm.ProcessPath(pid) ?? ""; paths[pid] = pth; }
                        if (string.Equals(pth, exeTarget, StringComparison.OrdinalIgnoreCase)) sc = 5;
                    }
                    if (sc == 0 && aliasTargets.Contains(pn)) sc = 4;
                    else if (sc == 0 && (pn == key || pn == first)) sc = 3;
                    else if (sc == 0 && pn.Length >= 4 && (key.StartsWith(pn) || (first.Length >= 3 && pn.StartsWith(first)))) sc = 2;
                    else if (sc == 0 && key.Length >= 2 && title.Contains(key)) sc = 1;
                    if (sc > bestScore) { bestScore = sc; best = h; }
                    return true;
                }, IntPtr.Zero);
                return best;
            }
            catch { return IntPtr.Zero; }
        }

        // Centre of the button. Some buttons report an oversized rectangle (Monitorian: 222x172) overlapping the
        // neighbouring cells; then only the top-left cell, sized like the sibling buttons, is the real icon.
        static Point Center(AutomationElement b, AutomationElement host)
        {
            var r = b.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.X)) return new Point(0, 0);
            double w = r.Width, h = r.Height, cell = 0;
            foreach (AutomationElement o in Buttons(host))
            {
                try { var q = o.Current.BoundingRectangle; if (!q.IsEmpty && q.Width >= 8 && q.Width <= 80 && (cell == 0 || q.Width < cell)) cell = q.Width; }
                catch { }
            }
            if (cell == 0) cell = 40;
            if (w > cell * 1.5 || h > cell * 1.5) { w = cell; h = cell; }
            return new Point((int)(r.X + w / 2), (int)(r.Y + h / 2));
        }

        // False only when the element under the point is a different tray button.
        static bool UnderPointIs(Point p, string key)
        {
            try
            {
                AutomationElement e = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
                for (int i = 0; e != null && i < 4; i++)
                {
                    if (e.Current.ClassName == "SystemTray.NormalButton")
                    {
                        if (e.Current.BoundingRectangle.Width > 80) return true; // oversized rect (Monitorian) overlaps neighbours
                        string k = Key(Clean(e.Current.Name));
                        return k == key || (k.Length > 0 && k.Split(' ')[0] == key.Split(' ')[0]);
                    }
                    e = TreeWalker.ControlViewWalker.GetParent(e);
                }
            }
            catch { }
            return true;
        }

        static AutomationElement Find(AutomationElement top, string key)
        {
            if (top == null) return null;
            string first = key.Split(' ')[0];
            AutomationElement loose = null;
            foreach (AutomationElement b in Buttons(top))
            {
                try
                {
                    string k = Key(Clean(b.Current.Name));
                    if (k == key) return b;
                    if (loose == null && k.Length > 0 && k.Split(' ')[0] == first) loose = b;
                }
                catch { }
            }
            return loose;
        }

        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Win32.RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);

        static bool IsRestorableHiddenMainWindow(IntPtr h, int ex)
        {
            const int WS_CHILD = 0x40000000;
            const int WS_DISABLED = 0x08000000;
            const int WS_CAPTION = 0x00C00000;
            const int WS_SYSMENU = 0x00080000;
            const int WS_THICKFRAME = 0x00040000;
            const int WS_MINIMIZEBOX = 0x00020000;
            const int WS_EX_APPWINDOW = 0x00040000;
            const int WS_EX_NOACTIVATE = 0x08000000;

            if ((ex & WS_EX_NOACTIVATE) != 0) return false;
            int style = GetWindowLong(h, -16);
            if ((style & (WS_CHILD | WS_DISABLED)) != 0) return false;
            bool looksLikeAppWindow = (ex & WS_EX_APPWINDOW) != 0
                || (style & WS_CAPTION) == WS_CAPTION
                || (style & (WS_THICKFRAME | WS_MINIMIZEBOX | WS_SYSMENU)) != 0;
            if (!looksLikeAppWindow) return false;

            var clsSb = new System.Text.StringBuilder(128);
            GetClassName(h, clsSb, clsSb.Capacity);
            string cls = clsSb.ToString();
            if (cls == "MS_WebcheckMonitor" || cls == "IME" || cls == "MSCTFIME UI"
                || cls == "CicMarshalWndClass" || cls == "OleMainThreadWndClass"
                || cls == "GDI+ Hook Window Class" || cls == "BroadcastEventWindow"
                || cls == "Message" || cls == "WorkerW" || cls == "Progman")
                return false;

            string title = WinUtil.TitleOf(h);
            if (title.Length == 0) return false;
            if (title == "MS_WebcheckMonitor" || title == "Default IME" || title == "M"
                || title.StartsWith("GDI+ Window", StringComparison.OrdinalIgnoreCase)
                || title.StartsWith("BroadcastEventWindow", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        // Wakes an already-running tray-resident app (e.g. Weixin / WeChat closed to tray) instead of launching
        // a duplicate login instance. Returns false if the app is not currently running so the caller launches it.
        public static bool TryWakeRunningApp(string targetOrExe, string label)
        {
            try
            {
                string raw = Environment.ExpandEnvironmentVariables(targetOrExe ?? "");
                if (raw.StartsWith(Pwa.AppsFolder, StringComparison.OrdinalIgnoreCase))
                    raw = raw.Substring(Pwa.AppsFolder.Length);
                string exe = null;
                if (raw.IndexOf('\\') >= 0 || raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    exe = raw;
                    if (exe.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        try { dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")); string t = (string)sh.CreateShortcut(exe).TargetPath; if (!string.IsNullOrEmpty(t)) exe = Environment.ExpandEnvironmentVariables(t); }
                        catch { }
                    }
                }
                string proc = string.IsNullOrEmpty(exe) ? "" : Path.GetFileNameWithoutExtension(exe);
                string normProc = Norm(proc);
                string normLabel = Norm(label);
                // System hosts (especially explorer.exe) are always running in the background and own hidden
                // internal windows such as MS_WebcheckMonitor; never try to "wake" them as tray apps.
                if (IsSystemHostProcess(normProc)) return false;

                var candidateProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(proc) && !IsSystemHostProcess(normProc)) candidateProcs.Add(proc);
                if (!string.IsNullOrEmpty(label))
                {
                    string trimmed = label.Trim();
                    if (trimmed.Length >= 2 && trimmed.IndexOf(' ') < 0 && !IsSystemHostProcess(Norm(trimmed))) candidateProcs.Add(trimmed);
                }
                if (string.Equals(normProc, "weixin", StringComparison.OrdinalIgnoreCase) || string.Equals(normProc, "wechat", StringComparison.OrdinalIgnoreCase) || (label != null && label.IndexOf("微信", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    candidateProcs.Add("Weixin");
                    candidateProcs.Add("WeChat");
                }
                foreach (var kv in KnownAliases)
                {
                    bool hit = (!string.IsNullOrEmpty(label) && label.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                        || kv.Value.Any(v => string.Equals(Norm(v), normProc, StringComparison.OrdinalIgnoreCase));
                    if (hit) foreach (string v in kv.Value) if (!IsSystemHostProcess(Norm(v))) candidateProcs.Add(v);
                }

                var pids = new HashSet<uint>();
                foreach (string name in candidateProcs)
                {
                    if (string.IsNullOrEmpty(name) || IsSystemHostProcess(Norm(name))) continue;
                    try
                    {
                        Process[] ps = Process.GetProcessesByName(name);
                        foreach (Process p in ps)
                        {
                            try { pids.Add((uint)p.Id); } catch { }
                            finally { p.Dispose(); }
                        }
                    }
                    catch { }
                }
                if (pids.Count == 0) return false;

                // 1) If a visible (including minimized) main window already exists, focus/restore it immediately.
                IntPtr visibleMain = IntPtr.Zero;
                IntPtr minimizedMain = IntPtr.Zero;
                IntPtr hiddenMain = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (!pids.Contains(pid)) return true;
                    if (GetWindow(h, 4) != IntPtr.Zero) return true; // owned popup
                    int ex = GetWindowLong(h, -20);
                    if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true; // tool window
                    Win32.RECT wr;
                    if (!GetWindowRect(h, out wr)) return true;
                    int ww = wr.Right - wr.Left, wh = wr.Bottom - wr.Top;
                    if (IsWindowVisible(h) && WinUtil.TitleOf(h).Length > 0)
                    {
                        if (NativeMethods.IsIconic(h))
                        {
                            if (minimizedMain == IntPtr.Zero) minimizedMain = h;
                            return true;
                        }
                        if (ww > 200 && wh > 150)
                        {
                            visibleMain = h;
                            return false;
                        }
                    }
                    if (hiddenMain == IntPtr.Zero && !IsWindowVisible(h) && ww > 280 && wh > 220 && IsRestorableHiddenMainWindow(h, ex))
                        hiddenMain = h;
                    return true;
                }, IntPtr.Zero);

                if (visibleMain != IntPtr.Zero)
                {
                    WinUtil.Focus(visibleMain);
                    return true;
                }
                if (minimizedMain != IntPtr.Zero)
                {
                    WinUtil.Focus(minimizedMain);
                    return true;
                }

                // 2) Match a cached tray icon and silently invoke it (reliably restores Weixin 4.x / WeChat / QQ / Clash).
                TrayItem trayMatch = null;
                foreach (TrayItem item in Cached)
                {
                    if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(item.ExePath) && string.Equals(item.ExePath, exe, StringComparison.OrdinalIgnoreCase))
                    {
                        trayMatch = item; break;
                    }
                    string ik = Norm(item.Key), ititle = Norm(item.Title);
                    if (normProc.Length >= 3 && (ik.Contains(normProc) || ititle.Contains(normProc)))
                    {
                        trayMatch = item; break;
                    }
                    if (normLabel.Length >= 2 && (ik.Contains(normLabel) || ititle.Contains(normLabel)))
                    {
                        trayMatch = item; break;
                    }
                    foreach (var kv in KnownAliases)
                    {
                        if (kv.Value.Any(v => candidateProcs.Contains(v)) && ((item.Key != null && item.Key.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) || (item.Title != null && item.Title.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0)))
                        {
                            trayMatch = item; break;
                        }
                    }
                    if (trayMatch != null) break;
                }
                if (trayMatch != null)
                {
                    Click(trayMatch, 0);
                    return true;
                }

                // 3) Fallback: restore a hidden main window directly if one was found.
                if (hiddenMain != IntPtr.Zero)
                {
                    ShowWindow(hiddenMain, 9); // SW_RESTORE
                    WinUtil.Focus(hiddenMain);
                    return true;
                }

                // 4) Last resort for known tray chat apps not yet in cache: invoke tray by friendly name.
                if (candidateProcs.Contains("Weixin") || candidateProcs.Contains("WeChat"))
                {
                    Click(new TrayItem { Key = "微信", Title = "微信", ExePath = exe }, 0);
                    return true;
                }
                return false;
            }
            catch { return false; }
        }
    }
}
