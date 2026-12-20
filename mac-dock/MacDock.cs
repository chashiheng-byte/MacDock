// MacDock - a lightweight macOS-style dock for Windows.
//
// dock.txt (in %APPDATA%\MacDock) controls what is pinned:
//   - apps (.exe / .lnk), folders, files, websites (https://...), shell:/ms-settings: links, and [start]
//   - "Label | target" gives an item a custom name
//   - a line with --- starts the right-hand section (folders and other things, like the Downloads stack)
//   - "@hide-taskbar off" keeps the Windows taskbar visible
// You can also drag files/folders onto the dock or use the right-click menu to add things.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    static class Program
    {
        static readonly System.Collections.Generic.List<Timer> startupTrims = new System.Collections.Generic.List<Timer>();
        internal static bool QuitRequested; // set only by the deliberate "Quit MacDock" menu item

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetProcessWorkingSetSizeEx(IntPtr process, IntPtr min, IntPtr max, uint flags);
        // Windows restarts the dock if it crashes or hangs (after 60 s of running); a deliberate Quit never does.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int RegisterApplicationRestart(string args, int flags);

        [DllImport("user32.dll")] static extern void DisableProcessWindowsGhosting();

        // Starts the replacement instance directly (no cmd.exe chain). "--wait" lets this one exit first.
        internal static bool Relaunch()
        {
            string exe = Application.ExecutablePath;
            if (SpawnDetached(exe, "--wait"))
            {
                TaskbarControl.Handoff = true;
                return true;
            }
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(exe, "--wait --detached") { UseShellExecute = false }))
                {
                    if (p != null)
                    {
                        TaskbarControl.Handoff = true;
                        return true;
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            TaskbarControl.Handoff = false;
            return false;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCENTRY32W { public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile; }
        [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint f, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCENTRY32W e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // Lower-cased parent process name ("" if unknown). The dock must never stay a child of Claude / a terminal / its job object.
        static string ParentName()
        {
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == IntPtr.Zero || snap == (IntPtr)(-1)) return "";
            try
            {
                var e = new PROCENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCENTRY32W)) };
                uint me = (uint)Process.GetCurrentProcess().Id, ppid = 0;
                var names = new Dictionary<uint, string>();
                for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                {
                    names[e.th32ProcessID] = e.szExeFile;
                    if (e.th32ProcessID == me) ppid = e.th32ParentProcessID;
                }
                string n; return names.TryGetValue(ppid, out n) ? n.ToLowerInvariant() : "";
            }
            finally { CloseHandle(snap); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO { public int cb; public string r, d, t; public int x, y, xs, ys, xc, yc, fa, fl; public short sw, cr2; public IntPtr r2, i, o, e; }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCINFO { public IntPtr hP, hT; public int pid, tid; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessW(string app, string cmd, IntPtr pa, IntPtr ta, bool inh, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCINFO pi);

        // CREATE_BREAKAWAY_FROM_JOB | CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS | CREATE_NO_WINDOW-free; fails harmlessly if the job forbids breakaway.
        static bool SpawnDetached(string exe, string extra = "")
        {
            try
            {
                var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                PROCINFO pi;
                if (!CreateProcessW(null, "\"" + exe + "\" --detached " + extra, IntPtr.Zero, IntPtr.Zero, false, 0x01000000 | 0x200 | 0x8, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi)) return false;
                CloseHandle(pi.hP); CloseHandle(pi.hT);
                return true;
            }
            catch { return false; }
        }

        // Starts a console program in its own minimised window that does not take the focus (visible in the taskbar list).
        internal static Process StartMinimized(string exe, string args)
        {
            var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO)); si.fl = 1; si.sw = 7; // STARTF_USESHOWWINDOW, SW_SHOWMINNOACTIVE
            PROCINFO pi;
            if (!CreateProcessW(exe, "\"" + exe + "\" " + args, IntPtr.Zero, IntPtr.Zero, false, 0x10, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi)) { Log("start " + Path.GetFileName(exe) + " failed " + Marshal.GetLastWin32Error()); return null; }
            try { return Process.GetProcessById(pi.pid); } // held open by the handles below until .NET has its own
            finally { CloseHandle(pi.hP); CloseHandle(pi.hT); }
        }

        // True once another instance holds the single-instance mutex (waits up to 5 s).
        static bool DetachedUp()
        {
            for (int i = 0; i < 25; i++)
            {
                try { System.Threading.Mutex.OpenExisting("MacDockSingleInstance").Dispose(); return true; } catch { }
                System.Threading.Thread.Sleep(200);
            }
            return false;
        }

        [STAThread]
        static void Main(string[] args)
        {
            // A throwaway renderer started by PdfPages: nothing else of the dock runs in it.
            if (args.Length == 3 && args[0] == PdfPages.Arg) { PdfPages.Child(args[1], args[2]); return; }
            if (args.Length >= 1 && args[0] == Saver.Arg) { Environment.ExitCode = Saver.Child(args); return; } // screensaver: its own process

            // Before any window exists, test modes included: errors go to the log, never to the .NET "Unhandled exception" dialog.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Log(e.Exception);

            // Safety net: "MacDock.exe /restore" brings the Windows taskbar back if the dock was killed while it was hidden.
            if (args.Any(a => a.Equals("/restore", StringComparison.OrdinalIgnoreCase)))
            {
                TaskbarControl.ForceRestore();
                return;
            }

            int test = Array.FindIndex(args, a => a.Equals("/wt-selftest", StringComparison.OrdinalIgnoreCase));
            if (test >= 0 && test + 1 < args.Length) { Environment.ExitCode = WindowThemeTest.Run(args[test + 1]); return; }

            if (args.Length == 2 && args[0].Equals("--weather-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = WeatherShot.Run(args[1]); return; }
            if (args.Length == 2 && args[0].Equals("--screentime-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = ScreenTimeShot.Run(args[1]); return; }
            if (args.Length >= 2 && args[0].Equals("--sticky-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = StickyShot.Run(args[1]); return; }
            if (args.Length == 2 && args[0].Equals("--quicknote-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = QuickNoteShot.Run(args[1]); return; }
            if (args.Length >= 2 && args[0].Equals("--avatar-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = AvatarArt.Shot(args[1]); return; }
            if (args.Length >= 5 && args[0].Equals("--tour-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = OnboardingForm.Shot(args.Skip(1).ToArray()); return; }
            if (args.Length == 6 && args[0].Equals("--whatsnew-shot", StringComparison.OrdinalIgnoreCase)) { Environment.ExitCode = WhatsNewForm.Shot(args.Skip(1).ToArray()); return; }
            // "--update-banner <text>": the update banner alone on screen for 12 s, for visual checks. Writes no settings.
            if (args.Length >= 2 && args[0] == "--update-banner") { Typography.Configure(AppPaths.Config); Theme.Refresh(); Motion.Refresh(); var go = new Timer { Interval = 10 }; go.Tick += (s, e) => { go.Stop(); UpdateToast.Post(args[1], 12); for (int i = 2; i < args.Length; i++) ScreenCapture.Toast(args[i]); }; go.Start(); var end = new Timer { Interval = 13000 }; end.Tick += (s, e) => Application.ExitThread(); end.Start(); Application.Run(); return; }
            { int sb = Array.FindIndex(args, a => a.Equals("--scroll-bench", StringComparison.OrdinalIgnoreCase)); if (sb >= 0 && sb + 1 < args.Length) { Environment.ExitCode = SettingsForm.ScrollBench(args[sb + 1]); return; } }

            { int ib = Array.FindIndex(args, a => a.Equals("--island-bench", StringComparison.OrdinalIgnoreCase)); if (ib >= 0 && ib + 1 < args.Length) { Environment.ExitCode = IslandForm.Bench(args[ib + 1]); return; } }

            // "MacDock.exe --send <file>" (Explorer right-click verb): queue the file for the LocalSend panel in the running dock.
            if (args.Length >= 2 && args[0].Equals("--send", StringComparison.OrdinalIgnoreCase)) { LocalSend.QueueSend(args.Skip(1).ToArray()); return; }

            if (AppPaths.TestProfile != null && args.Length == 4 && args[2] == "--pcmanager-shot") { Environment.ExitCode = PCManagerApp.Shot(args[3]); return; }
            if (AppPaths.TestProfile != null && args.Length == 4 && args[2] == "--launchpad-shot") { Environment.ExitCode = MissionControl.Shot(args[3]); return; }
            if (AppPaths.TestProfile != null) { Environment.ExitCode = WidgetTest.Run(); return; } // widgets alone, on their own files

            // "MacDock.exe --shortcut" (Install.bat): the Start Menu shortcut, so the script needs no PowerShell.
            if (args.Length == 1 && args[0] == "--shortcut")
            {
                try
                {
                    dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    dynamic lnk = sh.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MacDock.lnk"));
                    lnk.TargetPath = Application.ExecutablePath; lnk.WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath); lnk.Save();
                }
                catch (Exception ex) { Log(ex); Environment.ExitCode = 1; }
                return;
            }

            // Launchpad's uninstall: the elevated cleanup step, a read-only report, and the throwaway-app self-test.
            if (args.Length > 1 && args[0] == "--uninstall-cleanup") { Environment.ExitCode = UninstallFlow.Helper(args); return; }
            if (args.Length == 2 && args[0] == "--uninstall-plan") { Environment.ExitCode = UninstallFlow.PlanAll(args[1]); return; }
            if (args.Length == 2 && args[0] == "--uninstall-selftest") { Environment.ExitCode = UninstallFlow.SelfTest(args[1]); return; }
            if (args.Length == 2 && args[0] == "--phone-selftest") { Environment.ExitCode = PhoneLink.SelfTest(args[1]); return; }
            if (args.Length == 2 && args[0] == "--uninstall-alerts") { Environment.ExitCode = UninstallFlow.Alerts(args[1]); return; }

            // "MacDock.exe --quit" asks the running instance to exit for good (used for rebuilds).
            if (args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase) || a.Equals("/quit", StringComparison.OrdinalIgnoreCase)))
            {
                try { System.Threading.EventWaitHandle.OpenExisting("MacDockQuitEvent").Set(); } catch { }
                return;
            }

            if (args.Any(a => a == "--typo-bench")) { var sw0 = Stopwatch.StartNew(); var lines = new List<string>(); Typography.Configure(AppPaths.Config); lines.Add("configure " + sw0.ElapsedMilliseconds); sw0.Restart(); Typography.Text(10f); lines.Add("text " + sw0.ElapsedMilliseconds); sw0.Restart(); Typography.Text(10f, Weight.Semibold); lines.Add("semibold " + sw0.ElapsedMilliseconds); sw0.Restart(); Typography.Text(10f, Weight.Medium); lines.Add("medium " + sw0.ElapsedMilliseconds); sw0.Restart(); var dd = new DockForm(); lines.Add("dockctor " + sw0.ElapsedMilliseconds); File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch", "typobench.txt"), lines); return; }
            { int fb = Array.FindIndex(args, a => a.Equals("--fan-bench", StringComparison.OrdinalIgnoreCase)); if (fb >= 0 && fb + 1 < args.Length) { Environment.ExitCode = DownloadsFan.Bench(args[fb + 1]); return; } }
            if (args.Any(a => a.Equals("--ls-selftest", StringComparison.OrdinalIgnoreCase))) { Environment.ExitCode = LocalSendTest.Run(args); return; }
            if (args.Any(a => a.Equals("--airdrop-selftest", StringComparison.OrdinalIgnoreCase))) { Environment.ExitCode = AirDropTest.Run(); return; }
            Application.ApplicationExit += (s, e) => NekoDrop.Instance.Shutdown();
            if (args.Any(a => a.Equals("--airdrop-probe", StringComparison.OrdinalIgnoreCase))) { Environment.ExitCode = AirDropProbe.Run(); return; }

            // "--wait" (used by Restart): give the previous instance a moment to exit before taking the single-instance lock.
            if (args.Any(a => a.Equals("--wait", StringComparison.OrdinalIgnoreCase))) System.Threading.Thread.Sleep(2500);

            // Self-detach: if launched by anything but explorer/services/Task Scheduler (e.g. a Claude session, whose job object is
            // killed when Claude closes), re-launch through explorer.exe and exit, so the dock is never in Claude's process tree.
            if (!args.Any(a => a.Equals("--detached", StringComparison.OrdinalIgnoreCase)))
            {
                string par = ParentName();
                if (par != "" && par != "explorer.exe" && par != "svchost.exe" && par != "taskeng.exe" && par != "taskhostw.exe" && par != "services.exe" && par != "macdock.exe" && par != "winlogon.exe" && par != "userinit.exe")
                {
                    // Only exit once a detached copy is really up (it takes the single-instance mutex); otherwise keep running here.
                    string self = Application.ExecutablePath;
                    if (File.Exists(self))
                    {
                        if (SpawnDetached(self) && DetachedUp()) { Log("DETACH ok via CreateProcess breakaway"); return; }
                        Log("DETACH failed; running in place");
                    }
                }
            }

            bool created;
            using (new System.Threading.Mutex(true, "MacDockSingleInstance", out created))
            {
                if (!created) return;
                try { DisableProcessWindowsGhosting(); } catch { } // a busy UI thread must never get a "Not responding" ghost that Windows (or a click) can end
                Application.EnableVisualStyles();
                Log("START pid=" + Process.GetCurrentProcess().Id + " parent=" + ParentName() + " args=" + string.Join(" ", args));
                AppDomain.CurrentDomain.ProcessExit += (s, e) => { Log("EXIT (ProcessExit) QuitRequested=" + QuitRequested + " " + Environment.StackTrace); RunHealth.CleanExit(); StageManager.RestoreOnExit(); TaskbarControl.Restore(); };
                RunHealth.Start();
                SettingsStore.Start(); // protect damaged settings and back the others up before anything reads them
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log("UNHANDLED (terminating=" + e.IsTerminating + ") " + e.ExceptionObject);
                System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => Log("UNOBSERVED " + e.Exception);
                Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => Log("SessionEnding reason=" + e.Reason);
System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { var sw = Stopwatch.StartNew(); var df = Control.DefaultFont; Log("DefaultFont warmed in " + sw.ElapsedMilliseconds + " ms"); } catch (Exception ex) { Log(ex); } }); Program.T("main-enter"); Styles.Load(); Theme.Refresh(); Program.T("theme");
                Motion.Refresh();
                Wallpapers.Sync();
try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { } // stay responsive while builds load the PC
            System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.AboveNormal; // the UI thread draws every animation frame: a busy PC or our own background work must not delay one
            try { RegisterApplicationRestart("--wait", 4 | 8); } catch (Exception ex) { Log(ex); } // not after Windows updates or reboots
            // Leave working set sizing to Windows so cold startup pages can be paged out naturally instead of pinning 150 MB.
            SetUi.EnsureAutostart(); Program.T("autostart"); // only applies the choice made in the installer or Settings
Typography.Configure(AppPaths.Config); Program.T("typo");

 T("pre-dock"); var dock = new DockForm(); T("dock-ctor"); try { dock.Show(); Application.DoEvents(); } catch (Exception exs) { Log(exs); } T("dock-shown");
                dock.VisibleChanged += (s0, e0) => { if (dock.Visible) Log("READY dock visible " + (int)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds + " ms after process start"); };
                var quitEvt = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "MacDockQuitEvent");
                new System.Threading.Thread(() =>
                {
                    quitEvt.WaitOne();
                    QuitRequested = true;
                    try { dock.BeginInvoke((Action)(() => Application.Exit())); } catch { }
                }) { IsBackground = true }.Start();
                var bar = new TopBar();
                var island = new IslandForm();
                var spotlight = new Spotlight();
                try { Icon logo = DockForm.LogoIcon(); dock.Icon = logo; bar.Icon = logo; island.Icon = logo; } catch { }

                IslandForm.Enabled = SetCfg.GetBool("island", true);
                IslandForm.EnabledChanged += () => { try { island.BeginInvoke((Action)(() => island.ApplyEnabled())); } catch { } };
                bar.BellClicked += island.TogglePanel;
                bar.PopupOpening += island.ClosePanel;
                bar.SearchClicked += spotlight.Toggle;
                HotkeyHook.Install(spotlight.Toggle, null);

                // macOS-style touchpad gestures (Settings > Touchpad Gestures), read on their own thread.
                try { GestureActions.Start(dock, island.TogglePanel, () => bar.TogglePanel("control")); }
                catch (Exception ex) { Program.Log(ex); }

                // Windows can drop topmost state and move windows around across sleep, unlock and display changes.
                Action reassert = () =>
                {
                    try
                    {
                        if (!dock.IsHandleCreated || dock.IsDisposed) return;
                        dock.BeginInvoke((Action)(() =>
                        {
                            try
                            {
                                // Re-evaluate fullscreen immediately before reasserting so resolution changes when launching
                                // an exclusive-fullscreen game never flash the dock, top bar, or island over the game.
                                Fullscreen.Update(true);
                                dock.Reassert(); bar.Reposition(); island.Reposition();
                                if (!Fullscreen.Active) { DockForm.KeepOnTop(bar); if (IslandForm.Enabled) DockForm.KeepOnTop(island); }
                            }
                            catch (Exception ex) { Program.Log(ex); }
                        }));
                    }
                    catch (Exception ex) { Program.Log(ex); }
                };
                Microsoft.Win32.PowerModeChangedEventHandler onPower = (s, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Resume) reassert(); };
                Microsoft.Win32.SessionSwitchEventHandler onSession = (s, e) =>
                {
                    if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock || e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLogon || e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect || e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteConnect) reassert();
                };
                EventHandler onDisplay = (s, e) => reassert();
                Microsoft.Win32.SystemEvents.PowerModeChanged += onPower;
                Microsoft.Win32.SystemEvents.SessionSwitch += onSession;
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += onDisplay;

                try
                {
                    T("pre-localsend"); LocalSend.EnsureStarted(); T("localsend-started");
                    { var lsT = new Timer { Interval = 4000 }; lsT.Tick += (s3, e3) => { lsT.Stop(); lsT.Dispose(); try { LocalSend.EnsureVerb(); LocalSend.EnsureSendTo(); } catch (Exception ex3) { Log(ex3); } }; lsT.Start(); } // shell integration: after the dock is up
                    LocalSend.WatchSends(id => bar.OpenPanel(id), bar);
                    T("pre-bar"); bar.Show(); T("bar-shown");
                    island.Show(); if (!IslandForm.Enabled) island.ApplyEnabled(); // handle must exist so it can be re-shown live; ApplyEnabled hides it once the handle exists
                    T("island-shown"); Feed.Start(); T("feed-started");
                    Displays.Start(); // monitor list is read in the background and re-read on display changes
                    Panels.WarmControlCenter();
                    var watchdog = new Timer { Interval = 2000 };
                    watchdog.Tick += (s, e) =>
                    {
                        try
                        {
                            if (dock.IsDisposed) return;
                            Fullscreen.Update();
                            if (Fullscreen.Active) return; // a fullscreen app owns the display: leave dock, bar and island hidden
                            if (IslandEntry.IsOpen || IslandSheet.IsOpen || ScreenCapture.Selecting) return; // re-raising would flash over the typing box or the screenshot picker
                            if (!dock.Visible && dock.ShouldBeVisible) { dock.Show(); dock.Reassert(); }
                            else if (dock.Visible && !PopAnim.Busy) DockForm.KeepOnTop(dock);
                            if (!bar.Visible && bar.StaysVisible) bar.Show();
                            if (PopAnim.Busy) return; // re-ordering windows mid-animation delays a frame; the next tick does it
                            DockForm.KeepOnTop(bar);
                            if (IslandForm.Enabled) { if (!island.Visible) island.Show(); DockForm.KeepOnTop(island); }
                        }
                        catch (Exception ex) { Program.Log(ex); }
                    };
                    watchdog.Start();
                    StartStallWatch(dock);
                    // WinForms' Control.DefaultFont looks "Microsoft Sans Serif" up by name: ~5 s on this PC's ~3,600 fonts. The first
                    // TextBox (Settings search) would pay that on the UI thread and freeze the bar, so resolve it once in the background.
                    // (DefaultFont warm-up now starts at main-enter so it overlaps startup work, esp. cold after wake/boot)
                    MissionControl.PrewarmSoon(4000);
                    StageManager.Start();
                    DeskWidgets.Start();
                    TaskMgr.PrewarmFonts(6000);
                    PcAuto.Start();
                    QuickLook.Start();
                    { var obT = new Timer { Interval = 2500 }; obT.Tick += (s4, e4) => { obT.Stop(); obT.Dispose(); OnboardingForm.ShowIfFirstRun(); }; obT.Start(); } // first-run tour, after the dock is up
                    foreach (int ms in new[] { 1500, 3000, 4500, 6000, 8000, 10000, 13000, 16000, 20000, 25000, 30000 }) { var st = new Timer { Interval = ms }; st.Tick += (s2, e2) => { ((Timer)s2).Stop(); MemTrim.Now(true); }; st.Start(); startupTrims.Add(st); }
                    AppDomain.CurrentDomain.UnhandledException += (s, e) => { if (!QuitRequested) Relaunch(); };
 T("run-loop"); RecHotkey.Apply(); CaptureKeys.Apply(); EmojiKeys.Apply(); EmojiSuggest.Apply(); Application.Run(dock);
                }
                catch (Exception ex) { Program.Log(ex); }
                finally
                {
                    Microsoft.Win32.SystemEvents.PowerModeChanged -= onPower;
                    Microsoft.Win32.SystemEvents.SessionSwitch -= onSession;
                    Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= onDisplay;
                    HotkeyHook.Uninstall();
                    bar.Dispose();
                    island.Dispose();
                    spotlight.Dispose();
                    if (!QuitRequested && !TaskbarControl.Handoff) Relaunch(); // closed or crashed without a deliberate Quit (sets the taskbar handoff only on success)
                    TaskbarControl.Restore();
                }
            }
        }

        // Errors go to %LOCALAPPDATA%\MacDock\dock.log instead of a modal dialog.
        // UI-thread stall detector: a background thread posts a ping to the UI thread every 500 ms; if the answer takes >1.2 s it logs "UI STALL" with the duration and the hottest threads' CPU.
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        static Dictionary<int, double> ThreadCpu() { var d = new Dictionary<int, double>(); try { foreach (ProcessThread t in Process.GetCurrentProcess().Threads) try { d[t.Id] = t.TotalProcessorTime.TotalMilliseconds; } catch { } } catch { } return d; }
        static string ThreadDelta(Dictionary<int, double> a, int uiId)
        {
            var b = ThreadCpu(); var l = new List<string>();
            foreach (var kv in b) { double was; a.TryGetValue(kv.Key, out was); double dlt = kv.Value - was; if (dlt >= 200 || kv.Key == uiId) l.Add((kv.Key == uiId ? "UI" : "t" + kv.Key) + "=" + (int)dlt + "ms"); }
            return string.Join(" ", l.ToArray());
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct MemCounters { public uint cb, PageFaultCount; public UIntPtr a, b, c, d, e, f, g, h; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(IntPtr process, out MemCounters c, uint cb);
        static uint PageFaults() { MemCounters m; return K32GetProcessMemoryInfo((IntPtr)(-1), out m, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MemCounters))) ? m.PageFaultCount : 0; }
        static uint faults0;
        static readonly Stopwatch MonoClock = Stopwatch.StartNew();
        static int uiOsThreadId;
        static long lastDiagMs = -10000;
        // Non-intrusive UI thread diagnostics (avoids deprecated/deadlock-prone Thread.Suspend/Resume).
        internal static void DumpUiStack(System.Threading.Thread uiThread)
        {
            long now = MonoClock.ElapsedMilliseconds;
            long prev = System.Threading.Interlocked.Read(ref lastDiagMs);
            if (now - prev < 500) return;
            if (System.Threading.Interlocked.CompareExchange(ref lastDiagMs, now, prev) != prev) return;
            try
            {
                string mk = Mark ?? "";
                string managedState = uiThread != null ? uiThread.ThreadState.ToString() : "unknown";
                int managedId = uiThread != null ? uiThread.ManagedThreadId : -1;
                string osState = "unknown";
                int osId = System.Threading.Thread.VolatileRead(ref uiOsThreadId);
                if (osId != 0)
                {
                    try
                    {
                        foreach (ProcessThread pt in Process.GetCurrentProcess().Threads)
                        {
                            if (pt.Id == osId)
                            {
                                string st = pt.ThreadState.ToString();
                                if (pt.ThreadState == System.Diagnostics.ThreadState.Wait)
                                {
                                    try { st = st + "(" + pt.WaitReason + ")"; } catch { }
                                }
                                double cpuMs = 0;
                                try { cpuMs = pt.TotalProcessorTime.TotalMilliseconds; } catch { }
                                osState = st + " cpu=" + (int)cpuMs + "ms";
                                break;
                            }
                        }
                    }
                    catch { }
                }
                long memMb = GC.GetTotalMemory(false) / (1024 * 1024);
                Log(string.Format("UI STALL diag: mark={0}; managed=#{1}({2}); os=#{3}({4}); DockScan={5}ms; pf={6}; gc={7}/{8}/{9}; mem={10}MB",
                    mk, managedId, managedState, osId, osState, DockScan.RunningMs, PageFaults(),
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), memMb));
            }
            catch (Exception ex) { Log("UI STALL diag unavailable: " + ex.Message); }
        }
        internal static void StartStallWatch(Form ui)
        {
            int uiId = (int)GetCurrentThreadId(); Dictionary<int, double> cpu0 = null;
            System.Threading.Interlocked.Exchange(ref uiOsThreadId, uiId);
            var uiThread = System.Threading.Thread.CurrentThread; long lastDump = -1, dumpedStall = -1;
            var t = new System.Threading.Thread(() =>
            {
                long lastPong = MonoClock.ElapsedMilliseconds, lastLoop = lastPong; bool logged = false; long stallStart = 0;
                var seen = new Dictionary<string, int>(); // breadcrumbs sampled every 500 ms while the UI thread is stuck
                while (true)
                {
                    System.Threading.Thread.Sleep(500);
                    try
                    {
                        if (ui.IsDisposed) return;
                        long sent = MonoClock.ElapsedMilliseconds;
                        // Sleep/hibernate pauses this thread too, so a loop gap >5 s means the PC was suspended: that is not a UI hang. Reset instead of killing the dock on wake.
                        if (sent - lastLoop > 5000) { if (logged) { logged = false; seen.Clear(); } System.Threading.Interlocked.Exchange(ref lastPong, sent); Log("StallWatch: system resume gap " + (sent - lastLoop) + " ms, ignored"); }
                        lastLoop = sent;
                        long pong = System.Threading.Interlocked.Read(ref lastPong);
                        long gap = sent - pong;
                        if (gap > 1200)
                        {
                            if (!logged) { logged = true; stallStart = pong; cpu0 = ThreadCpu(); seen.Clear(); faults0 = PageFaults(); Log("UI STALL begin (no response for " + gap + " ms) last mark=" + Mark + "; DockScan running " + DockScan.RunningMs + " ms"); }
                            // Once per stall past 2 s, at most every 10 s.
                            if (gap > 2000 && dumpedStall != stallStart && (lastDump < 0 || sent - lastDump > 10000)) { dumpedStall = stallStart; lastDump = sent; DumpUiStack(uiThread); }
                            string mk = Mark ?? ""; int c; seen.TryGetValue(mk, out c); seen[mk] = c + 1;
                            // Frozen for a full minute: restart cleanly instead of leaving a dead dock and bar on screen.
                            if (gap > 60000 && !QuitRequested) { Log("UI HUNG 60 s at mark=" + mk + ": restarting"); Relaunch(); try { TaskbarControl.Restore(); } catch { } Process.GetCurrentProcess().Kill(); } if (c == 0 && seen.Count > 1) Log("UI STALL still stuck, now at mark=" + mk);
                        }
                        else if (logged) { logged = false; Log("UI STALL end after ~" + (sent - stallStart) + " ms; page faults " + unchecked(PageFaults() - faults0) + "; cpu: " + ThreadDelta(cpu0, uiId) + "; where: " + string.Join(", ", seen.OrderByDescending(k => k.Value).Take(4).Select(k => k.Key + " x" + k.Value).ToArray())); }
                        ui.BeginInvoke((Action)(() => { System.Threading.Interlocked.Exchange(ref lastPong, MonoClock.ElapsedMilliseconds); }));
                    }
                    catch { }
                }
            });
            t.IsBackground = true; t.Name = "StallWatch"; t.Priority = System.Threading.ThreadPriority.AboveNormal; t.Start();

            // Watchdog: any UI-thread operation over 200 ms is logged with its breadcrumb; past 500 ms also non-intrusive diagnostics.
            var w = new System.Threading.Thread(() =>
            {
                var answered = new System.Threading.ManualResetEventSlim(false); long dumpedAt = -1;
                while (true)
                {
                    System.Threading.Thread.Sleep(150);
                    try
                    {
                        if (ui.IsDisposed) return;
                        if (!ui.IsHandleCreated) continue;
                        answered.Reset(); var sw = Stopwatch.StartNew();
                        ui.BeginInvoke((Action)(() => answered.Set()));
                        if (answered.Wait(200)) continue;
                        string mark = Mark;
                        if (!answered.Wait(300))
                        {
                            long nowMs = MonoClock.ElapsedMilliseconds;
                            if (dumpedAt < 0 || nowMs - dumpedAt > 10000) { dumpedAt = nowMs; DumpUiStack(uiThread); }
                        }
                        answered.Wait(60000);
                        if (sw.ElapsedMilliseconds < 55000) Log("UI SLOW " + sw.ElapsedMilliseconds + " ms mark=" + mark);
                    }
                    catch { }
                }
            });
            w.IsBackground = true; w.Name = "UiWatchdog"; w.Start();
        }

        internal static volatile string Mark = ""; // breadcrumb: where the UI thread last announced itself; the stall detector prints it
        internal static void Slow(string what, Stopwatch sw) { if (sw.ElapsedMilliseconds >= 150) Log("SLOW " + what + " " + sw.ElapsedMilliseconds + " ms"); }
        internal static void T(string what) { try { var p = Process.GetCurrentProcess(); Log("T " + what + " wall=" + (int)(DateTime.Now - p.StartTime).TotalMilliseconds + " cpu=" + (int)p.TotalProcessorTime.TotalMilliseconds); } catch { } }
        internal static void Log(string message)
        {
            Log(new Exception(message));
        }

        internal static void Log(Exception ex)
        {
            try
            {
                string dir = AppPaths.LogDir;
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "dock.log"), DateTime.Now + " " + ex + Environment.NewLine);
            }
            catch { }
        }
    }

    // Leaves evidence when the dock dies without logging: a marker that only a clean exit removes, and memory readings.
    static class RunHealth
    {
        [StructLayout(LayoutKind.Sequential)] struct MemoryStatus { public uint Len, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);
        static readonly string Flag = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"MacDock\running.flag");
        static System.Threading.Timer timer; // held so it is not collected
        static DateTime warned = DateTime.MinValue;

        public static void Start()
        {
            try
            {
                if (File.Exists(Flag)) Program.Log("PREVIOUS RUN ENDED WITHOUT CLEAN EXIT (pid " + File.ReadAllText(Flag).Trim() + ")");
                Directory.CreateDirectory(Path.GetDirectoryName(Flag));
                File.WriteAllText(Flag, Process.GetCurrentProcess().Id.ToString());
            }
            catch (Exception ex) { Program.Log(ex); }
            try { Check(true); timer = new System.Threading.Timer(_ => Check(false), null, 60000, 60000); } catch (Exception ex) { Program.Log(ex); }
        }

        public static void CleanExit() { try { File.Delete(Flag); } catch { } }

        static void Check(bool startup)
        {
            try
            {
                var m = new MemoryStatus(); m.Len = (uint)Marshal.SizeOf(typeof(MemoryStatus));
                if (!GlobalMemoryStatusEx(ref m)) return;
                bool low = m.AvailPage < m.TotalPage / 10 || m.AvailPage < (1UL << 30);
                bool warn = low && (DateTime.UtcNow - warned).TotalMinutes >= 5;
                if (!startup && !warn) return;
                using (var p = Process.GetCurrentProcess())
                {
                    if (startup) Program.Log("MEM commit avail " + (m.AvailPage >> 20) + " of " + (m.TotalPage >> 20) + " MB, phys avail " + (m.AvailPhys >> 20) + " MB, load " + m.Load + "%, private " + (p.PrivateMemorySize64 >> 20) + " MB, working set " + (p.WorkingSet64 >> 20) + " MB");
                    if (warn) { warned = DateTime.UtcNow; Program.Log("MEM PRESSURE commit avail " + (m.AvailPage >> 20) + " MB, phys avail " + (m.AvailPhys >> 20) + " MB, private " + (p.PrivateMemorySize64 >> 20) + " MB"); }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    // Hides the Windows taskbar while the dock runs: turns on auto-hide (so the work area is released)
    // and hides the taskbar windows so hovering the screen edge can't bring it back. Restore() undoes both.
    static class TaskbarControl
    {
        const uint ABM_GETSTATE = 4, ABM_SETSTATE = 10;
        const uint ABS_AUTOHIDE = 1, ABS_ALWAYSONTOP = 2;
        const int SW_HIDE = 0, SW_SHOWNA = 8;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int L, T, R, B; }

        [StructLayout(LayoutKind.Sequential)]
        struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

        static bool hidden;
        static uint previousState = ABS_ALWAYSONTOP;

        public static bool IsHidden { get { return hidden; } }

        // Set when a replacement dock instance is about to start (update / guard relaunch): Restore() then leaves the
        // taskbar hidden so it doesn't flash back for the seconds until the new instance hides it again.
        public static bool Handoff;

        public static void Hide()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;

            if (!hidden)
            {
                APPBARDATA get = NewData(tray);
                previousState = (uint)(ulong)SHAppBarMessage(ABM_GETSTATE, ref get);
                // A previous instance handed the hidden taskbar over: its saved state is the user's real one (the live one is our auto-hide).
                try { uint sv; if (File.Exists(StatePath()) && uint.TryParse(File.ReadAllText(StatePath()).Trim(), out sv)) previousState = sv; } catch { }
                try { File.WriteAllText(StatePath(), previousState.ToString()); } catch { } // survives a kill, so /restore puts the user's real state back
                APPBARDATA set = NewData(tray);
                set.lParam = (IntPtr)(previousState | ABS_AUTOHIDE);
                SHAppBarMessage(ABM_SETSTATE, ref set);
                hidden = true;
            }
            HideWindows();
        }

        // Explorer can bring the taskbar back (e.g. after a restart), so this is called on every refresh.
        public static void EnsureHidden()
        {
            if (hidden) HideWindows();
        }

        // Explorer restarted (TaskbarCreated): the new taskbar forgot auto-hide. Put it back without re-reading the state,
        // so previousState still holds the user's own setting for /restore.
        public static void Reapply()
        {
            if (!hidden) return;
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            APPBARDATA set = NewData(tray);
            set.lParam = (IntPtr)(previousState | ABS_AUTOHIDE);
            SHAppBarMessage(ABM_SETSTATE, ref set);
            HideWindows();
        }

        public static void Restore()
        {
            if (!hidden) return;
            if (Handoff) return; // a new instance takes over; keep it hidden and keep the state file
            hidden = false;

            List<IntPtr> trays = TrayWindows();
            foreach (IntPtr h in trays) NativeMethods.ShowWindowAsync(h, SW_SHOWNA);

            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
            {
                APPBARDATA set = NewData(tray);
                set.lParam = (IntPtr)previousState; // exactly what the user had, including their own auto-hide choice
                SHAppBarMessage(ABM_SETSTATE, ref set);
                // Nudge Explorer asynchronously to re-read taskbar settings without blocking on hung third-party windows.
                foreach (IntPtr th in trays) SendNotifyMessage(th, 0x1A, IntPtr.Zero, "TraySettings");
                try { File.Delete(StatePath()); } catch { }
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SendNotifyMessage(IntPtr h, uint m, IntPtr w, string l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, string l, uint f, uint t, out IntPtr r);
        static string StatePath() { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "taskbar-state.txt"); }

        public static void ForceRestore()
        {
            previousState = ABS_ALWAYSONTOP;
            try { uint v; if (uint.TryParse(File.ReadAllText(StatePath()).Trim(), out v)) previousState = v; } catch { }
            hidden = true;
            Restore();
        }

        static APPBARDATA NewData(IntPtr hwnd)
        {
            var d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = hwnd;
            return d;
        }

        static void HideWindows()
        {
            foreach (IntPtr h in TrayWindows())
                if (NativeMethods.IsWindowVisible(h)) NativeMethods.ShowWindowAsync(h, SW_HIDE);
        }

        static List<IntPtr> TrayWindows()
        {
            var list = new List<IntPtr>();
            IntPtr main = FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);
            IntPtr h = IntPtr.Zero;
            while ((h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) list.Add(h);
            return list;
        }
    }

    static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        // Only GetIcon is used. The void members fill the vtable slots before it.
        [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IImageList
        {
            void Add();
            void ReplaceIcon();
            void SetOverlayImage();
            void Replace();
            void AddMasked();
            void Draw();
            void Remove();
            [PreserveSig] int GetIcon(int i, int flags, ref IntPtr picon);
        }

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        public delegate bool EnumChildProc(IntPtr h, IntPtr lp);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc p, IntPtr lp);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int InternalGetWindowText(IntPtr h, StringBuilder s, int n);
        // Reads the cached title without sending WM_GETTEXTLENGTH, so a frozen app can never freeze the dock. Callers only test for 0.
        public static int GetWindowTextLength(IntPtr h) { var sb = new StringBuilder(2); return InternalGetWindowText(h, sb, 2); }
        [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Win32.RECT r);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
        [DllImport("shell32.dll")] public static extern int SHGetImageList(int listType, ref Guid iid, out IImageList list);
    }

    enum Kind { App, Folder, File, Url, Start, Mission, Launchpad, Trash, Split, Minimized, Widget, AppFolder }

    // One line of dock.txt.
    sealed class Entry
    {
        public int Section;     // 0 = apps, 2 = right-hand section (after ---)
        public string Label;    // optional custom name
        public string Target;
        public string Raw;      // the original line, used to remove it again
        public bool SepBefore;  // a user separator (=== line in dock.txt) sits just before this entry
    }

    sealed class Item
    {
        public Kind Kind;
        public string Target;
        public string Label;
        public Bitmap WinIcon;  // a running web app window's own icon (fallback when no Start-menu icon is found)
        public string Aumid;    // AppUserModelID of the app's window, when running (Store apps, web apps...)
        public Entry Entry;     // null for running apps that are not pinned
        public int Section;     // 0 pinned apps, 1 running-only apps, 2 right-hand section
        public bool SepBefore;
        public bool Div;        // user divider before it, as shown (moves while rearranging)
        public Bitmap Icon;
        // Icon pre-scaled to whole pixel sizes, so a frame blits 1:1 instead of re-filtering the 96px source.
        public Dictionary<int, Bitmap> Scaled = new Dictionary<int, Bitmap>();
        public Bitmap ScaledFrom;
        public void ClearScaled()
        {
            if (Scaled != null)
            {
                foreach (Bitmap sb in Scaled.Values)
                    if (sb != null && !ReferenceEquals(sb, Icon)) sb.Dispose();
                Scaled.Clear();
            }
            ScaledFrom = null;
        }
        public List<IntPtr> Handles = new List<IntPtr>();
        public List<Item> Members; // Split: the app items in the group; AppFolder: its apps
        public Spring ScaleSpring = new Spring(1);
        public double Goal = 1;
        public double BounceHeight, BounceVelocity;      // launch bounce: a ball bouncing on the dock
        public DateTime FocusUntil = DateTime.MinValue, RefocusAt = DateTime.MinValue; // pending focus after a launch
        public DateTime LaunchStart = DateTime.MinValue; // set while an app is launching
        public DateTime RestUntil = DateTime.MinValue;   // short pause between rounds of bounces
        public Spring Shift = new Spring(0);             // horizontal glide when icons trade places
        public RectangleF Rect;

        public double Scale { get { return ScaleSpring.Value; } }
        public bool Bouncing { get { return BounceHeight > 0.01 || BounceVelocity > 0.01; } }

        public string Key { get { return Kind + "|" + Target; } }
    }

    sealed partial class DockForm : Form
    {
        static int BaseSize = 48;       // icon size at rest (px); see docksize.txt
        static double MaxScale = 1.75;  // magnification under the cursor; 1 = off
        // Layout constants in 96-dpi units; Sc is the dock monitor scale (Dpi.Of), so these properties are device pixels.
        internal static float Sc = 1f;
        static int Px(int v) { return (int)Math.Round(v * Sc); }
        static int Gap { get { return Px(Tokens.Space2); } }              // space between icons
        static int BasePx { get { return Px(BaseSize); } }    // icon size at rest in device pixels
        static int GroupGap { get { return Px(Tokens.Space4); } }        // extra space between sections
        static int PadX { get { return Px(Tokens.Space3); } }            // inner padding of the dock pill
        static int PadY { get { return Px(Tokens.Space2); } }
        static int BottomMargin { get { return Px(Tokens.Space2); } }     // space between dock and the bottom of the screen
        static int FormHeight { get { return (int)Math.Ceiling(BasePx * Math.Max(1.0, MaxScale)) + Px(66); } }
        internal static int IconSourcePx { get { return IconSource; } }
        static int IconSource = 96;     // stored icon resolution; FitIconSource raises it so max zoom is never upscaled (blurry at 125%+ DPI)
        // Stored size = largest drawn size (rest size x zoom x DPI), rounded up to 16 and kept within 96..256. True when it changed.
        static bool FitIconSource()
        {
            int need = (int)Math.Ceiling(BaseSize * Sc * Math.Max(1.0, MaxScale));
            need = Math.Max(96, Math.Min(256, (need + 15) / 16 * 16));
            if (need == IconSource) return false;
            IconSource = need;
            return true;
        }

        // Motion. Magnification is a nearly critically damped spring: quick, no wobble. The launch bounce is
        // a ball under gravity that keeps ~55% of its speed on each landing (about three bounces per round).
        const double MagnifyOmega = 26, MagnifyZeta = 0.9;
        const double Gravity = 2600, Restitution = 0.55, MinBounceSpeed = 50;
        const double BounceLaunchSpeed = 322;   // = sqrt(2 * Gravity * 20 px)
        static double LaunchSpeed { get { return Motion.Reduced ? 0 : BounceLaunchSpeed; } } // Reduce Motion: no bounce
        const double LaunchTimeout = 8;         // seconds to keep bouncing if the app never shows a window
        static int PillRadius { get { return Math.Max(Px(10), PillHeightConst / 4); } }  // ~1/4 of bar height (reference)      // rounded-rectangle corners, like the macOS dock
        static int CanvasSlack { get { return Px(260); } }    // extra width so magnified icons never clip

        const int GWL_EXSTYLE = -20;
        const int WS_EX_TOOLWINDOW = 0x80;
        const int WS_EX_APPWINDOW = 0x40000;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_LAYERED = 0x80000;
        const int DWMWA_CLOAKED = 14;
        const int SW_RESTORE = 9, SW_MINIMIZE = 6;
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        const uint SHGFI_SYSICONINDEX = 0x4000;
        const uint SHGFI_USEFILEATTRIBUTES = 0x10;
        const int SHIL_JUMBO = 4;
        const int ILD_TRANSPARENT = 1;
        const byte VK_MENU = 0x12;
        const byte VK_LWIN = 0x5B;
        const uint KEYEVENTF_KEYUP = 0x2;

        static readonly Color LabelFill = Color.FromArgb(190, 28, 28, 32);

        internal static readonly string[] DefaultConfig =
        {
            "# MacDock pins. One item per line. Lines starting with # are ignored.",
            "# Items: apps (.exe/.lnk), folders, files, websites (https://...), ms-settings:, shell: links, [start]",
            "# Use \"Label | target\" to give an item a custom name. A line with --- starts the right-hand section.",
            "# @hide-taskbar on   hides the Windows taskbar while the dock runs (use off to keep it).",
            "@hide-taskbar on",
            "# @font = Family  sets the typeface (Settings > Appearance > Font). Default: Inter.",
            "",
            "[start]",
            "%windir%\\explorer.exe",
            "%ProgramFiles(x86)%\\Microsoft\\Edge\\Application\\msedge.exe",
            "%windir%\\system32\\notepad.exe",
            "%windir%\\system32\\calc.exe",
            "---",
            "Downloads | %USERPROFILE%\\Downloads",
            "Documents | %USERPROFILE%\\Documents",
            "Settings | ms-settings:"
        };

        readonly Timer animTimer = new Timer();
        readonly Timer refreshTimer = new Timer();
        MenuPopup popup; // the open right-click menu, if any
        Item previewItem;
        DateTime lastPreviewClose = DateTime.MinValue;
        int dropIndex = -1;                      // dock item under a file drag in progress (-1 = none)
        DateTime dropSince = DateTime.MaxValue;  // when the drag started resting on dropIndex
        Item dropHot;                            // item highlighted as a valid drop target
        Form preview; // window thumbnails shown while hovering an app with several windows
        DateTime hoverSince = DateTime.UtcNow;
        string hoverMute; // an app that was just clicked shows no hover preview until the pointer leaves it
        Point speedPt; DateTime speedAt = DateTime.UtcNow; bool cursorSlow = true;
        readonly bool tFields0 = TF0(); static bool TF0() { Program.T("fields-before-font"); return true; }
        Font labelFont = Typography.Text(9.5f, Weight.Medium);
        readonly bool tFields = TF();
        static bool TF() { Program.T("fields-after-font"); return true; }
        readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        readonly string configPath = AppPaths.Config;
        static int pillHeight { get { return BasePx + 2 * PadY; } }

        List<Entry> entries = new List<Entry>();
        bool configLoaded;
        bool hideTaskbar = true;
        DateTime configStamp = DateTime.MinValue;
        List<Item> items = new List<Item>();
        RectangleF pillRect;
        int hoverIndex = -1;
        Surface surface;
        readonly FrameClock clock = new FrameClock();
        VsyncDriver vsync;
        bool wasBusy;
        double smoothX = double.NaN; long smoothTk; const double SmoothTau = 0.014;

        // Long press to rearrange: hold still on a pinned icon to pick it up, drag it sideways, release to drop it.
        const int HoldMs = 380, HoldTolerance = 4;
        const double DragScale = 1.15, ShiftOmega = 30, ShiftZeta = 0.85;
        Item pressItem, dragItem;
        Point pressPoint;
        DateTime pressTime;
        double dragX;

        // Slides down out of sight while a fullscreen app is in front (0 = shown, 1 = hidden).
        Spring hideSpring = new Spring(0);
        int fullscreenTick;
        bool hideForApp;
        string[] hideApps = new string[0]; DateTime hideAppsRead = DateTime.MinValue;

        // Per-app hidden mode: @hide-dock-apps=chrome.exe,code.exe in dock.txt auto-hides the dock while one of those apps is in front.
        bool HideForFrontApp()
        {
            try
            {
                if ((DateTime.Now - hideAppsRead).TotalSeconds > 5)
                {
                    hideAppsRead = DateTime.Now;
                    string v = SetCfg.Get("hide-dock-apps");
                    hideApps = string.IsNullOrWhiteSpace(v) ? new string[0] : v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToArray();
                }
                if (hideApps.Length == 0) return false;
                uint pid; NativeMethods.GetWindowThreadProcessId(Win32.GetForegroundWindow(), out pid);
                string exe = ProcessPath(pid);
                if (exe == null) return false;
                string name = System.IO.Path.GetFileName(exe);
                foreach (string a in hideApps) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }
        const double HideOmega = 22, HideZeta = 1.0;
        static float HideDistance { get { return PillHeightConst + BottomMargin + Px(14); } }
        static int PillHeightConst { get { return BasePx + 2 * PadY; } }

        public static DockForm Instance { get; private set; }

        // "Show Dock" and "Auto-hide dock" are kept in dock.txt (@show-dock, @auto-hide-dock).
        internal static bool ShowDockOn = true, AutoHideOn;
        bool dockReserved;
        int dockReservedHeight;

        static void ReadDockSwitches()
        {
            ShowDockOn = true;  // never fully hidden by the "show dock" switch
            // SetCfg.Get caches missing keys as null immediately; do not sleep 500 ms on the UI thread when @auto-hide-dock is unset.
            AutoHideOn = SetCfg.GetBool("auto-hide-dock", false);
        }


        // The centre of the dock icon that belongs to this window's app (screen coordinates), for the genie effect.
        internal bool TryIconCenter(IntPtr hwnd, out Point center)
        {
            center = Point.Empty;
            if (!ShowDockOn || !Visible) return false;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            string exe = ProcessPath(pid);
            Item own = MinimizedDock.On ? items.Find(x => x.Kind == Kind.Minimized && x.Handles.Contains(hwnd)) : null; // its tile first
            if (own != null)
            {
                RectangleF t = own.Rect;
                center = new Point(Left + (int)(t.Left - (float)own.Shift.Value + t.Width / 2), Top + (int)(t.Top + t.Height / 2));
                return true;
            }
            foreach (Item it in items)
            {
                if (it.Handles.Contains(hwnd) || (exe != null && string.Equals(it.Target, exe, StringComparison.OrdinalIgnoreCase)))
                {
                    RectangleF r = it.Rect;
                    center = new Point(Left + (int)(r.Left + r.Width / 2), Top + (int)(r.Top + r.Height / 2));
                    return true;
                }
            }
            return false;
        }

        // A switch changed (Settings, the top bar menu or an edit of dock.txt): apply it now.
        internal void ApplyDockMode()
        {
            ReadDockSwitches(); Program.T("switches");
            animTimer.Interval = 50;
            if (!animTimer.Enabled) animTimer.Start();
            UpdateReservation();
        }

        // With the dock shown and not auto-hiding, its strip is reserved as a bottom appbar so maximized windows stop at
        // its top edge (the top bar does the same at the top). Otherwise the reservation is dropped.
        void UpdateReservation()
        {
            if (ShowDockOn && !AutoHideOn && IsHandleCreated) ReserveBottom();
            else ReleaseBottom();
        }

        // The lowest y a bar panel or menu may reach on a screen: above the dock at its largest (magnified icons too),
        // also while it auto-hides, and never below the work area.
        internal static int ClearBottom(Screen s)
        {
            DockForm d = Instance;
            int bottom = s.WorkingArea.Bottom;
            if (d == null || !ShowDockOn || s.DeviceName != DockScreen.DeviceName) return bottom;
            int baseline = d.hideTaskbar ? s.Bounds.Bottom : bottom + (d.dockReserved ? d.dockReservedHeight : 0);
            int reach = BottomMargin + Math.Max(PillHeightConst, PadY + (int)Math.Ceiling(BasePx * MaxScale));
            return Math.Min(bottom, baseline - reach - Px(Tokens.Space2));
        }

        void ReserveBottom()
        {
            try
            {
                Rectangle screen = DockScreen.Bounds;
                int h = PillHeightConst + BottomMargin + 2;
                var data = new Win32.APPBARDATA();
                data.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
                data.hWnd = Handle;
                if (!dockReserved)
                {
                    data.uCallbackMessage = Win32.RegisterWindowMessage("MacDockDockBar");
                    Win32.SHAppBarMessage(0, ref data); // ABM_NEW
                }
                data.uEdge = 3; // bottom
                data.rc = new Win32.RECT { Left = screen.Left, Top = screen.Bottom - h, Right = screen.Right, Bottom = screen.Bottom };
                Win32.SHAppBarMessage(2, ref data); // ABM_QUERYPOS
                data.rc.Top = data.rc.Bottom - h;
                Win32.SHAppBarMessage(3, ref data); // ABM_SETPOS
                dockReserved = true;
                dockReservedHeight = h;
                DockClamp.SetDock(screen.Bottom - h, screen); DockClamp.Start(); // backstop for apps that ignore the work area
            }
            catch { }
        }

        void ReleaseBottom()
        {
            if (!dockReserved) return;
            dockReserved = false;
            DockClamp.ClearDock();
            var data = new Win32.APPBARDATA();
            data.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
            data.hWnd = Handle;
            Win32.SHAppBarMessage(1, ref data); // ABM_REMOVE
        }

        // Dock size / magnification, kept in docksize.txt ("size=48" / "magnify=1.75").
        static string SizeFile { get { return AppPaths.Setting("docksize.txt"); } }
        static void LoadSize()
        {
            try
            {
                foreach (string line in File.ReadAllLines(SizeFile))
                {
                    string[] kv = line.Split('=');
                    if (kv.Length == 2 && kv[0].Trim() == "monitor") { DockMonitor = kv[1].Trim(); continue; }
                    double v;
                    if (kv.Length != 2 || !double.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) continue;
                    if (kv[0].Trim() == "size") BaseSize = (int)Math.Max(28, Math.Min(88, v));
                    else if (kv[0].Trim() == "magnify") MaxScale = Math.Max(1.0, Math.Min(2.2, v));
                }
            }
            catch { }
        }

        // The display the dock lives on: docksize.txt "monitor=<Screen.DeviceName>" (e.g. \.\DISPLAY2), else the primary one.
        // Dock, its bottom reservation, Mission Control and genie targets all use it.
        internal static string DockMonitor;
        internal static Screen DockScreen
        {
            get
            {
                try
                {
                    if (!string.IsNullOrEmpty(DockMonitor))
                        foreach (Screen s in Screen.AllScreens) if (string.Equals(s.DeviceName, DockMonitor, StringComparison.OrdinalIgnoreCase)) return s;
                }
                catch { }
                return Screen.PrimaryScreen;
            }
        }

        public static int CurrentSize { get { return BaseSize; } }
        public static double CurrentMagnify { get { return MaxScale; } }
        public const int MinSize = 28, MaxSize = 88;
        public const double MinMagnify = 1.0, MaxMagnify = 2.2;
        public void ApplyDockSize(int size, double magnify) { SetDockSize(size, magnify); }

        static void SaveDockSize()
        {
            string sizeLine = "size=" + BaseSize;
            string magnifyLine = "magnify=" + MaxScale.ToString(System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                if (SettingsStore.IsProtected(SizeFile)) return;
                lock (SettingsStore.Gate)
                {
                    var lines = new List<string>();
                    if (File.Exists(SizeFile))
                    {
                        string[] existing = SettingsStore.ReadSettled(SizeFile);
                        if (existing != null) lines.AddRange(existing);
                    }
                    bool hasSize = false, hasMagnify = false;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        string line = lines[i];
                        if (line == null) continue;
                        int eq = line.IndexOf('=');
                        if (eq < 0) continue;
                        string key = line.Substring(0, eq).Trim();
                        if (key == "size")
                        {
                            if (!hasSize) { lines[i] = sizeLine; hasSize = true; }
                            else { lines.RemoveAt(i); i--; }
                        }
                        else if (key == "magnify")
                        {
                            if (!hasMagnify) { lines[i] = magnifyLine; hasMagnify = true; }
                            else { lines.RemoveAt(i); i--; }
                        }
                    }
                    if (!hasSize) lines.Add(sizeLine);
                    if (!hasMagnify) lines.Add(magnifyLine);
                    SettingsStore.WriteLines(SizeFile, lines);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void SetDockSize(int size, double magnify)
        {
            BaseSize = Math.Max(28, Math.Min(88, size));
            MaxScale = Math.Max(1.0, Math.Min(2.2, magnify));
            SaveDockSize();
            Program.Mark = "Activate:closing-preview"; if (preview != null) preview.Close(); Program.Mark = "Activate:preview-closed";
            bool bigger = FitIconSource();
            FitCanvas();
            if (ShowDockOn && !AutoHideOn && IsHandleCreated) ReserveBottom();
            if (bigger && IsHandleCreated) BeginInvoke(new Action(RefreshIcons));
            Invalidate();
        }

        public DockForm()
        {
            Program.T("ctor-enter"); Instance = this;
            AppInfo.Changed = () => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)RebuildSoon); } catch { } };
            LoadSize(); Program.T("loadsize");
            ReadDockSwitches(); Program.T("switches");
            Genie.Install(); Program.T("genie"); // the minimize / restore effect watches for windows being minimized and restored
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            SafeDrop.Attach(this);
            StartPosition = FormStartPosition.Manual;

            // Polls the cursor; idles at 50 ms and speeds up to ~60 fps only while animating.
            animTimer.Interval = 50;
            animTimer.Tick += (s, e) => Step();
            vsync = new VsyncDriver(this, Step); Program.T("vsync");

            refreshTimer.Interval = 2000;
            refreshTimer.Tick += (s, e) => { MinimizedDock.Track(); if (PopAnim.Busy) RebuildSoon(); else RebuildItems(); }; // never mid-animation: it takes ~40 ms
            { var wtick = new Timer { Interval = 1000 }; wtick.Tick += (s, e) => { try { if (Widgets.AnyOn && Widgets.Tick(items)) Redraw(); } catch (Exception ex) { Program.Log(ex); } }; wtick.Start(); } // live widget tiles
            { var warm = new Timer { Interval = 4000 }; warm.Tick += (s, e) => { warm.Stop(); warm.Dispose(); Item fo = items.FirstOrDefault(x => x.Kind == Kind.Folder); if (fo != null) DownloadsFan.Warm(Environment.ExpandEnvironmentVariables(fo.Target)); }; warm.Start(); } // first folder click opens without a cold start
            CaptureCleanup.Start(); // auto delete of old captures
            Saver.Start(); // screensaver idle check
            // Test hook: a line in mac-dock\scratch\click.trigger names a dock item (part of its target); the dock clicks it, like the user would.
            { var trig = new Timer { Interval = 400 }; trig.Tick += (s, e) => { try { string tf = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch", "click.trigger"); if (!File.Exists(tf)) return; string want = File.ReadAllText(tf).Trim(); File.Delete(tf); if (want.StartsWith("@panel:")) { Program.Log("TRIGGER panel " + want.Substring(7)); foreach (var tb in Application.OpenForms.OfType<TopBar>().ToList()) { tb.OpenPanel(want.Substring(7)); break; } return; } if (want.StartsWith("@record")) { Program.Log("TRIGGER " + want); ScreenCapture.RecordTrigger(want); return; } if (want.StartsWith("@screensaver")) { Saver.Trigger(want); return; } if (want.StartsWith("@quicklook:")) { Program.Log("TRIGGER quicklook"); QuickLook.Show(want.Substring(11)); return; } if (want == "@pcmanager") { PCManagerApp.OpenWindow(); return; } if (want == "@calculator") { CalculatorApp.OpenWindow(); return; } if (want == "@reminders") { RemindersApp.OpenWindow(); return; } if (want == "@calendarapp") { CalendarApp.OpenWindow(); return; } if (want == "@notes") { NotesApp.OpenWindow(); return; } if (want == "@stage") { StageManager.Set(!StageManager.On); return; } if (want == "@play") { Program.Log("TRIGGER @play"); MediaFeed.TogglePlayPause(); return; } if (want.StartsWith("@gesture:", StringComparison.OrdinalIgnoreCase)) { Program.Log("TRIGGER " + want); GestureActions.Trigger(want.Substring(9)); return; } if (want.StartsWith("@ccmedia:")) { GlassPanel.MediaTrigger(want.Substring(9)); return; } if (want == "@whatsnew") { WhatsNewForm.Open(); return; } if (want == "@settings-close") { SettingsForm.CloseForTest(); return; } if (want.StartsWith("@settings:")) { Program.Log("TRIGGER settings page " + want.Substring(10)); SettingsForm.ShowSettings(want.Substring(10)); return; } if (want == "@settings") { Program.Log("TRIGGER settings"); SettingsForm.ShowSettings(); Program.Log("TRIGGER settings done"); return; } Item hit = items.FirstOrDefault(x => x.Target != null && x.Target.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0); Program.Log("TRIGGER click " + want + " -> " + (hit == null ? "none" : hit.Target)); if (hit != null) { var tsw = Stopwatch.StartNew(); Activate(hit); Program.Log("TRIGGER activate took " + tsw.ElapsedMilliseconds + " ms"); } } catch (Exception ex) { Program.Log(ex); } }; trig.Start(); }

            Program.T("ctor-a"); LoadConfig(); Program.T("ctor-config");
            ApplyTaskbarSetting(); Program.T("ctor-taskbar");
            IconWorker.Build = BuildIcon; IconWorker.WebFallback = IsWebFallback; IconWorker.Ready = IconReady;
            DockScan.Want(entries.Select(x => x.Target).Concat(FolderTargets())); DockScan.ScanNow(configPath); Program.T("ctor-scan");
            RebuildItems(); Program.T("ctor-rebuild");
            DockScan.Start(this, () => { if (PopAnim.Busy) RebuildSoon(); else RebuildItems(); }); // later scans run in the background and rebuild only when something changed
            animTimer.Start();
            refreshTimer.Start();
        }

        // ---------- keyboard, accessibility, live settings ----------

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        const int HK_TOGGLE = 0xDC01, HK_LEFT = 0xDC02, HK_RIGHT = 0xDC03, HK_ENTER = 0xDC04, HK_ESC = 0xDC05, HK_HOME = 0xDC06, HK_END = 0xDC07, HK_MENU = 0xDC08;
        int kbIndex = -1;
        Point kbCursor;

        // Ctrl+Alt+Shift+D puts the keyboard on the dock: Left/Right/Home/End move, Enter opens, Menu key opens the context menu, Esc leaves.
        void RegisterToggleKey() { try { RegisterHotKey(Handle, HK_TOGGLE, 0x2 | 0x1 | 0x4 | 0x4000, 0x44); } catch { } } // MOD_CONTROL|MOD_ALT|MOD_NOREPEAT, D

        void KbEnter()
        {
            if (items.Count == 0 || !Visible) return;
            NativeMethods.POINT p; NativeMethods.GetCursorPos(out p);
            kbCursor = new Point(p.X, p.Y);
            kbIndex = Math.Max(0, items.FindIndex(i => i.Handles.Count > 0 && false));
            uint[] keys = { 0x25, 0x27, 0x0D, 0x1B, 0x24, 0x23, 0x5D };
            int[] ids = { HK_LEFT, HK_RIGHT, HK_ENTER, HK_ESC, HK_HOME, HK_END, HK_MENU };
            for (int i = 0; i < keys.Length; i++) try { RegisterHotKey(Handle, ids[i], 0x4000, keys[i]); } catch { }
            if (!animTimer.Enabled) animTimer.Start();
            animTimer.Interval = 16;
        }

        void KbExit()
        {
            if (kbIndex < 0) return;
            kbIndex = -1;
            foreach (int id in new[] { HK_LEFT, HK_RIGHT, HK_ENTER, HK_ESC, HK_HOME, HK_END, HK_MENU }) try { UnregisterHotKey(Handle, id); } catch { }
        }

        void KbKey(int id)
        {
            int n = items.Count;
            if (kbIndex < 0 || n == 0) return;
            NativeMethods.POINT p; NativeMethods.GetCursorPos(out p); kbCursor = new Point(p.X, p.Y);
            if (id == HK_LEFT) kbIndex = (kbIndex + n - 1) % n;
            else if (id == HK_RIGHT) kbIndex = (kbIndex + 1) % n;
            else if (id == HK_HOME) kbIndex = 0;
            else if (id == HK_END) kbIndex = n - 1;
            else if (id == HK_ESC) KbExit();
            else if (id == HK_ENTER) { Item it = items[Math.Min(kbIndex, n - 1)]; KbExit(); Activate(it); }
            else if (id == HK_MENU)
            {
                Item it = items[Math.Min(kbIndex, n - 1)];
                KbExit();
                ShowMenu(it, new Point((int)(it.Rect.Left + it.Rect.Width / 2), (int)it.Rect.Top));
            }
            if (!animTimer.Enabled) animTimer.Start();
            animTimer.Interval = 16;
        }

        // Windows colour mode or the animation-effects switch changed: re-read both and repaint everything that is open.
        void OnSystemSettingChanged()
        {
            Motion.Refresh();
            ThemeFade.Switch(Theme.Read()); // redraws everything when light/dark changed
            Wallpapers.Sync();
            Redraw();
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new DockAccessible(this); }

        sealed class DockAccessible : Control.ControlAccessibleObject
        {
            readonly DockForm dock;
            public DockAccessible(DockForm d) : base(d) { dock = d; }
            public override string Name { get { return "Dock"; } set { } }
            public override AccessibleRole Role { get { return AccessibleRole.ToolBar; } }
            public override int GetChildCount() { return dock.items.Count; }
            public override AccessibleObject GetChild(int i) { return i >= 0 && i < dock.items.Count ? new ItemAccessible(this, dock, i) : null; }
        }

        sealed class ItemAccessible : AccessibleObject
        {
            readonly DockAccessible parent; readonly DockForm dock; readonly int index;
            public ItemAccessible(DockAccessible p, DockForm d, int i) { parent = p; dock = d; index = i; }
            Item It { get { return index < dock.items.Count ? dock.items[index] : null; } }
            public override string Name { get { Item it = It; return it == null ? "" : ItemNames.Display(it.Target, it.Label) + (it.Handles.Count > 0 ? ", running" : ""); } set { } }
            public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
            public override AccessibleObject Parent { get { return parent; } }
            public override string DefaultAction { get { return "Open"; } }
            public override void DoDefaultAction() { Item it = It; if (it != null) dock.BeginInvoke(new Action(() => dock.Activate(it))); }
            public override Rectangle Bounds
            {
                get
                {
                    Item it = It; if (it == null) return Rectangle.Empty;
                    RectangleF r = it.Rect;
                    Point tl = dock.PointToScreen(new Point((int)r.Left, (int)r.Top));
                    return new Rectangle(tl.X, tl.Y, (int)r.Width, (int)r.Height);
                }
            }
        }

        // Follows the dock monitor's DPI: layout constants and the label font are rebuilt when it changes.
        void UpdateScale(Rectangle area)
        {
            float s = Dpi.Of(area);
            if (Math.Abs(s - Sc) < 0.001f) return;
            Sc = s;
            if (FitIconSource()) { if (IsHandleCreated) BeginInvoke(new Action(RefreshIcons)); else RefreshIcons(); }
            
            labelFont = Typography.Text(9.5f * Sc, Weight.Medium); // shared cached font: never disposed
            if (dockReserved) UpdateReservation();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x02E0) // WM_DPICHANGED: the window is laid out by FitCanvas, not by the suggested rectangle
            {
                try { VsyncDriver.DisplaysChanged(); FitCanvas(); Redraw(); } catch { }
                return;
            }
            if (m.Msg == 0x0312) { int id = m.WParam.ToInt32(); if (id == HK_TOGGLE) { if (kbIndex >= 0) KbExit(); else KbEnter(); } else KbKey(id); return; }
            if (dockReserved && m.Msg == (int)Win32.RegisterWindowMessage("MacDockDockBar") && IsHandleCreated) { BeginInvoke(new Action(() => PopAnim.WhenStill(UpdateReservation))); } // Search covering the screen sends this mid-animation
            if (m.Msg == 0x001A) { BeginInvoke(new Action(OnSystemSettingChanged)); }
            if (m.Msg == (int)TaskbarCreatedMsg && IsHandleCreated) { BeginInvoke(new Action(OnExplorerRestarted)); }
            base.WndProc(ref m);
        }

        static readonly uint TaskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");

        // Explorer restarted: appbar registrations and the taskbar's auto-hide died with it. Register the dock strip again
        // and hide the taskbar again; a second pass 2 s later covers an Explorer that is still settling.
        void OnExplorerRestarted()
        {
            Program.Log("TaskbarCreated: Explorer restarted, re-registering the dock strip");
            ReassertAfterExplorer();
            var again = new Timer { Interval = 2000 };
            again.Tick += (s, e) => { again.Stop(); again.Dispose(); ReassertAfterExplorer(); };
            again.Start();
        }

        void ReassertAfterExplorer()
        {
            try
            {
                dockReserved = false; // old registration is gone: ABM_NEW again
                if (ShowDockOn && !AutoHideOn) ReserveBottom();
                if (hideTaskbar) TaskbarControl.Reapply();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // Layered = per-pixel alpha (real glass); tool window = hidden from Alt+Tab; no-activate = never steals focus.
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterToggleKey();
            CalculatorKey.Apply();
            UpdateReservation();
            Redraw();
        }

        // ---------- drawing ----------

        // Draws the dock into an ARGB bitmap and hands it to Windows as a layered window.
        // Fully transparent pixels let clicks fall through to whatever is underneath.
        void Redraw()
        {
            if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
            if (surface == null || surface.Width != Width || surface.Height != Height)
            {
                if (surface != null) surface.Dispose();
                surface = new Surface(Width, Height);
            }

            using (Graphics g = surface.Begin())
            {
                DrawDock(g);
            }
            // The live blur is the pill's exact shape, including its slide out of sight.
            RectangleF glass = pillRect; glass.Offset(0, (float)(hideSpring.Value * HideDistance));
            LiveBlur.SetWideAt(this, Left, new GlassShape(RectangleF.Inflate(glass, -0.5f, -0.5f), PillRadius));
            surface.Present(Handle, Left, Top);
        }

        void DrawDock(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Icons are stored at IconSource px and pre-scaled per drawn size (DrawIcon). High-quality bilinear
            // pre-filters when shrinking and costs about half of bicubic, which keeps hover animation light.
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Typography.Prepare(g);
            g.TranslateTransform(0, (float)(hideSpring.Value * HideDistance));

            // Glass pill, same material as the bar and panels: a faint cool tint, a soft sheen that fades
            // downward, and a thin rim that is brightest along the top edge (the specular highlight).
            using (GraphicsPath pill = RoundedRect(pillRect, PillRadius))
            using (var baseFill = new SolidBrush(Color.FromArgb(70, 40, 48, 62))) // translucent tint; nothing sits underneath
            using (var sheen = new LinearGradientBrush(pillRect, Color.FromArgb(38, 255, 255, 255), Color.FromArgb(8, 255, 255, 255), LinearGradientMode.Vertical))
            using (var rimBrush = new LinearGradientBrush(pillRect, Color.FromArgb(96, 255, 255, 255), Color.FromArgb(28, 255, 255, 255), LinearGradientMode.Vertical))
            using (var rim = new Pen(rimBrush, 1f))
            {
                g.FillPath(baseFill, pill);
                g.FillPath(sheen, pill);
                if (!GlassRim.Around(g, pillRect, PillRadius, 1f, Sc)) g.DrawPath(rim, pill);
            }

            using (var dotShadow = new SolidBrush(Color.FromArgb(64, 0, 0, 0)))
            using (var dot = new SolidBrush(Color.FromArgb(238, 255, 255, 255)))
            {
                float sepTop = pillRect.Top + Px(12), sepBot = pillRect.Bottom - Px(12);
                RectangleF sepGradRect = new RectangleF(0, sepTop - 1f, 4f, Math.Max(4f, sepBot - sepTop + 2f));
                using (var sepBrush = new LinearGradientBrush(sepGradRect, Color.FromArgb(14, 255, 255, 255), Color.FromArgb(14, 255, 255, 255), LinearGradientMode.Vertical))
                {
                    sepBrush.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(14, 255, 255, 255), Color.FromArgb(112, 255, 255, 255), Color.FromArgb(112, 255, 255, 255), Color.FromArgb(14, 255, 255, 255) },
                        Positions = new[] { 0f, 0.22f, 0.78f, 1f }
                    };
                    using (var sepPen = new Pen(sepBrush, Math.Max(1f, Sc * 0.95f)))
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            Item it = items[i];

                            if (it.SepBefore && i > 0)
                            {
                                float x = (float)Math.Round(it.Rect.Left - (Gap + GroupGap) / 2f) + 0.5f;
                                g.DrawLine(sepPen, x, sepTop, x, sepBot);
                            }

                            if (it == dragItem) continue; // drawn last, lifted above the others
                            if (it == dropHot || it == combineHot) // file drag resting here: it will take the drop
                            {
                                RectangleF hr = RectangleF.Inflate(it.Rect, Px(5), Px(5));
                                using (GraphicsPath hp = RoundedRect(hr, Px(Tokens.RadiusMd)))
                                using (var hf = new SolidBrush(Color.FromArgb(70, 255, 255, 255)))
                                using (var hb = new Pen(Color.FromArgb(190, 255, 255, 255), 2f))
                                { g.FillPath(hf, hp); g.DrawPath(hb, hp); }
                            }
                            if (it.Kind == Kind.Folder && preview is DownloadsFan && previewItem != null && previewItem.Key == it.Key) DrawFanTile(g, it, ((DownloadsFan)preview).Presence);
                            else DrawIcon(g, it, it.Rect);
                            if (it.Handles.Count > 0 && it.Kind != Kind.Minimized) // running indicator, like the macOS dot
                            {
                                float dSz = Math.Max(4f, 4.2f * Sc);
                                float dx = it.Rect.Left + (it.Rect.Width - dSz) / 2f;
                                float dy = pillRect.Bottom - Math.Max(6f, 6.2f * Sc);
                                g.FillEllipse(dotShadow, dx, dy + 0.6f * Sc, dSz, dSz);
                                g.FillEllipse(dot, dx, dy, dSz, dSz);
                            }
                        }
                    }
                }

                if (dragItem != null)
                {
                    RectangleF r = dragItem.Rect;
                    using (var shadow = new SolidBrush(Color.FromArgb(60, 0, 0, 0)))
                        g.FillEllipse(shadow, r.Left + Px(6), pillRect.Bottom - PadY - Px(2), r.Width - Px(12), Px(8));
                    if (combineHot != null) r = new RectangleF(r.Left + r.Width * 0.15f, r.Top, r.Width * 0.7f, r.Height * 0.7f); // shows the target underneath
                    DrawIcon(g, dragItem, r);
                }
            }

            if (hoverIndex >= 0 && hoverIndex < items.Count)
            {
                Item it = items[hoverIndex];
                string shown = Typography.Safe(AppLanguage.Text(ItemNames.Display(it.Target, it.Label)));
                Font tipFont = Typography.FontFor(labelFont, shown);
                SizeF size = g.MeasureString(shown, tipFont, 520, StringFormat.GenericTypographic);
                float cx = it.Rect.Left + it.Rect.Width / 2f;
                float w = (float)Math.Ceiling(size.Width) + Px(22), h = Px(25);
                float x = (float)Math.Round(Math.Max(4f, Math.Min(Width - w - 4f, cx - w / 2f)));
                float y = (float)Math.Round(it.Rect.Top - h - Px(12));
                float rTip = Px(7), arrowW = 5.5f * Sc, arrowH = 5.5f * Sc;
                float ax = Math.Max(x + rTip + arrowW + 1f, Math.Min(x + w - rTip - arrowW - 1f, cx));
                using (GraphicsPath tipPath = BuildTooltipPath(new RectangleF(x, y, w, h), rTip, ax, arrowW, arrowH))
                using (GraphicsPath shPath = BuildTooltipPath(new RectangleF(x, y + 1.5f * Sc, w, h), rTip, ax, arrowW, arrowH))
                using (var shBrush = new SolidBrush(Color.FromArgb(46, 0, 0, 0)))
                using (var fillBrush = new SolidBrush(Color.FromArgb(216, 30, 32, 38)))
                using (var rimPen = new Pen(Color.FromArgb(58, 255, 255, 255), 1f))
                {
                    g.FillPath(shBrush, shPath);
                    g.FillPath(fillBrush, tipPath);
                    g.DrawPath(rimPen, tipPath);
                }
                using (var tb = new SolidBrush(Color.FromArgb(250, 248, 250, 255)))
                    g.DrawStringAA(shown, tipFont, tb, new RectangleF(x, y, w, h), Typography.Format(StringAlignment.Center));
            }
        }

        // Single closed contour for the macOS Dock tooltip capsule + bottom pointer triangle (no double-alpha seam).
        static GraphicsPath BuildTooltipPath(RectangleF r, float radius, float arrowX, float arrowHalfW, float arrowH)
        {
            var p = new GraphicsPath();
            float d = Math.Max(2f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddLine(r.Right - d / 2f, r.Bottom, arrowX + arrowHalfW, r.Bottom);
            p.AddLine(arrowX + arrowHalfW, r.Bottom, arrowX, r.Bottom + arrowH);
            p.AddLine(arrowX, r.Bottom + arrowH, arrowX - arrowHalfW, r.Bottom);
            p.AddLine(arrowX - arrowHalfW, r.Bottom, r.Left + d / 2f, r.Bottom);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // While a folder's fan is open its dock slot turns into a dark tile with a chevron (click it to fold the fan back);
        // the chevron nudges down and up as a hint.
        void DrawFanTile(Graphics g, Item it, double k)
        {
            if (k < 0.98) DrawIcon(g, it, it.Rect); // the folder shows through while the tile fades and scales in or out
            RectangleF r = it.Rect;
            if (k <= 0.01) return;
            float sc = (float)(0.55 + 0.45 * k); r = new RectangleF(r.Left + r.Width * (1 - sc) / 2, r.Top + r.Height * (1 - sc) / 2, r.Width * sc, r.Height * sc);
            int a = (int)(255 * k);
            float bob = (float)Math.Sin(Environment.TickCount / 260.0) * 1.6f * (r.Width / 64f);
            using (GraphicsPath tp = RoundedRect(RectangleF.Inflate(r, -Px(3), -Px(3)), Px(Tokens.RadiusMd)))
            using (var fill = new SolidBrush(Color.FromArgb(235 * a / 255, 40, 40, 44)))
            using (var edge = new Pen(Color.FromArgb(60 * a / 255, 255, 255, 255), 1f))
            { g.FillPath(fill, tp); if (!GlassRim.Around(g, RectangleF.Inflate(r, -Px(3), -Px(3)), Px(Tokens.RadiusMd), a / 255f, Sc)) g.DrawPath(edge, tp); }
            float cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2 + bob, w = r.Width * 0.14f;
            using (var pen = new Pen(Color.FromArgb(245 * a / 255, 255, 255, 255), Math.Max(2f, r.Width * 0.055f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - w, cy - w * 0.5f), new PointF(cx, cy + w * 0.5f), new PointF(cx + w, cy - w * 0.5f) });
        }

        void DrawIcon(Graphics g, Item it, RectangleF r)
        {
            if (it.Kind == Kind.Minimized && it.Handles.Count > 0 && MinimizedDock.Hidden(it.Handles[0])) return; // its window is flying
            int sz = (int)Math.Round(Math.Min(r.Width, r.Height));
            Bitmap icon = it.Kind == Kind.Minimized || it.Kind == Kind.Widget ? it.Icon : IconGlass.Of(it.Icon); // window pictures and widgets keep their look
            if (icon == null || sz < 4 || sz > 320) { if (icon != null) g.DrawImage(icon, r); return; }
            if (it.ScaledFrom != icon) { it.ClearScaled(); it.ScaledFrom = icon; }
            Bitmap b;
            if (!it.Scaled.TryGetValue(sz, out b))
            {
                if (it.Scaled.Count > 64) { it.ClearScaled(); it.ScaledFrom = icon; }
                b = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                using (Graphics bg = Graphics.FromImage(b))
                {
                    bg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    bg.DrawImage(icon, new Rectangle(0, 0, sz, sz));
                }
                it.Scaled[sz] = b;
            }
            g.DrawImage(b, new Rectangle((int)Math.Round(r.Left + (r.Width - sz) / 2f), (int)Math.Round(r.Top + (r.Height - sz) / 2f), sz, sz));
        }

        static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ---------- animation and layout ----------

        // Auto-hide: the dock slides away while a normal app window is in front, and comes back when the cursor
        // rests on the bottom 3 px of the screen (about 150 ms) or while it stays over the dock. The cursor is
        // polled here, so the reveal works even while the dock window is hidden.
        bool revealed;
        DateTime edgeSince = DateTime.MaxValue, leftSince = DateTime.MaxValue;

        bool AutoHideAway()
        {
            if (!Fullscreen.AppInFront) { revealed = false; edgeSince = leftSince = DateTime.MaxValue; return false; }

            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            Rectangle screen = Screen.FromPoint(new Point(p.X, p.Y)).Bounds;
            Rectangle dockScreen = Screen.FromHandle(Handle).Bounds;
            bool onDockScreen = screen == dockScreen;

            bool held = (Control.MouseButtons & (MouseButtons.Left | MouseButtons.Right)) != 0 && pressItem == null && dragItem == null && popup == null; // resizing a window must not reveal the dock
            bool atEdge = onDockScreen && !held && p.Y >= dockScreen.Bottom - 3; // thin strip at the very bottom pixel rows, so app controls just above it never trigger
            if (atEdge)
            {
                if (edgeSince == DateTime.MaxValue) edgeSince = DateTime.Now;
                else if ((DateTime.Now - edgeSince).TotalMilliseconds >= 150) revealed = true;
            }
            else edgeSince = DateTime.MaxValue;

            if (revealed)
            {
                // Stay while the cursor is over the pill (or the dock is being used), release when it leaves.
                bool over = onDockScreen && p.X >= Left && p.X < Left + Width && p.Y >= Top + pillRect.Top - 8;
                if (over || atEdge || dragItem != null || pressItem != null || popup != null || preview is AppFolderPopup || PinnedPreview) leftSince = DateTime.MaxValue;
                else if (leftSince == DateTime.MaxValue) leftSince = DateTime.Now;
                else if ((DateTime.Now - leftSince).TotalMilliseconds >= 400) { revealed = false; leftSince = DateTime.MaxValue; } // short grace before sliding away
            }
            return !revealed;
        }

        // Runs each tick: reads the cursor, eases each icon toward its target size, and redraws only when something moved.
        void Step()
        {
            if (hideTaskbar) TaskbarControl.EnsureHidden(); // Explorer can re-show it at any time

            // Dock switched off and already out of sight: nothing to poll, draw or react to until it is switched on again.
            if (!ShowDockOn && !Visible)
            {
                if (vsync.Active) vsync.Sleep();
                animTimer.Interval = 250;
                return;
            }

            if (++fullscreenTick % 5 == 0) Fullscreen.Update(); // ~4 times a second is plenty
            if (fullscreenTick % 5 == 0) hideForApp = HideForFrontApp();
            bool autoAway = !ShowDockOn || ((AutoHideOn || hideForApp) && AutoHideAway()); // auto-hide polls the cursor; off, it costs nothing
            bool away = Fullscreen.Active || autoAway;

            if (!Visible)
            {
                if (vsync.Active) { vsync.Sleep(); animTimer.Interval = 50; if (!animTimer.Enabled) animTimer.Start(); }
                if (!away)
                {
                    wasBusy = false;
                    LayoutItems();
                    Redraw();     // render fresh frame before showing so Windows never flashes stale content
                    Show();       // fullscreen ended: reappear, sliding up from below
                    UpdateReservation(); // a hidden window can't hold the reserved strip, so take it again now
                }
                return;
            }

            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            Point local = PointToClient(new Point(p.X, p.Y));

            // Long press: holding still on a pinned icon picks it up; moving before the hold finishes cancels it.
            if (pressItem != null)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0) pressItem = null;
                else if (dragItem == null)
                {
                    bool still = Math.Abs(local.X - pressPoint.X) + Math.Abs(local.Y - pressPoint.Y) <= HoldTolerance;
                    if (!still) BeginDrag(pressItem); // drag immediately, like macOS; no long press needed
                    else if ((DateTime.Now - pressTime).TotalMilliseconds >= HoldMs) BeginDrag(pressItem);
                }
            }
            if (dragItem != null && (Control.MouseButtons & MouseButtons.Left) == 0) EndDrag(); // the release never reached the dock
            if (dragItem != null)
            {
                dragX = local.X;
                ContinueDrag();
                UpdateCombine();
            }

            int n = items.Count;
            double[] ones = new double[n];
            for (int i = 0; i < n; i++) ones[i] = 1;
            float baseTotal;
            float[] baseX = Row(ones, out baseTotal);
            float baseLeft = (Width - (baseTotal + 2 * PadX)) / 2f + PadX;
            if (kbIndex >= 0)
            {
                if (kbIndex >= n || p.X != kbCursor.X || p.Y != kbCursor.Y) KbExit(); // moving the mouse hands control back
                else local = new Point((int)(baseLeft + baseX[kbIndex] + BasePx / 2.0), (int)pillRect.Top + 1);
            }

            // A button held that the dock didn't start (resizing/moving a window, dragging a selection) must not wake the dock:
            // no magnify, no window-preview popup while the cursor passes over it.
            bool foreignPress = (Control.MouseButtons & (MouseButtons.Left | MouseButtons.Right)) != 0 && pressItem == null && dragItem == null && dropIndex < 0 && popup == null;
            // Entering needs the cursor near the pill (app controls just above must not wake the dock); once icons are magnified the full height keeps them hoverable.
            bool magnified = false;
            for (int i = 0; i < n; i++) if (items[i].Scale > 1.02) { magnified = true; break; }
            bool nearDock = !away && !foreignPress && hideSpring.Value < 0.05 && ClientRectangle.Contains(local) && local.Y >= pillRect.Top - (magnified ? (MaxScale - 1) * BasePx + 4 : 6);
            // Magnify follows a time-based low-pass of the cursor X (sub-pixel, frame-rate independent) so integer
            // cursor steps and uneven frame gaps don't show up as stepping in the icon sizes. Hover uses the raw X.
            long nowTk = System.Diagnostics.Stopwatch.GetTimestamp();
            double sdt = smoothTk == 0 ? 1 : Math.Min(0.05, (nowTk - smoothTk) / (double)System.Diagnostics.Stopwatch.Frequency);
            smoothTk = nowTk;
            if (!nearDock || Motion.Reduced || double.IsNaN(smoothX) || Math.Abs(smoothX - local.X) > BasePx * 4) smoothX = local.X;
            else smoothX += (local.X - smoothX) * (1 - Math.Exp(-sdt / SmoothTau));
            bool smoothBusy = nearDock && Math.Abs(smoothX - local.X) > 0.05;
            if (!smoothBusy) smoothX = local.X;
            int hover = -1;
            for (int i = 0; i < n; i++)
            {
                double center = baseLeft + baseX[i] + BasePx / 2.0;
                double dist = Math.Abs(smoothX - center);
                double t = dist / (BasePx * 2.2);
                if (dragItem != null) items[i].Goal = items[i] == dragItem ? DragScale : 1; // no magnifying while rearranging
                else items[i].Goal = nearDock && t < 1 ? 1 + (MaxScale - 1) * Math.Pow(Math.Cos(t * Math.PI / 2), 2) : 1;
                if (dragItem == null && nearDock && Math.Abs(local.X - center) < BasePx / 2.0) hover = i;
            }

            double dt;
            if (wasBusy) dt = vsync.Frame(clock.Next());
            else { clock.Reset(); dt = vsync.Dt; } // first frame after idling

            bool busy = false;
            foreach (Item it in items)
            {
                if (!Motion.Reduced && !it.ScaleSpring.IsSettled(it.Goal))
                {
                    it.ScaleSpring.Step(it.Goal, MagnifyOmega, MagnifyZeta, dt);
                    busy = true;
                }
                else it.ScaleSpring.Snap(it.Goal);

                if (Math.Abs(it.Shift.Value) > 0.3 || Math.Abs(it.Shift.Velocity) > 0.3)
                {
                    it.Shift.Step(0, ShiftOmega, ShiftZeta, dt); // icons glide into the gap left by a rearranged neighbour
                    busy = true;
                }
                else it.Shift.Snap(0);

                if (StepBounce(it, dt)) busy = true;
            }
            if (dragItem != null || smoothBusy) busy = true; // follow the cursor every frame
            if (preview is DownloadsFan) busy = true; // the folder tile fades and bobs with the fan

            double hideTarget = away ? 1 : 0;
            if (!hideSpring.IsSettled(hideTarget, 0.003))
            {
                hideSpring.Step(hideTarget, HideOmega, HideZeta, dt);
                busy = true;
            }
            else hideSpring.Snap(hideTarget);
            wasBusy = busy;

            // Cursor speed gate: under 4 px over the last ~80 ms counts as resting; fast sweeps restart the hover delay.
            if ((DateTime.UtcNow - speedAt).TotalMilliseconds >= 80)
            {
                cursorSlow = Math.Abs(local.X - speedPt.X) + Math.Abs(local.Y - speedPt.Y) < 4;
                speedPt = local; speedAt = DateTime.UtcNow;
                if (!cursorSlow) hoverSince = DateTime.UtcNow;
            }
            bool hoverChanged = hover != hoverIndex;
            hoverIndex = hover;
            if (hoverChanged) { hoverMute = null; hoverSince = DateTime.UtcNow; if (hover >= 0 && hover < items.Count && items[hover].Kind == Kind.Folder) DownloadsFan.Prefetch(Environment.ExpandEnvironmentVariables(items[hover].Target)); }
            // Moving straight from one icon to the next swaps the popup at once (no dwell, no gap); the old one closes
            // in the same tick the new one opens, so nothing flashes in between.
            if (dropIndex >= 0 && dropIndex < items.Count && popup == null && dragItem == null)
            {
                // A file drag is resting on an icon: after ~600 ms an app's window strip springs open.
                Item di = items[dropIndex];
                if (preview != null && (previewItem == null || previewItem.Key != di.Key)) preview.Close();
                else if (preview == null && di.Kind == Kind.App && di.Handles.Count > 0 && (DateTime.UtcNow - dropSince).TotalMilliseconds >= 600)
                    ShowPreview(di);
            }
            else if (dropIndex >= 0) { }
            else if (hover >= 0 && preview != null && (previewItem == null || previewItem.Key != items[hover].Key) && !(preview is DownloadsFan && ((DownloadsFan)preview).Pinned) && !(preview is AppFolderPopup) && !PinnedPreview && popup == null && dragItem == null)
            {
                var old = preview as WindowPreview;
                if (old == null) { preview.Close(); if (HoverOpens(items[hover])) ShowPreview(items[hover]); }
                else
                {
                    // Windows: the card moves straight to the next app, or fades out over an icon with nothing to show.
                    preview = null;
                    if (HoverOpens(items[hover])) ShowPreview(items[hover], old);
                    if (!(preview is WindowPreview) && !old.IsDisposed) old.Dismiss();
                }
            }
            else if (hover >= 0 && preview == null && popup == null && dragItem == null && pressItem == null &&
                     ((DateTime.UtcNow - hoverSince).TotalMilliseconds > (items[hover].Kind == Kind.Folder ? 120 : SystemInformation.MouseHoverTime) || (DateTime.UtcNow - lastPreviewClose).TotalMilliseconds < 120) && cursorSlow && items[hover].Key != hoverMute)
                { if (HoverOpens(items[hover])) ShowPreview(items[hover]); else hoverSince = DateTime.MaxValue; }
            LayoutItems();

            if (busy || hoverChanged) Redraw();
            if (away && hideSpring.Value >= 0.999)
            {
                Hide(); // fully out of sight: stop drawing and stop catching clicks
            }
            if (busy)
            {
                if (!vsync.Active) { animTimer.Stop(); vsync.Wake(); } // motion: one step per display refresh, no timer
            }
            else
            {
                if (vsync.Active) vsync.Sleep();
                animTimer.Interval = 50;
                if (!animTimer.Enabled) animTimer.Start();
            }
        }

        // Bouncing ball. While an app is launching, rounds of bounces repeat until its window appears.
        bool StepBounce(Item it, double dt)
        {
            if (it.LaunchStart != DateTime.MinValue)
            {
                bool finished = it.Handles.Count > 0 || (DateTime.Now - it.LaunchStart).TotalSeconds > LaunchTimeout;
                if (finished)
                {
                    it.LaunchStart = DateTime.MinValue;
                }
                else if (!it.Bouncing && DateTime.Now >= it.RestUntil) it.BounceVelocity = LaunchSpeed;
            }

            // Launched app: once its window shows up (possibly long after the bounce gives up) force it to the front, then
            // re-assert shortly after in case focus was stolen back.
            bool focusPending = false;
            if (it.FocusUntil != DateTime.MinValue)
            {
                if (DateTime.Now > it.FocusUntil) it.FocusUntil = DateTime.MinValue;
                else
                {
                    IntPtr lh = IntPtr.Zero;
                    foreach (IntPtr h in it.Handles) if (NativeMethods.IsWindow(h)) { lh = h; break; }
                    if (lh != IntPtr.Zero)
                    {
                        it.FocusUntil = DateTime.MinValue;
                        FocusWindow(lh);
                        it.RefocusAt = DateTime.Now.AddMilliseconds(300);
                    }
                    else focusPending = true;
                }
            }
            if (it.RefocusAt != DateTime.MinValue)
            {
                if (DateTime.Now >= it.RefocusAt)
                {
                    it.RefocusAt = DateTime.MinValue;
                    foreach (IntPtr h in it.Handles)
                        if (NativeMethods.IsWindow(h))
                        {
                            IntPtr fg = Win32.GetForegroundWindow();
                            if (fg != h && GetAncestor(fg, 3) != h) FocusWindow(h);
                            break;
                        }
                }
                else focusPending = true;
            }

            if (!it.Bouncing)
            {
                it.BounceHeight = 0;
                it.BounceVelocity = 0;
                return it.LaunchStart != DateTime.MinValue || focusPending; // keep ticking while waiting for the next round
            }

            it.BounceHeight += (it.BounceVelocity - 0.5 * Gravity * dt) * dt; // exact arc: same height at every refresh rate
            it.BounceVelocity -= Gravity * dt;
            if (it.BounceHeight <= 0)
            {
                double impact = Math.Sqrt(Math.Max(0, it.BounceVelocity * it.BounceVelocity + 2 * Gravity * it.BounceHeight));
                it.BounceHeight = 0;
                it.BounceVelocity = impact * Restitution;
                if (it.BounceVelocity < MinBounceSpeed)
                {
                    it.BounceVelocity = 0;
                    it.RestUntil = DateTime.Now.AddMilliseconds(180);
                }
            }
            return true;
        }

        // Lays items out in a row centered in the pill. Scaled icons grow from the bottom and push neighbors aside.
        float[] Row(double[] scales, out float total)
        {
            var xs = new float[scales.Length];
            float x = 0;
            for (int i = 0; i < scales.Length; i++)
            {
                xs[i] = x;
                x += (float)(BasePx * scales[i]);
                if (i < scales.Length - 1)
                    x += Gap + (items[i + 1].SepBefore ? GroupGap : 0);
            }
            total = x;
            return xs;
        }

        void LayoutItems()
        {
            int n = items.Count;
            var scales = new double[n];
            for (int i = 0; i < n; i++) scales[i] = items[i].Scale;

            float total;
            float[] xs = Row(scales, out total);
            float pillWidth = Math.Max(BasePx, total) + 2 * PadX;
            float left = (Width - pillWidth) / 2f;
            pillRect = new RectangleF(left, Height - BottomMargin - pillHeight, pillWidth, pillHeight);

            float baseline = pillRect.Bottom - PadY;
            for (int i = 0; i < n; i++)
            {
                Item it = items[i];
                float size = (float)(BasePx * it.Scale);
                it.Rect = new RectangleF(left + PadX + xs[i] + (float)it.Shift.Value, baseline - size - (float)it.BounceHeight, size, size);
            }

            // The picked-up icon follows the cursor, lifted a little, and stays inside the pill.
            if (dragItem != null && items.Contains(dragItem))
            {
                float size = (float)(BasePx * dragItem.Scale);
                float cx = Math.Max(pillRect.Left + size / 2, Math.Min(pillRect.Right - size / 2, (float)dragX));
                dragItem.Rect = new RectangleF(cx - size / 2, baseline - size - 12, size, size);
            }
        }

        // ---------- rearranging ----------

        void BeginDrag(Item item)
        {
            if (preview != null) preview.Close(); // no card or fan left floating over a rearrange
            tailDiv = false;
            dragHome = item.Section;
            dragNew = item.Entry == null;
            if (dragNew) // a stand-in pin, written to dock.txt only if the icon is dropped among the pins
            {
                string line = item.Kind == Kind.Widget ? "[widget:" + item.Target.Substring(7) + "]" : item.Kind == Kind.Trash ? RecycleBin.Target : item.Target;
                item.Entry = new Entry { Section = item.Section, Target = line, Raw = line };
            }
            NoteLocked();
            dragItem = item;
            pressItem = null;
            hoverIndex = -1;
            dragX = item.Rect.Left + item.Rect.Width / 2;
            animTimer.Interval = 16;
        }

        // Moves the dragged icon past neighbours in its own section. A user divider is a step of its own: the icon
        // crosses it first, so it can be dropped on either side of the line.
        void ContinueDrag()
        {
            for (int guard = 0; guard < 200; guard++)
            {
                int k = items.IndexOf(dragItem);
                if (k < 0) return;
                Item d = dragItem;
                Item l = k > 0 && items[k - 1].Section == d.Section ? items[k - 1] : null;
                Item r = k < items.Count - 1 && items[k + 1].Section == d.Section ? items[k + 1] : null;
                float half = (Gap + GroupGap) / 2f;
                // The icon to trade places with: locked ones are stepped over.
                Item lu = items.Take(k).LastOrDefault(x => x.Section == d.Section && !lockedAt.ContainsKey(x));
                Item ru = items.Skip(k + 1).FirstOrDefault(x => x.Section == d.Section && !lockedAt.ContainsKey(x));

                if (l != null && d.Div && dragX < SlotLeft(l) + l.Rect.Width + half)
                    Rearrange(() => { d.Div = false; if (r != null) r.Div = true; else tailDiv = true; });
                else if (lu != null && !d.Div && dragX < SwapEdge(lu, true))
                    Rearrange(() => { tailDiv = false; d.Div = lu.Div; lu.Div = false; int i = items.IndexOf(lu); items[k] = lu; items[i] = d; });
                else if (r != null && r.Div && dragX > SlotLeft(r) - half)
                    Rearrange(() => { d.Div = true; r.Div = false; });
                else if (r == null && l != null && tailDiv && dragX > SlotLeft(l) + l.Rect.Width + Gap + GroupGap + d.Rect.Width / 2)
                    Rearrange(() => { d.Div = true; tailDiv = false; });
                else if (ru != null && !r.Div && dragX > SwapEdge(ru, false))
                    Rearrange(() => { ru.Div = d.Div; d.Div = false; int i = items.IndexOf(ru); items[k] = ru; items[i] = d; });
                else if (!CrossSides(d, lu, ru)) return;
            }
        }

        bool tailDiv; // the dragged icon crossed the divider in front of the last slot of its section
        int dragHome; bool dragNew; // the group the dragged icon came from; whether it had no line in dock.txt yet

        // Left to right on screen: pinned apps, running apps, right-hand side, widgets, minimized windows and Trash.
        static int Rank(int section) { return section == 4 ? 3 : section == 3 ? 4 : section; }

        // The icon is at the end of its group: move it on to the next one. Pins live in the pinned apps (0) or the
        // right-hand side (2); a running app, widget or Trash can also go back to the group it came from.
        bool CrossSides(Item d, Item l, Item r)
        {
            if (r == null)
            {
                int to = d.Section == 0 ? (dragHome == 1 ? 1 : 2) : d.Section == 1 ? 2 : d.Section == 2 && Rank(dragHome) > 2 ? dragHome : -1;
                if (to >= 0 && TryCross(d, to, true)) return true;
            }
            if (l == null)
            {
                int to = d.Section == 2 ? (dragHome == 1 ? 1 : 0) : d.Section == 1 ? 0 : d.Section == dragHome && Rank(dragHome) > 2 ? 2 : -1;
                if (to >= 0 && TryCross(d, to, false)) return true;
            }
            return false;
        }

        bool TryCross(Item d, int to, bool right)
        {
            Func<Item, bool> before = x => right ? Rank(x.Section) < Rank(to) : Rank(x.Section) <= Rank(to);
            int k = items.Take(items.IndexOf(d)).Count(x => !lockedAt.ContainsKey(x)); // locked icons don't count
            List<Item> others = items.Where(x => x != d && !lockedAt.ContainsKey(x)).ToList();
            int at = others.Count(before); // where it lands
            int skipped = right ? at - k : k - at; // icons of another group in between, e.g. the running apps
            float edge;
            if (skipped > 0)
            {
                Item a = others[right ? k : at], z = others[right ? at - 1 : k - 1];
                edge = (SlotLeft(a) + SlotLeft(z) + z.Rect.Width) / 2f; // the cursor only has to pass their middle
            }
            else if (right)
            {
                if (at < others.Count) edge = SlotLeft(others[at]);
                else if (k > 0) edge = SlotLeft(others[k - 1]) + 2 * others[k - 1].Rect.Width + Gap + GroupGap;
                else return false;
            }
            else
            {
                if (k == 0) return false;
                edge = SlotLeft(others[k - 1]) + others[k - 1].Rect.Width;
            }
            if (right ? dragX <= edge : dragX >= edge) return false;
            Rearrange(() => { items.Remove(d); d.Section = to; d.Div = tailDiv = false; items.Insert(items.Count(before), d); });
            return true;
        }
        // Position without the glide offset, so an icon that is still sliding can't flip the order back and forth.
        float SlotLeft(Item it) { return it.Rect.Left - (float)it.Shift.Value; }

        void Rearrange(Action change)
        {
            var before = new Dictionary<Item, float>();
            foreach (Item it in items) before[it] = it.Rect.Left;

            change();
            PinLocked();
            for (int i = 0; i < items.Count; i++) items[i].SepBefore = i > 0 && (items[i - 1].Section != items[i].Section || items[i].Div);
            LayoutItems();

            // Neighbours keep their on-screen position for a moment and then glide into their new slot.
            foreach (Item it in items)
                if (it != dragItem) it.Shift.Value += before[it] - it.Rect.Left;
            LayoutItems(); // Rect must include the new offsets, or SlotLeft is off by a slot until the next frame
        }

        void EndDrag()
        {
            Item moved = dragItem;
            dragItem = null;
            pressItem = null;
            Item into = combineHot;
            combineHot = combineCandidate = null;
            if (moved == null) return;
            if (into != null && moved.Entry != null && into.Entry != null) { Combine(moved, into); animTimer.Interval = 16; return; }

            float releasedAt = moved.Rect.Left;

            // Dropping a pinned icon on the Recycle Bin removes it from the dock.
            Item bin = items.FirstOrDefault(i => i.Kind == Kind.Trash);
            if (bin != null && moved != bin && !dragNew && moved.Entry != null && moved.Kind != Kind.Trash
                && dragX >= bin.Rect.Left && dragX <= bin.Rect.Right)
            {
                if (moved.Kind == Kind.AppFolder) DeleteFolder(moved.Entry.Raw); // its apps return to the dock
                else RemovePin(moved.Entry.Raw);
                LoadConfig();
                RebuildItems();
                animTimer.Interval = 16;
                return;
            }

            if (moved.Entry != null && (moved.Section == 0 || moved.Section == 2)) ReorderPin(moved);
            else if (dragNew) moved.Entry = null; // dropped back among the unpinned icons

            LoadConfig();
            RebuildItems();

            // Let the dropped icon settle into its slot instead of snapping there.
            Item dropped = items.FirstOrDefault(i => i.Key == moved.Key);
            if (dropped != null)
            {
                dropped.Shift.Value = releasedAt - dropped.Rect.Left;
                LayoutItems();
                Redraw();
            }
            animTimer.Interval = 16;
        }

        // Moves one pin's line in dock.txt next to its new on-screen neighbour and rewrites the dividers of its
        // section to match the screen. Lines for items that aren't shown (missing files, hidden Start) stay put.
        void ReorderPin(Item moved)
        {
            try
            {
                List<string> lines = File.ReadAllLines(configPath).ToList();
                string raw = moved.Entry.Raw;
                if (!lines.Remove(raw) && !dragNew) return;
                if (moved.Section == 2 && !lines.Any(x => x.Trim() == "---")) lines.Add("---");

                int k = items.IndexOf(moved);
                Item next = items.Skip(k + 1).FirstOrDefault(x => x.Section == moved.Section && x.Entry != null);
                Item prev = items.Take(Math.Max(0, k)).LastOrDefault(x => x.Section == moved.Section && x.Entry != null);
                int to = next != null ? lines.IndexOf(next.Entry.Raw) : -1;
                if (to < 0 && prev != null) { int p = lines.IndexOf(prev.Entry.Raw); if (p >= 0) to = p + 1; }
                if (to < 0)
                {
                    int sep = moved.Section == 0 ? lines.FindIndex(l => l.Trim() == "---") : -1;
                    to = sep >= 0 ? sep : lines.Count;
                }
                lines.Insert(to, raw);

                // Trading places over a locked icon moves more than one line, so put each group's lines in screen order.
                foreach (int section in new[] { 0, 2 })
                {
                    List<string> shown = items.Where(x => x.Section == section && x.Entry != null && lines.Contains(x.Entry.Raw)).Select(x => x.Entry.Raw).ToList();
                    List<int> slots = shown.Select(x => lines.IndexOf(x)).OrderBy(x => x).ToList();
                    if (slots.Distinct().Count() != shown.Count) continue;
                    for (int i = 0; i < shown.Count; i++) lines[slots[i]] = shown[i];
                }

                foreach (Item it in items)
                {
                    if (it.Entry == null || (it.Section != 0 && it.Section != 2)) continue;
                    int at = lines.IndexOf(it.Entry.Raw);
                    if (at < 0) continue;
                    for (int j = at - 1; j >= 0; j--) // drop the "===" lines that belong to this item
                    {
                        string t = lines[j].Trim();
                        if (t == "===") { lines.RemoveAt(j); at--; }
                        else if (t.Length > 0 && !t.StartsWith("#") && !t.StartsWith("@")) break;
                    }
                    if (it.Div) lines.Insert(at, "===");
                }
                SettingsStore.WriteLines(configPath, lines);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        internal bool ShouldBeVisible { get { return ShowDockOn && !AutoHideOn && !hideForApp && hideSpring.Value < 0.5; } }

        static readonly Dictionary<IntPtr, IntPtr> unbeatableTop = new Dictionary<IntPtr, IntPtr>();

        static bool IsSystemHighBandClass(string cls)
        {
            return cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "Progman" || cls == "WorkerW"
                || cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow"
                || cls == "ForegroundStaging" || cls == "IME" || cls == "MSCTFIME UI";
        }

        // Returns the first visible, non-cloaked foreign window above h that actually overlaps h's rectangle, or IntPtr.Zero.
        static IntPtr FindOverlappingForeignAbove(IntPtr h)
        {
            Win32.RECT myR;
            if (!NativeMethods.GetWindowRect(h, out myR) || myR.Right <= myR.Left || myR.Bottom <= myR.Top) return IntPtr.Zero;
            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            IntPtr cur = NativeMethods.GetWindow(h, 3); // GW_HWNDPREV
            var cls = new StringBuilder(64);
            int steps = 0;
            while (cur != IntPtr.Zero && steps++ < 64)
            {
                if (NativeMethods.IsWindowVisible(cur))
                {
                    uint pid;
                    NativeMethods.GetWindowThreadProcessId(cur, out pid);
                    if (pid != 0 && pid != selfPid)
                    {
                        int cloaked;
                        if (NativeMethods.DwmGetWindowAttribute(cur, 14, out cloaked, 4) == 0 && cloaked != 0)
                        {
                            cur = NativeMethods.GetWindow(cur, 3);
                            continue;
                        }
                        cls.Length = 0;
                        NativeMethods.GetClassName(cur, cls, cls.Capacity);
                        if (!IsSystemHighBandClass(cls.ToString()))
                        {
                            Win32.RECT or;
                            if (NativeMethods.GetWindowRect(cur, out or) && or.Right > or.Left && or.Bottom > or.Top)
                            {
                                bool overlaps = or.Left < myR.Right && or.Right > myR.Left && or.Top < myR.Bottom && or.Bottom > myR.Top;
                                if (overlaps) return cur;
                            }
                        }
                    }
                }
                cur = NativeMethods.GetWindow(cur, 3);
            }
            return IntPtr.Zero;
        }

        // Puts a window back above every other window without moving or activating it.
        // Skips SetWindowPos whenever no overlapping foreign window sits above it (or only an unbeatable higher Z-band
        // system/UIAccess window does), and raises host + LiveBlur atomically to prevent DWM blur flashes.
        internal static void KeepOnTop(Form f)
        {
            if (f == null || !f.IsHandleCreated) return;
            if (!f.Visible) return;
            IntPtr h = f.Handle;
            IntPtr blocker = IntPtr.Zero;
            if ((NativeMethods.GetWindowLong(h, -20) & 0x8) != 0) // already WS_EX_TOPMOST
            {
                blocker = FindOverlappingForeignAbove(h);
                if (blocker == IntPtr.Zero)
                {
                    unbeatableTop.Remove(h);
                    return;
                }
                IntPtr prevUnbeatable;
                if (unbeatableTop.TryGetValue(h, out prevUnbeatable) && prevUnbeatable == blocker)
                    return; // higher Z-band (e.g. UIAccess / system overlay): SetWindowPos cannot beat it, don't churn Z-order
            }
            if (!LiveBlur.RaiseAtomic(h))
                SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x0002 | 0x0001 | 0x0010 | 0x0200); // NOMOVE|NOSIZE|NOACTIVATE|NOOWNERZORDER
            if (blocker != IntPtr.Zero)
            {
                if (FindOverlappingForeignAbove(h) == blocker) unbeatableTop[h] = blocker;
                else unbeatableTop.Remove(h);
            }
        }

        // After sleep, unlock or a display change: re-place the dock, hide the taskbar again and redraw.
        internal void Reassert()
        {
            if (hideTaskbar) TaskbarControl.EnsureHidden();
            Genie.Abort(); // an effect in flight was laid out for the old display
            UpdateReservation(); // moves the reserved strip to the display that is main now
            if (!ShowDockOn || Fullscreen.Active) return; // a hidden dock stays hidden through sleep, unlock and display changes
            FitCanvas();
            KeepOnTop(this);
            Redraw();
        }

        // Sizes the window to the current icon count (plus slack for magnification) and centers it at the screen bottom.
        void FitCanvas()
        {
            Rectangle area = DockScreen.Bounds;
            UpdateScale(area);
            var ones = new double[items.Count];
            for (int i = 0; i < ones.Length; i++) ones[i] = 1;
            float total;
            Row(ones, out total);
            if (!hideTaskbar)
            {
                area = DockScreen.WorkingArea;
                if (dockReserved) area.Height += dockReservedHeight; // the dock's own reservation must not push it up
            }
            int width = Math.Min(area.Width, (int)Math.Ceiling(total + 2 * PadX + CanvasSlack));
            Rectangle bounds = new Rectangle(area.Left + (area.Width - width) / 2, area.Bottom - FormHeight, width, FormHeight);
            if (Bounds == bounds) return;
            if (bounds.Y == Top && bounds.Height == Height) CarryPicture(bounds);
            Bounds = bounds;
        }

        // The dock gets wider or narrower (a minimized window's tile, an app opening): Windows would show the old picture
        // at the new left edge until the next Redraw, a visible jump. Move and resize it with the old picture kept where
        // it is on screen, in one call.
        void CarryPicture(Rectangle to)
        {
            if (surface == null || !IsHandleCreated || !Visible || surface.Width != Width || surface.Height != Height) return;
            int dx = Left - to.Left;
            var next = new Surface(to.Width, to.Height);
            using (Graphics g = next.Begin())
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(surface.Bitmap, new Rectangle(dx, 0, Width, Height), 0, 0, Width, Height, GraphicsUnit.Pixel);
            }
            RectangleF glass = pillRect; glass.Offset(dx, (float)(hideSpring.Value * HideDistance));
            surface.Dispose();
            surface = next;
            // Move the layered window first, then update LiveBlur's wide offset + shape in a single compositor commit
            // so the blur never jumps sideways for one frame under the old window Left.
            surface.Present(Handle, to.Left, to.Top);
            LiveBlur.SetWideAt(this, to.Left, new GlassShape(RectangleF.Inflate(glass, -0.5f, -0.5f), PillRadius));
        }

        // ---------- items ----------

        // A minimize or restore shows up in the dock at once instead of on the next 2 s refresh.
        System.Windows.Forms.Timer rebuildSoon;
        internal void RefreshWidgets() { RebuildItems(); }
        internal void RefreshWidgetTiles() { if (Widgets.Tick(items)) Redraw(); }
        internal void AnimateWidgets() { if (!PopAnim.Busy && Widgets.Frame(items)) Redraw(); } // widgets hold still for the half second a bar panel is moving

        internal void RebuildSoon()
        {
            if (rebuildSoon == null) { rebuildSoon = new System.Windows.Forms.Timer { Interval = 350 }; rebuildSoon.Tick += (s, e) => { if (PopAnim.Busy) return; rebuildSoon.Stop(); RebuildItems(); }; }
            rebuildSoon.Stop(); rebuildSoon.Start();
        }

        void RebuildItems() { var sw = Stopwatch.StartNew(); try { RebuildItems0(); } finally { Program.Slow("RebuildItems", sw); } }
        void RebuildItems0()
        {
            Program.Mark = "RebuildItems";             if (dragItem != null) return; // the order on screen is mid-change; it is saved when the icon is dropped

            Program.Mark = "RebuildItems:config";
            // For the first two minutes the dock is up many icons are still loading: it shows placeholders and swaps them in, never waits.
            iconWaitMs = Visible && (DateTime.Now - startedAt).TotalSeconds < 120 ? 0 : items.Count == 0 ? 600 : 150;
            DockScan.Snap snap = DockScan.Latest;
            if (snap != null && snap.ConfigStamp != DateTime.MinValue && snap.ConfigStamp != configStamp)
            {
                LoadConfig();
                ApplyTaskbarSetting();
                ApplyDockMode();
            }
            Program.Mark = "RebuildItems:taskbar"; if (hideTaskbar) TaskbarControl.EnsureHidden();

            // Open windows come from the background scan (DockScan): enumerating them here could block on a frozen app.
            Program.Mark = "RebuildItems:enum"; var swp = Stopwatch.StartNew(); Dictionary<string, List<IntPtr>> running = DockScan.RunningCopy(); Program.Slow("RebuildItems.EnumerateRunningWindows", swp); swp.Restart();
            DockScan.Want(entries.Select(x => x.Target).Concat(FolderTargets()));
            Program.Mark = "RebuildItems:uac"; SurfaceUac(running);
            var previous = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            foreach (Item old in items) previous[old.Key] = old;
            prevKeys = new HashSet<string>(previous.Keys, StringComparer.OrdinalIgnoreCase);

            var list = new List<Item>();
            var pinnedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool showStart = SetCfg.GetBool("show-start-icon", true);
            foreach (Entry e in entries.Where(x => x.Section == 0 && (showStart || x.Target != "[start]")))
                AddEntryItem(list, e, running, pinnedApps);

            // Entries in the right-hand section may also be apps; they count as pinned too.
            var rightItems = new List<Item>();
            foreach (Entry e in entries.Where(x => x.Section != 0 && (showStart || x.Target != "[start]")))
                AddEntryItem(rightItems, e, running, pinnedApps);

            // Running-only apps keep their place; newcomers join at the end (sorting by path made icons jump around).
            var oldOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int oi = 0; oi < items.Count; oi++) if (items[oi].Section == 1) oldOrder[items[oi].Key] = oi;
            foreach (string path in running.Keys.OrderBy(k => oldOrder.ContainsKey(k) ? oldOrder[k] : int.MaxValue).ThenBy(k => k))
            {
                if (!pinnedApps.Add(path)) continue;
                Program.Mark = "RebuildItems:running " + path;
                list.Add(NewItem(Kind.App, path, null, null, 1, running));
            }
            // Windows tiled with Windows 11 snap layouts get one combined item (the apps keep their own icons too).
            Program.Mark = "RebuildItems:snap";
            try
            {
                var allHandles = new HashSet<IntPtr>();
                foreach (var kv in running) foreach (IntPtr h in kv.Value) allHandles.Add(h);
                foreach (List<IntPtr> grp in SnapGroups.FindAmong(allHandles))
                {
                    var icons = new List<Bitmap>(); var names = new List<string>(); var mem = new List<Item>();
                    foreach (IntPtr h in grp)
                    {
                        Item m = list.FirstOrDefault(x => x.Handles.Contains(h)) ?? rightItems.FirstOrDefault(x => x.Handles.Contains(h));
                        if (m == null || m.Icon == null) { icons.Clear(); break; }
                        icons.Add(m.Icon); names.Add(m.Label); if (!mem.Contains(m)) mem.Add(m);
                    }
                    if (icons.Count < 2) continue;
                    var si = new Item { Kind = Kind.Split, Section = 1, Members = mem, Label = string.Join(" + ", names.ToArray()), Handles = grp,
                        Target = "split|" + string.Join("|", grp.Select(x => x.ToInt64().ToString()).ToArray()) };
                    si.Icon = SnapGroups.Compose(icons);
                    list.Add(si);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            list.AddRange(rightItems);

            // Dock widgets (Settings > Widgets): live tiles between the apps and the minimized windows.
            Program.Mark = "RebuildItems:widgets";
            try
            {
                foreach (DockWidget dw in Widgets.Enabled())
                    if (!list.Any(x => x.Target == "widget|" + dw.Id)) // one dragged to another spot is already in
                    list.Add(new Item { Kind = Kind.Widget, Section = 4, Target = "widget|" + dw.Id, Label = dw.Name, Icon = Widgets.Tile(dw) });
            }
            catch (Exception ex) { Program.Log(ex); }

            // Minimized windows get their own tiles just before the Recycle Bin (Settings > Dock: "Minimize windows into the Dock").
            Program.Mark = "RebuildItems:minimized";
            try
            {
                MinimizedDock.Prune();
                if (MinimizedDock.On)
                {
                    var tiles = new List<IntPtr>();
                    foreach (var kv in running)
                        foreach (IntPtr h in kv.Value)
                            if ((NativeMethods.IsIconic(h) || MinimizedDock.Expected(h)) && !tiles.Contains(h) && !StageManager.Owns(h)) tiles.Add(h);
                    MinimizedDock.Keep(tiles);
                    MinimizedDock.Fill(running.Values.SelectMany(v => v));
                    foreach (IntPtr h in tiles.OrderBy(MinimizedDock.Order).ToList())
                        {
                            Item owner = list.FirstOrDefault(x => x.Kind == Kind.App && x.Handles.Contains(h));
                            string ttl = WinUtil.TitleOf(h);
                            var mi = new Item { Kind = Kind.Minimized, Section = 3, Target = "min|" + h.ToInt64(), Handles = new List<IntPtr> { h },
                                Label = ttl.Length > 0 ? ttl : (owner != null ? owner.Label : "Window") };
                            mi.Icon = MinimizedDock.Tile(h, owner != null ? owner.Icon : null) ?? Logo();
                            list.Add(mi);
                        }
                }
            }
            catch (Exception ex) { Program.Log(ex); }

            // The Recycle Bin always sits at the far right (like the macOS Trash), unless the user already pinned one.
            Program.Mark = "RebuildItems:trash";
            if (!list.Any(x => x.Kind == Kind.Trash))
                list.Add(NewItem(Kind.Trash, RecycleBin.Target, null, null, 3, running));

            for (int i = 0; i < list.Count; i++)
            {
                Item it = list[i];
                it.Div = it.Entry != null && it.Entry.SepBefore;
                it.SepBefore = i > 0 && (list[i - 1].Section != it.Section || it.Div);

                Item old;
                if (previous.TryGetValue(it.Key, out old))
                {
                    it.ScaleSpring = old.ScaleSpring;
                    it.Goal = old.Goal;
                    it.BounceHeight = old.BounceHeight;
                    it.BounceVelocity = old.BounceVelocity;
                    it.LaunchStart = old.LaunchStart;
                    it.FocusUntil = old.FocusUntil;
                    it.RefocusAt = old.RefocusAt;
                    it.RestUntil = old.RestUntil;
                    it.Shift = old.Shift;
                    if (old.ScaledFrom == it.Icon && old.Scaled != null)
                    {
                        it.Scaled = old.Scaled;
                        it.ScaledFrom = old.ScaledFrom;
                        old.Scaled = null;
                        old.ScaledFrom = null;
                    }
                }
            }

            List<Item> prevItems = items;
            Rectangle prevBounds = Bounds;
            RectangleF prevPill = pillRect;
            var oldX = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (Item old in items) oldX[old.Key] = Left + old.Rect.Left; // on-screen position before the change

Program.Mark = "RebuildItems:layout"; items = list; Program.Slow("RebuildItems.AddEntryItems", swp);
            foreach (Item old in prevItems) old.ClearScaled();
            var fans = list.Where(fi => fi.Kind == Kind.Folder).Select(fi => Environment.ExpandEnvironmentVariables(fi.Target)).ToList();
            if (fans.Count > 0) System.Threading.ThreadPool.QueueUserWorkItem(_ => { foreach (string f in fans) try { DownloadsFan.Prefetch(f); } catch { } }); // warm the fan caches (its folder stamp check is disk I/O)
            if (hoverIndex >= items.Count) hoverIndex = -1;
            refreshTimer.Interval = items.Any(i => i.LaunchStart != DateTime.MinValue || i.FocusUntil != DateTime.MinValue) ? 500 : 2000;
            FitCanvas();
            LayoutItems();

            // Icons that stay glide from where they were to their new slot when an app opens or closes.
            bool slid = false;
            if (!Motion.Reduced)
                foreach (Item it in items)
                {
                    float px;
                    if (!oldX.TryGetValue(it.Key, out px)) continue;
                    float d = px - (Left + it.Rect.Left);
                    if (Math.Abs(d) > 0.5f) { it.Shift.Value += d; slid = true; }
                }
            if (slid) { LayoutItems(); animTimer.Interval = 16; if (!animTimer.Enabled) animTimer.Start(); }
            bool visualChanged = surface == null || slid || Bounds != prevBounds || pillRect != prevPill || prevItems.Count != list.Count;
            if (!visualChanged)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Item a = prevItems[i], b = list[i];
                    if (!string.Equals(a.Key, b.Key, StringComparison.OrdinalIgnoreCase)
                        || !ReferenceEquals(a.Icon, b.Icon)
                        || (a.Handles.Count > 0) != (b.Handles.Count > 0)
                        || a.SepBefore != b.SepBefore
                        || !string.Equals(a.Label, b.Label, StringComparison.Ordinal))
                    {
                        visualChanged = true;
                        break;
                    }
                }
            }
            if (visualChanged) { Program.Mark = "RebuildItems:redraw"; Redraw(); }
            Program.Mark = "idle (after RebuildItems)";
        }

        void AddEntryItem(List<Item> list, Entry e, Dictionary<string, List<IntPtr>> running, HashSet<string> pinnedApps)
        {
            Kind kind;
            Program.Mark = "RebuildItems:item " + e.Target;
            if (e.Target.StartsWith("[widget:")) // a widget dragged to its own spot; skipped while it is switched off
            {
                DockWidget dw = Widgets.Enabled().FirstOrDefault(w => "[widget:" + w.Id + "]" == e.Target);
                if (dw != null) list.Add(new Item { Kind = Kind.Widget, Section = e.Section, Entry = e, Target = "widget|" + dw.Id, Label = dw.Name, Icon = Widgets.Tile(dw) });
                return;
            }
            if (!DockScan.Classify(e.Target, out kind)) return;
            if (kind == Kind.App && !pinnedApps.Add(e.Target)) return;
            if (kind == Kind.App)
            {
                string exe = MatchRunning(running, e.Target);
                if (exe != null) pinnedApps.Add(exe); // keeps the running-only duplicate out of the dock
            }
            list.Add(NewItem(kind, e.Target, e.Label, e, e.Section, running));
        }

        Item NewItem(Kind kind, string target, string label, Entry entry, int section, Dictionary<string, List<IntPtr>> running)
        {
            var it = new Item
            {
                Kind = kind,
                Target = target,
                Entry = entry,
                Section = section,
                Label = !string.IsNullOrEmpty(label) ? label : DefaultLabel(kind, target)
            };
            if (kind == Kind.AppFolder) { BuildFolder(it); return it; }
            // Universal lookup: a running app's window carries its own AppUserModelID, which names the Start-menu entry
            // (proper name + icon) no matter how odd the exe is called.
            List<IntPtr> win;
            string runKey = kind == Kind.App ? MatchRunning(running, target) : null;
            if (runKey != null && !ShellIcons.IsAppsFolderItem(target) && running.TryGetValue(runKey, out win))
            {
                Program.Mark = "NewItem:aumid " + target;
                foreach (IntPtr h in win.Take(3))
                {
                    string id = Pwa.AumidOfWindow(h);
                    if (string.IsNullOrEmpty(id) || Pwa.IsWebAppId(id)) continue; // web apps share the browser's exe
                    it.Aumid = id;
                    lock (AppDirectory.Names)
                    {
                        string listed;
                        if (string.IsNullOrEmpty(label) && AppDirectory.Names.TryGetValue(id, out listed) && !string.IsNullOrWhiteSpace(listed)) it.Label = listed;
                    }
                    break;
                }
            }
            if (kind == Kind.App && Pwa.IsWebAppId(Pwa.IdOfTarget(target)) && running.TryGetValue(target, out win))
                { Program.Mark = "NewItem:winicon " + target; foreach (IntPtr h in win.Take(3)) { it.WinIcon = Pwa.WindowIcon(h); if (it.WinIcon != null) break; } }
            it.Icon = GetIcon(it, runKey != null && prevKeys.Count > 0 && !prevKeys.Contains(it.Key));

            List<IntPtr> handles;
            if (runKey != null && running.TryGetValue(runKey, out handles)) it.Handles = handles;
            else if (kind == Kind.App && Pwa.IdOfTarget(target) != null)
            {
                Program.Mark = "NewItem:webshortcut " + target;
                List<IntPtr> web = MatchWebShortcut(running, Pwa.IdOfTarget(target));
                if (web != null) it.Handles = web;
            }
            return it;
        }

        static readonly System.Text.RegularExpressions.Regex PkgVersion = new System.Text.RegularExpressions.Regex(@"(WindowsApps\\[^_\\]+)_[^_\\]+_", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        static readonly Dictionary<string, string> LnkCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Store packages carry their version in the folder name, which changes on update; ignore it when comparing.
        static string NormPath(string p) { return PkgVersion.Replace(p, "$1_*_"); }

        // A Start-menu web app shortcut ("Microsoft.AutoGenerated.{guid}", target = a browser exe with --app=URL): its windows carry
        // no AppUserModelID and share the browser's exe, so they are found by the URL on their process command line.
        static readonly Dictionary<uint, string> CmdCache = new Dictionary<uint, string>();
        static readonly Dictionary<string, string[]> AppLnkCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<uint> CmdPending = new HashSet<uint>();
        static readonly HashSet<string> AppLnkPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // WMI can take seconds; never block the UI thread on it. Unknown pids return "" now and are filled in the background (the 2 s refresh picks them up).
        static string CmdLineOf(uint pid)
        {
            string c;
            lock (CmdCache) { if (CmdCache.TryGetValue(pid, out c)) return c; if (!CmdPending.Add(pid)) return ""; }
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string r = "";
                try
                {
                    using (var s = new System.Management.ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                        foreach (System.Management.ManagementObject o in s.Get()) { r = (o["CommandLine"] as string) ?? ""; break; }
                }
                catch { }
                lock (CmdCache) { CmdCache[pid] = r; CmdPending.Remove(pid); }
            });
            return "";
        }

        static List<IntPtr> MatchWebShortcut(Dictionary<string, List<IntPtr>> running, string id)
        {
            string name;
            lock (AppDirectory.Names) { if (!AppDirectory.Names.TryGetValue(id, out name)) return null; }
            string[] info;
            bool known;
            lock (AppLnkCache) { known = AppLnkCache.TryGetValue(name, out info); }
            if (!known)
            {
                // The Start-menu scan + COM takes ~2 s; never on the UI thread (the 2 s refresh picks the result up).
                lock (AppLnkCache) { if (!AppLnkPending.Add(name)) return null; }
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    string[] scanned = null;
                    try
                    {
                        dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                        foreach (string dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) })
                        {
                            string root = Path.Combine(dir, @"Microsoft\Windows\Start Menu\Programs");
                            if (!Directory.Exists(root)) continue;
                            foreach (string f in Directory.GetFiles(root, name + ".lnk", SearchOption.AllDirectories))
                            {
                                dynamic sc = sh.CreateShortcut(f);
                                string args = (string)sc.Arguments ?? "", exe = (string)sc.TargetPath;
                                int i = args.IndexOf("--app=", StringComparison.OrdinalIgnoreCase);
                                if (i < 0 || string.IsNullOrEmpty(exe)) continue;
                                string url = args.Substring(i + 6).Trim().Trim('"');
                                int sp = url.IndexOf('"'); if (sp >= 0) url = url.Substring(0, sp);
                                if (url.Length > 0) { scanned = new[] { Environment.ExpandEnvironmentVariables(exe), url }; break; }
                            }
                            if (scanned != null) break;
                        }
                    }
                    catch { }
                    lock (AppLnkCache) { AppLnkCache[name] = scanned; AppLnkPending.Remove(name); }
                });
                return null;
            }
            if (info == null) return null;
            string key = running.Keys.FirstOrDefault(k => string.Equals(k, info[0], StringComparison.OrdinalIgnoreCase));
            if (key == null) return null;
            var found = new List<IntPtr>();
            foreach (IntPtr h in running[key])
            {
                uint pid; NativeMethods.GetWindowThreadProcessId(h, out pid);
                if (CmdLineOf(pid).IndexOf(info[1], StringComparison.OrdinalIgnoreCase) >= 0) found.Add(h);
            }
            return found.Count > 0 ? found : null;
        }

        static string ResolveLnk(string path)
        {
            string r;
            if (AppInfo.Slow(path)) { r = AppInfo.Get("L", path, ReadLnk); return string.IsNullOrEmpty(r) ? null : r; }
            if (LnkCache.TryGetValue(path, out r)) return r;
            try { r = ReadLnk(path); } catch { r = null; }
            if (r == "") r = null;
            LnkCache[path] = r;
            return r;
        }

        static string ReadLnk(string path)
        {
            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            string r = (string)sh.CreateShortcut(path).TargetPath;
            return string.IsNullOrEmpty(r) ? "" : Environment.ExpandEnvironmentVariables(r);
        }

        // Finds the key in `running` (an exe path) that belongs to a pinned target: the exe itself, the exe a .lnk points
        // at, or, for Start-menu / Store items, the exe whose window carries that AppUserModelID (or whose path ends
        // the item's "{KnownFolder}\Sub\App.exe" id).
        static string MatchRunning(Dictionary<string, List<IntPtr>> running, string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            if (running.ContainsKey(target)) return target;

            string id = Pwa.IdOfTarget(target);
            if (id != null && Pwa.IsWebAppId(id))
                foreach (string k in running.Keys) // a web app whose window id carries a profile suffix still counts as running
                    if (k.StartsWith(Pwa.AppsFolder, StringComparison.OrdinalIgnoreCase) && Pwa.SameApp(Pwa.IdOfTarget(k), id)) return k;
            if (id == null)
            {
                string exe = target;
                if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) exe = ResolveLnk(target);
                if (exe == null) return null;
                if (running.ContainsKey(exe)) return exe;
                string n = NormPath(exe);
                foreach (string k in running.Keys)
                    if (string.Equals(NormPath(k), n, StringComparison.OrdinalIgnoreCase)) return k;
                return null;
            }

            foreach (KeyValuePair<string, List<IntPtr>> kv in running)
            {
                if (kv.Key.StartsWith(Pwa.AppsFolder, StringComparison.OrdinalIgnoreCase)) continue; // web apps match by exact key above
                foreach (IntPtr h in kv.Value.Take(4))
                {
                    string a = Pwa.AumidOfWindow(h);
                    if (!string.IsNullOrEmpty(a) && string.Equals(a, id, StringComparison.OrdinalIgnoreCase)) return kv.Key;
                }
            }
            // Store apps: "<Name>_<publisherId>!<App>" matches the exe under WindowsApps\<Name>_<version>_<arch>__<publisherId>.
            int bang = id.IndexOf('!'), us = id.LastIndexOf('_', bang > 0 ? bang : id.Length - 1);
            if (bang > 0 && us > 0)
            {
                string pkg = id.Substring(0, us), pub = id.Substring(us + 1, bang - us - 1);
                foreach (string k in running.Keys)
                    if (k.IndexOf("\\WindowsApps\\" + pkg + "_", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        k.IndexOf("__" + pub + "\\", StringComparison.OrdinalIgnoreCase) >= 0) return k;
            }
            int brace = id.IndexOf("}\\", StringComparison.Ordinal);
            if (id.StartsWith("{") && brace > 0)
            {
                string tail = "\\" + id.Substring(brace + 2);
                foreach (string k in running.Keys)
                    if (k.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) return k;
            }
            return null;
        }

        static string DefaultLabel(Kind kind, string target)
        {
            if (target == UacTarget) return "User Account Control";
            if (target == ActivityTarget) return "Activity Monitor";
            if (target != null && MacWindow.NameOf(target) != null) return MacWindow.NameOf(target);
            switch (kind)
            {
                case Kind.Start: return "Start";
                case Kind.Mission: return "Mission Control";
                case Kind.Launchpad: return "All Apps";
                case Kind.Trash: return "Recycle Bin";
                case Kind.Url:
                    Uri uri;
                    return Uri.TryCreate(target, UriKind.Absolute, out uri) && uri.Host.Length > 0 ? uri.Host : target;
                case Kind.Folder:
                    string name = Path.GetFileName(target.TrimEnd('\\', '/'));
                    return name.Length > 0 ? name : target;
                default:
                    if (ShellIcons.IsAppsFolderItem(target)) return AppDirectory.NameFor(target.Substring(ShellIcons.AppsFolderPrefix.Length));
                    if (kind == Kind.App)
                    {
                        // The app's own display name ("Microsoft Edge"), not its file name ("msedge").
                        try
                        {
                            string description = AppInfo.Description(target); // never reads the file on this thread
                            // A Store app's exe can carry a raw name ("WhatsApp.Root"): prefer the Start-menu name it contains.
                            var listed = AppDirectory.Match(!string.IsNullOrWhiteSpace(description) ? description : Path.GetFileNameWithoutExtension(target));
                            if (listed != null && target.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) return listed.Value.Key;
                            if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
                        }
                        catch { }
                    }
                    return Path.GetFileNameWithoutExtension(target);
            }
        }

        static bool IsUri(string t)
        {
            return t.IndexOf("://", StringComparison.Ordinal) > 0
                || t.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsAppFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return (ext == ".exe" || ext == ".lnk") && File.Exists(path);
        }

        internal static bool TryClassify(string target, out Kind kind)
        {
            kind = Kind.File;
            if (target == "[start]") { kind = Kind.Start; return true; }
            if (target.StartsWith(AppFolderLine.Scheme, StringComparison.OrdinalIgnoreCase)) { kind = Kind.AppFolder; return true; }
            if (target == "[apps]") { kind = Kind.Launchpad; return true; }
            if (RecycleBin.IsTarget(target)) { kind = Kind.Trash; return true; }
            if (ShellIcons.IsAppsFolderItem(target)) { kind = Kind.App; return true; } // Store apps and other Start menu apps
            if (IsUri(target)) { kind = Kind.Url; return true; }
            AppInfo.Probe(target);
            if (Directory.Exists(target)) { kind = Kind.Folder; return true; }
            if (File.Exists(target)) { kind = IsAppFile(target) ? Kind.App : Kind.File; return true; }
            return false;
        }

        static bool FanClickMode(Item it) { return it.Kind == Kind.Folder && SetCfg.GetBool("fan-click", false); }
        // Settings > Dock "Show previews: On click" (read on every use, so it applies without a restart).
        static bool PreviewOnClick() { return SetCfg.Get("window-preview-trigger") == "click"; }
        // Settings > Dock "Only show previews for apps with multiple windows".
        static bool PreviewMultiOnly() { return SetCfg.GetBool("preview-multi-only", true); }
        static int LiveWindows(Item it) { return it.Handles.Count(h => NativeMethods.IsWindow(h)); }
        static bool HoverOpens(Item it) { return it.Kind != Kind.AppFolder && !FanClickMode(it) && !(it.Kind == Kind.App && (PreviewOnClick() || (PreviewMultiOnly() && LiveWindows(it) == 1))); }

        void ShowPreview(Item it, WindowPreview from = null)
        {
            hoverSince = DateTime.MaxValue; // once per hover
            if (it.Kind == Kind.Folder)
            {
                Item dt = it;
                DownloadsFan fan = null;
                Program.Mark = "ShowPreview:new-fan"; fan = new DownloadsFan(Environment.ExpandEnvironmentVariables(it.Target), PointToScreen(new Point((int)(it.Rect.Left + it.Rect.Width / 2), CardAnchorY(it))), sp =>
                {
                    // The whole column from the icon down to the screen edge counts, so resting on the icon never closes the fan.
                    Item cur = items.FirstOrDefault(x => x.Key == dt.Key) ?? dt; Rectangle r = RectangleToScreen(Rectangle.Round(cur.Rect));
                    r.Inflate(8, 0);
                    r.Y -= 60; r.Height = Screen.FromPoint(sp).Bounds.Bottom - r.Y + 40;
                    return r.Contains(sp);
                }, () => { if (preview == fan) { preview = null; lastPreviewClose = DateTime.UtcNow; } });
                preview = fan;
                previewItem = it;
                Program.Mark = "ShowPreview:fan.Show"; fan.Show(); Program.Mark = "ShowPreview:fan-shown";
                return;
            }
            if (it.Kind == Kind.Minimized || !SetCfg.GetBool("window-previews", true)) return; // hover previews can be switched off in Settings > Dock
            var live = it.Handles.Where(h => NativeMethods.IsWindow(h)).ToList();
            if (live.Count < 1) return;
            Point c = PointToScreen(new Point((int)(it.Rect.Left + it.Rect.Width / 2), CardAnchorY(it)));
            Item target = it;
            WindowPreview pv = null;
            pv = new WindowPreview(live, it.Icon, c, FocusWindow, sp =>
            {
                Item cur = items.FirstOrDefault(x => x.Key == target.Key) ?? target; Rectangle r = RectangleToScreen(Rectangle.Round(cur.Rect));
                r.Inflate(4, 20);
                return r.Contains(sp);
            }, () => { if (preview == pv) { preview = null; lastPreviewClose = DateTime.UtcNow; } });
            preview = pv;
            previewItem = it;
            pv.Pinned = PreviewOnClick();
            pv.DockPress = sp => { Point l = PointToClient(sp); return WindowFromPoint(sp) == Handle && IndexAt(l.X, l.Y) >= 0; };
            pv.ShowFrom(pv.Pinned ? null : from);
            if (pv.Pinned && from != null) from.Close();
        }

        static void FocusWindow(IntPtr target) { WinUtil.Focus(target); }
        bool PinnedPreview { get { var w = preview as WindowPreview; return w != null && w.Pinned; } }
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);

        // Through the genie effect when it is on (its stand-in is up before the window goes), else straight away.
        static void Minimize(IntPtr h)
        {
            Action go = () => NativeMethods.ShowWindowAsync(h, SW_MINIMIZE);
            if (!Genie.TryMinimize(h, go)) go();
        }

        static bool IsSettingsGear(Item it)
        {
            return it.Target != null && (it.Target.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase)
                || it.Target.IndexOf("windows.immersivecontrolpanel_", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        void Activate(Item it)
        {
            Program.Mark = "Activate";
            if (it.Kind == Kind.Widget)
            {
                if (preview != null) preview.Close();
                Widgets.Click(it, PointToScreen(new Point((int)(it.Rect.Left + it.Rect.Width / 2), CardAnchorY(it))));
                return;
            }
            if (it.Kind == Kind.Minimized)
            {
                if (PinnedPreview) preview.Close();
                IntPtr mh = it.Handles.Count > 0 ? it.Handles[0] : IntPtr.Zero;
                if (mh != IntPtr.Zero && NativeMethods.IsWindow(mh)) FocusWindow(mh); // restores it, through the genie effect when on
                RebuildSoon();
                return;
            }
            if (it.Kind == Kind.AppFolder) { ToggleFolder(it); return; }
            if (it.Kind == Kind.Folder)
            {
                // Clicking a folder stack opens its fan (or folds it back when it is already open); "Open in Explorer" sits at the fan's top.
                bool wasOpen = preview is DownloadsFan && previewItem != null && previewItem.Key == it.Key;
                Program.Mark = "Activate:closing-preview"; if (preview != null) preview.Close(); Program.Mark = "Activate:preview-closed";
                if (!wasOpen) { ShowPreview(it); if (preview is DownloadsFan) ((DownloadsFan)preview).Pinned = true; }
                return;
            }
            // The Settings gear is MacDock Settings: it opens the window, minimizes it when in front, else brings it back.
            // Windows Settings is in the gear's right-click menu.
            if (IsSettingsGear(it))
            {
                if (preview != null) preview.Close();
                MissionControl.DismissForLaunch();
                IntPtr s = SettingsForm.Window;
                if (s == IntPtr.Zero || !NativeMethods.IsWindowVisible(s)) SettingsForm.ShowSettings();
                else if (s == Win32.GetForegroundWindow() && !NativeMethods.IsIconic(s)) Minimize(s);
                else FocusWindow(s); // restores it, through the genie effect when on
                return;
            }
            // Like the Windows taskbar: clicking an app with several windows shows its previews (pick one to bring it forward).
            // In "On click" mode with "multiple windows only" switched off, a single window is enough.
            if (it.Kind == Kind.App && SetCfg.GetBool("window-previews", true) && LiveWindows(it) >= (PreviewOnClick() && !PreviewMultiOnly() ? 1 : 2))
            {
                if (preview is WindowPreview && previewItem != null && previewItem.Key == it.Key) return;
                if (preview != null) preview.Close();
                ShowPreview(it);
                return;
            }
            if (it.Kind == Kind.App) hoverMute = it.Key;
            Program.Mark = "Activate:closing-preview"; if (preview != null) preview.Close(); Program.Mark = "Activate:preview-closed";
            // Clicking a dock item while Launchpad or Mission Control is open closes it, then the item opens as usual.
            if (it.Kind != Kind.Mission && it.Kind != Kind.Launchpad && it.Kind != Kind.Start) MissionControl.DismissForLaunch();

            if (it.Kind == Kind.Start)
            {
                MissionControl.Toggle(true);
                return;
            }
            if (it.Kind == Kind.Launchpad) { MissionControl.Toggle(true); return; }
            if (it.Kind == Kind.Trash) { RecycleBin.Open(); it.BounceVelocity = LaunchSpeed * 0.7; return; }
            if (it.Kind == Kind.Split)
            {
                // Bring the whole split-view forward together; clicking it again while it is in front minimizes it.
                var live = it.Handles.Where(h => NativeMethods.IsWindow(h)).ToList();
                bool showing = live.Any(h => !NativeMethods.IsIconic(h));
                if (showing) { foreach (IntPtr h in live) NativeMethods.ShowWindowAsync(h, SW_MINIMIZE); }
                else WinUtil.Focus(Enumerable.Reverse(live).ToArray()); // restores each to its snapped slot
                return;
            }

            // Clicking the icon of the app that is in front minimizes its front window (the genie effect plays); otherwise the
            // app's window is restored if needed and brought forward. The dock never takes focus, so the first click while
            // another app is in front always lands on the "bring forward" branch.
            Program.Mark = "Activate:minimize-check " + it.Target;
            IntPtr front = Win32.GetForegroundWindow();
            IntPtr frontOwner = front == IntPtr.Zero ? IntPtr.Zero : GetAncestor(front, 3); // GA_ROOTOWNER
            foreach (IntPtr h in it.Handles)
            {
                if (!NativeMethods.IsWindow(h) || (h != front && h != frontOwner)) continue;
                if (!NativeMethods.IsIconic(h)) { Minimize(h); return; }
                break;
            }

            IntPtr target = IntPtr.Zero;
            foreach (IntPtr h in it.Handles)
            {
                if (NativeMethods.IsWindow(h)) { target = h; break; }
            }

            // A web app whose window was not matched to this icon: find it by id so a second click still minimizes.
            if (target == IntPtr.Zero && it.Kind == Kind.App && Pwa.IsWebAppId(Pwa.IdOfTarget(it.Target)))
            {
                IntPtr w = Pwa.FindWindow(Pwa.IdOfTarget(it.Target));
                if (w != IntPtr.Zero)
                {
                    if ((w == front || w == frontOwner) && !NativeMethods.IsIconic(w)) { Minimize(w); return; }
                    target = w;
                }
            }

            if (target != IntPtr.Zero)
            {
                Program.Mark = "Activate:focus " + it.Target;
                WinUtil.Focus(target);
            }
            else if (it.Kind == Kind.App && TrayIcons.TryWakeRunningApp(it.Target, it.Label))
            {
                // Tray-resident apps (e.g. Weixin / WeChat closed to system tray) are already running:
                // wake the logged-in instance instead of spawning a new login window.
                Program.Mark = "Activate:wake-tray " + it.Target;
                it.BounceVelocity = LaunchSpeed * 0.55;
            }
            else
            {
                Program.Mark = "Activate:launch " + it.Target;
                if (!Pwa.Launch(it.Target)) return; // a web app that is already open is raised, not started again

                // Only apps get the launch bounce; folders and links just open.
                if (it.Kind == Kind.App)
                {
                    it.LaunchStart = DateTime.Now;
                    it.FocusUntil = DateTime.Now.AddSeconds(20);
                    it.BounceVelocity = LaunchSpeed;
                    refreshTimer.Interval = 500; // notice the new window quickly so the bounce stops on time
                }
                else
                {
                    it.BounceVelocity = LaunchSpeed * 0.7; // one short acknowledgement bounce
                }
            }
        }

        // ---------- config ----------

        void LoadConfig()
        {
            // Never writes: a missing, blank or damaged file keeps what is on screen (the defaults, in memory only, at startup).
            string[] text = null;
            if (!SettingsStore.IsProtected(configPath))
            {
                try { text = SettingsStore.ReadSettled(configPath); }
                catch (Exception ex) { Program.Log("LoadConfig failed: " + ex.Message); }
            }
            configStamp = File.Exists(configPath) ? File.GetLastWriteTime(configPath) : DateTime.MinValue;
            if (text == null)
            {
                Program.Log("dock.txt is missing, blank or unreadable: nothing is written over it");
                if (configLoaded) return;
            }

            entries = new List<Entry>();
            hideTaskbar = true;
            int section = 0;
            bool pendingSep = false;

            foreach (string raw in text ?? DefaultConfig)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (line == "---") { section = 2; pendingSep = false; continue; }
                if (line == "===") { pendingSep = true; continue; } // user divider before the next item

                if (line.StartsWith("@"))
                {
                    string opt = line.Substring(1).Trim().ToLowerInvariant();
                    if (opt.StartsWith("hide-taskbar"))
                        hideTaskbar = !(opt.EndsWith("off") || opt.EndsWith("false") || opt.EndsWith("no"));
                    continue;
                }

                string label = null, target = line;
                int bar = line.IndexOf('|');
                if (bar > 0)
                {
                    label = line.Substring(0, bar).Trim();
                    target = line.Substring(bar + 1).Trim();
                }
                target = Environment.ExpandEnvironmentVariables(target.Trim('"'));
                if (target.Length == 0) continue;
                entries.Add(new Entry { Section = section, Label = label, Target = target, Raw = raw, SepBefore = pendingSep });
                pendingSep = false;
            }
            configLoaded = true;
        }

        void ApplyTaskbarSetting()
        {
            if (hideTaskbar && !TaskbarControl.IsHidden) TaskbarControl.Hide();
            else if (!hideTaskbar && TaskbarControl.IsHidden) TaskbarControl.Restore();
        }

        // Adds a line to dock.txt: apps go before the --- line, everything else after it.
        void AddPin(string line, string target, int section)
        {
            try
            {
                List<string> lines = File.ReadAllLines(configPath).ToList();
                foreach (string l in lines)
                {
                    string t = l.Trim();
                    int bar = t.IndexOf('|');
                    string existing = bar > 0 ? t.Substring(bar + 1).Trim() : t;
                    if (string.Equals(Environment.ExpandEnvironmentVariables(existing), target, StringComparison.OrdinalIgnoreCase)) return;
                }

                int sep = lines.FindIndex(l => l.Trim() == "---");
                if (section == 0)
                {
                    if (sep >= 0) lines.Insert(sep, line); else lines.Add(line);
                }
                else
                {
                    if (sep < 0) lines.Add("---");
                    lines.Add(line);
                }
                SettingsStore.WriteLines(configPath, lines);
            }
            catch { }
            LoadConfig();
            RebuildItems();
        }

        // User separators are "===" lines in dock.txt; they stay put when icons are reordered and survive restarts and updates.
        void AddSeparatorAfter(Entry e)
        {
            try
            {
                List<string> lines = File.ReadAllLines(configPath).ToList();
                int i = lines.FindIndex(l => l == e.Raw);
                if (i < 0) return;
                if (i + 1 < lines.Count && lines[i + 1].Trim() == "===") return;
                lines.Insert(i + 1, "===");
                SettingsStore.WriteLines(configPath, lines);
            }
            catch { }
            LoadConfig();
            RebuildItems();
        }

        void RemoveSeparatorBefore(Entry e)
        {
            try
            {
                List<string> lines = File.ReadAllLines(configPath).ToList();
                int i = lines.FindIndex(l => l == e.Raw);
                for (i--; i >= 0; i--)
                {
                    string t = lines[i].Trim();
                    if (t == "===") { lines.RemoveAt(i); break; }
                    if (t.Length > 0 && !t.StartsWith("#")) break;
                }
                SettingsStore.WriteLines(configPath, lines);
            }
            catch { }
            LoadConfig();
            RebuildItems();
        }

        void RemovePin(string raw)
        {
            try
            {
                List<string> lines = File.ReadAllLines(configPath).ToList();
                int index = lines.FindIndex(l => l == raw);
                if (index >= 0)
                {
                    lines.RemoveAt(index);
                    SettingsStore.WriteLines(configPath, lines);
                }
            }
            catch { }
            LoadConfig();
            RebuildItems();
        }

        // Apps in the dock that have no macOS icon yet (their names, for the macosicons.com lookup).
        public List<string> AppsWithoutMacIcon()
        {
            var names = new List<string>();
            foreach (Item it in items)
            {
                if (it.Kind != Kind.App || Pwa.IsWebApp(it.Target, it.Label)) continue;
                using (Bitmap pack = IconPack.ForItem(it.Kind, it.Target, it.Label))
                    if (pack == null) names.Add(it.Label);
            }
            return names;
        }

        // The icon or widget style changed (Styles.cs): draw again.
        public void Restyle() { Redraw(); }

        // Re-reads every icon, e.g. after the icon pack changed.
        public void RefreshIcons()
        {
            foreach (Bitmap b in iconCache.Values) b.Dispose();
            iconCache.Clear();
            items = new List<Item>(); // drop references to the disposed bitmaps before rebuilding
            RebuildItems();
        }

        // The three "add to Dock" prompts. Also reachable from the top bar's logo menu.
        public void PromptAddFolder()
        {
            using (var d = new MacFolderDialog { Description = "Choose a folder to add to the Dock" })
                if (d.ShowDialog() == DialogResult.OK) AddPin(d.SelectedPath, d.SelectedPath, 2);
        }

        public void PromptAddApp()
        {
            using (var d = new MacOpenDialog { Title = "Add an app or file to the Dock", DereferenceLinks = false })
                if (d.ShowDialog() == DialogResult.OK) AddPath(d.FileName);
        }

        public void PromptAddWebsite()
        {
            AddWebsite(MacBox.Input("Website address:", "Add website to the Dock", "https://"));
        }

        // Used by Mission Control's All Apps view (drag an app onto the dock, or press its + button).
        public const string AppDragFormat = "MacDockApp";

        public void AddApp(string name, string target)
        {
            AddPin(name + " | " + target, target, 0);
        }

        public bool IsPinned(string target)
        {
            return entries.Any(e => string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase));
        }

        public void RemoveApp(string target)
        {
            Entry entry = entries.FirstOrDefault(e => string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase));
            if (entry != null) RemovePin(entry.Raw);
        }

        // Every pin whose target is gone with an uninstalled app.
        internal void RemovePinsWhere(Func<string, bool> gone)
        {
            foreach (string raw in entries.Where(e => e.Target != null && gone(e.Target)).Select(e => e.Raw).ToList()) RemovePin(raw);
        }

        void AddPath(string path)
        {
            AddPin(path, path, IsAppFile(path) ? 0 : 2);
        }

        void AddWebsite(string url)
        {
            url = url.Trim();
            if (!IsUri(url)) return;
            AddPin(DefaultLabel(Kind.Url, url) + " | " + url, url, 2);
        }

        // ---------- input ----------

        int IndexAt(int x, int y)
        {
            for (int i = 0; i < items.Count; i++)
                if (items[i].Rect.Contains(x, y)) return i;
            return -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            // Anything but the window tiles can be rearranged; an unpinned icon gets pinned where it is dropped.
            int index = IndexAt(e.X, e.Y);
            if (index >= 0 && items[index].Kind != Kind.Split && items[index].Kind != Kind.Minimized && !LockAll && !IsLocked(items[index]))
            {
                pressItem = items[index];
                pressPoint = e.Location;
                pressTime = DateTime.Now;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragItem != null) { EndDrag(); return; } // dropping after a long press is not a click
            pressItem = null;

            int index = IndexAt(e.X, e.Y);

            if (e.Button == MouseButtons.Right) ShowMenu(index >= 0 ? items[index] : null, e.Location);
            else if (e.Button == MouseButtons.Middle && index >= 0 && items[index].Kind == Kind.Trash) RecycleBin.Empty(); // middle-click empties the bin
            else if (e.Button == MouseButtons.Left && index >= 0 && items[index].Kind == Kind.Trash && (ModifierKeys & (Keys.Control | Keys.Shift)) != 0) RecycleBin.Empty();
            // Shift+click an app opens a new window of it, like the Windows taskbar. Async state: the dock never has keyboard focus.
            else if (e.Button == MouseButtons.Left && index >= 0 && items[index].Kind == Kind.App && !IsSettingsGear(items[index])
                     && (Win32.GetAsyncKeyState(0x10) & 0x8000) != 0) OpenNewWindow(items[index]);
            else if (e.Button == MouseButtons.Left && index >= 0) Activate(items[index]);
        }

        void OpenNewWindow(Item it)
        {
            Program.Mark = "Activate:new-window " + it.Target;
            hoverMute = it.Key;
            if (preview != null) preview.Close();
            MissionControl.DismissForLaunch();
            Pwa.Start(it.Target);
            it.BounceVelocity = LaunchSpeed * 0.7;
            RebuildSoon();
        }

        // Shows or hides the Windows Start icon. Stored as show-start-icon in the settings; the "[start]" pin stays in dock.txt.
        internal void SetStartIcon(bool on)
        {
            SetCfg.SetBool("show-start-icon", on);
            RebuildItems();
        }

        // Launchpad (All Apps) button: the "[apps]" pin in dock.txt, switched from Settings.
        internal bool LaunchpadPinned { get { return IsPinned("[apps]"); } }
        internal void SetLaunchpadButton(bool on)
        {
            if (on && !IsPinned("[apps]")) AddPin("[apps]", "[apps]", 0);
            else if (!on) RemoveApp("[apps]");
        }

        void ShowMenu(Item it, Point at)
        {
            if (popup != null) popup.Close();
            Program.Mark = "Activate:closing-preview"; if (preview != null) preview.Close(); Program.Mark = "Activate:preview-closed";
            var list = new List<MenuEntry>();

            if (it != null && it.Kind == Kind.Trash)
            {
                list.Add(MenuEntry.Item("Open", null, () => RecycleBin.Open()));
                list.Add(MenuEntry.Item("Empty Recycle Bin", null, DockScan.TrashFull() ? (Action)(() => RecycleBin.Empty()) : null));
                list.Add(MenuEntry.Sep());
            }
            else if (it == null && !SetCfg.GetBool("show-start-icon", true))
            {
                list.Add(MenuEntry.Item("Show Start Icon", null, () => SetStartIcon(true)));
                list.Add(MenuEntry.Sep());
            }
            else if (it != null)
            {
                list.Add(MenuEntry.Item(ItemNames.Display(it.Target, it.Label), null, null)); // header, greyed out
                if (IsSettingsGear(it)) list.Add(MenuEntry.Item("Open Windows Settings", null, () => { try { Process.Start("ms-settings:"); } catch (Exception ex) { Program.Log(ex); } }));

                if (it.Handles != null && it.Handles.Count > 0)
                {
                    Item targetItem = it;
                    list.Add(MenuEntry.Item("Close", null, () => CloseItem(targetItem)));
                    if (it.Handles.Count >= 2) list.Add(MenuEntry.Item("Close all windows", null, () => CloseItem(targetItem))); // WM_CLOSE to each window only; never touches MacDock
                    if (it.Kind != Kind.Split && it.Kind != Kind.Minimized) list.Add(MenuEntry.Item("Force Close", null, () => ForceCloseItem(targetItem)));
                    list.Add(MenuEntry.Sep());
                }

                if (it.Kind == Kind.Widget) Widgets.AddMenu(list, it, PointToScreen(new Point((int)(it.Rect.Left + it.Rect.Width / 2), CardAnchorY(it))));
                if (it.Kind == Kind.Start)
                {
                    list.Add(MenuEntry.Item("Open Windows Start Menu", null, () =>
                    {
                        NativeMethods.keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
                        NativeMethods.keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                    }));
                    list.Add(MenuEntry.Item("Hide Start Icon", null, () => SetStartIcon(false)));
                }
                if (it.Kind == Kind.Split && it.Members != null)
                {
                    var toPin = it.Members.Where(m => m.Entry == null && m.Kind == Kind.App).Select(m => m.Target).ToList();
                    if (toPin.Count > 0) list.Add(MenuEntry.Item("Keep Group Apps in Dock", null, () => { foreach (string p in toPin) AddPin(p, p, 0); }));
                    else list.Add(MenuEntry.Item("Group Apps Are in Dock", null, null)); // greyed: every app in the group is already pinned
                }
                if (it.Entry != null && it.Kind != Kind.Start)
                {
                    Entry entry = it.Entry;
                    Item lockItem = it;
                    if (it.Kind == Kind.AppFolder) AddFolderMenu(list, it);
                    else list.Add(MenuEntry.Item("Remove from Dock", null, LockAll || IsLocked(it) ? null : (Action)(() => RemovePin(entry.Raw)))); // greyed while locked
                    var place = new List<MenuEntry>();
                    if (LockAll) place.Add(MenuEntry.Item("Dock Positions Are Locked", null, null)); // switched in Settings > Dock
                    else place.Add(MenuEntry.Item(IsLocked(it) ? "Unlock Position" : "Lock Position", null, () => SetLocked(entry.Target, !IsLocked(lockItem))));
                    place.Add(MenuEntry.Sep());
                    place.Add(MenuEntry.Item("Add Separator After", null, () => AddSeparatorAfter(entry)));
                    int ix = items.IndexOf(it);
                    Entry sepFor = entry.SepBefore ? entry : (ix >= 0 && ix + 1 < items.Count && items[ix + 1].Entry != null && items[ix + 1].Entry.SepBefore ? items[ix + 1].Entry : null);
                    if (sepFor != null) place.Add(MenuEntry.Item("Remove Separator", null, () => RemoveSeparatorBefore(sepFor)));
                    list.Add(MenuEntry.Menu("Position", "pin", place));
                }
                else if (it.Entry == null && it.Kind == Kind.App)
                {
                    string path = it.Target;
                    list.Add(MenuEntry.Item("Keep in Dock", null, () => AddPin(path, path, 0)));
                }
            }

            // Looks (name, icon, folder colour) sit together in one submenu.
            var looks = new List<MenuEntry>();
            if (it != null && (it.Kind == Kind.App || it.Kind == Kind.Folder || it.Kind == Kind.Url || it.Kind == Kind.File))
            {
                Item rn = it;
                looks.Add(MenuEntry.Item("Rename...", null, () => BeginInvoke((Action)(() =>
                {
                    string curName = ItemNames.Display(rn.Target, rn.Label);
                    string r = RenameBox.Show(curName);
                    if (r == null || r == curName) return;
                    ItemNames.Set(rn.Target, r);
                    Invalidate();
                }))));
                if (ItemNames.Get(rn.Target) != null)
                    looks.Add(MenuEntry.Item("Reset Name", null, () => { ItemNames.Set(rn.Target, null); Invalidate(); }));
            }
            if (it != null && it.Kind == Kind.App)
            {
                var icons = new List<MenuEntry>();
                IconChoice.AddMenu(icons, it.Target, ItemNames.Display(it.Target, it.Label), this);
                icons.RemoveRange(0, 2); // its separator and "Icon" heading: the submenu says that already
                foreach (MenuEntry m in icons) m.Text = m.Text.TrimStart();
                looks.Add(MenuEntry.Menu("Icon", "photo", icons));
            }
            if (it != null && it.Kind == Kind.Folder)
            {
                string folderPath = it.Target;
                string curColor = FolderColor.Get(folderPath);
                var colors = new List<MenuEntry>();
                foreach (var fc in FolderColor.Choices)
                {
                    string cname = fc.Key;
                    var me = MenuEntry.Item(cname, null, () => { FolderColor.Set(folderPath, cname); RefreshIcons(); });
                    me.Checked = curColor == cname;
                    me.Dot = fc.Value;
                    colors.Add(me);
                }
                colors.Add(MenuEntry.Sep());
                colors.Add(MenuEntry.Item("Reset", null, () => { FolderColor.Set(folderPath, null); RefreshIcons(); }));
                looks.Add(MenuEntry.Menu("Folder Color", "folder", colors));
            }
            if (it != null && list.Count > 0 && !list[list.Count - 1].Separator) list.Add(MenuEntry.Sep());
            if (it != null && it.Kind == Kind.Folder)
            {
                string cur = DownloadsFan.GetStyle();
                var view = new List<MenuEntry>();
                foreach (string style in new[] { "fan", "grid", "list" })
                {
                    string st = style;
                    var me = MenuEntry.Item(char.ToUpper(st[0]) + st.Substring(1), null, () => DownloadsFan.SetStyle(st));
                    me.Checked = cur == st;
                    view.Add(me);
                }
                view.Add(MenuEntry.Sep());
                var click = MenuEntry.Item("Open on Click (not Hover)", null, () => SetCfg.SetBool("fan-click", !SetCfg.GetBool("fan-click", false)));
                click.Checked = SetCfg.GetBool("fan-click", false);
                view.Add(click);
                list.Add(MenuEntry.Menu("View As", "grid", view));
            }
            if (looks.Count > 0) list.Add(MenuEntry.Menu("Customize", "pencil", looks));
            Wallpapers.AddNext(list);
            list.Add(MenuEntry.Item("Edit Widgets...", null, () => DeskWidgets.OpenGallery()));
            list.Add(DeskWidgets.HideEntry());
            var lockIcons = MenuEntry.Item(LockAll ? "Unlock Icon Positions" : "Lock Icon Positions", null, () => SetCfg.SetBool("dock-lock-all", !LockAll));
            lockIcons.Icon = LockAll ? "lock.open" : "lock";
            list.Add(lockIcons);
            list.Add(MenuEntry.Menu("Add to Dock", "dock", new List<MenuEntry>
            {
                MenuEntry.Item("Folder...", null, () => PromptAddFolder()),
                MenuEntry.Item("App or File...", null, () => PromptAddApp()),
                MenuEntry.Item("Website...", null, () => PromptAddWebsite())
            }));

            // The same frosted popup as the top bar's menus; it opens upward from the click, above the dock.
            Point screenAt = PointToScreen(at);
            MenuPopup menu = null;
            menu = new MenuPopup(list, screenAt, 0, () => { if (popup == menu) popup = null; });
            menu.launchpadGlass = true;
            Rectangle area = Screen.FromPoint(screenAt).Bounds;
            int pillTop = Top + (int)Math.Round(pillRect.Top);
            int clearTop = pillTop; // clear the hover title label (drawn Px(36) above the icon) with a DPI-scaled gap
            if (it != null) clearTop = Math.Min(clearTop, Top + (int)Math.Round(it.Rect.Top) - Px(38));
            menu.Top = Math.Max(area.Top + 4, clearTop - menu.Height - Px(8));
            popup = menu;
            menu.Show();
        }

        // Screen-space-relative Y above the hover title label (top = Rect.Top - 36px) plus an 8px gap; shared by the folder fan and preview card.
        int CardAnchorY(Item it)
        {
            // Use the icon's fully magnified (and bounced) top, not its current one, so the card stays above the label
            // even if the icon is still growing when the card opens. Label top = icon top - 36px.
            double full = it.Rect.Bottom + it.BounceHeight - BasePx * Math.Max(1.0, MaxScale);
            double top = Math.Min(it.Rect.Top, full);
            return (int)Math.Round(top - Px(36)) - Px(8);
        }

        static void CloseItem(Item it)
        {
            if (it == null || it.Handles == null) return;
            foreach (IntPtr h in it.Handles.ToList())
            {
                try { Win32.PostMessage(h, WinUtil.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }
                catch { }
            }
        }

        static void ForceCloseItem(Item it)
        {
            if (it == null) return;
            var pids = new HashSet<uint>();

            if (it.Handles != null)
            {
                foreach (IntPtr h in it.Handles)
                {
                    uint pid;
                    NativeMethods.GetWindowThreadProcessId(h, out pid);
                    if (pid != 0) pids.Add(pid);
                }
            }

            if (pids.Count == 0 && it.Kind == Kind.App && !string.IsNullOrEmpty(it.Target))
            {
                try
                {
                    string exeName = Path.GetFileNameWithoutExtension(it.Target);
                    foreach (var p in Process.GetProcessesByName(exeName))
                    {
                        try { if (!p.ProcessName.Equals("MacDock", StringComparison.OrdinalIgnoreCase)) pids.Add((uint)p.Id); } catch { }
                    }
                }
                catch { }
            }

            pids.Remove((uint)Process.GetCurrentProcess().Id); // force quit must never take the dock down with it
            Program.Log("FORCECLOSE " + it.Label + " pids=" + string.Join(",", pids));
            foreach (uint pid in pids)
            {
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                    {
                        p.Kill();
                    }
                }
                catch { }
            }
        }
        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            bool ok = e.Data.GetDataPresent(AppDragFormat) || e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText);
            e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
            UpdateDropTarget(e);
        }

        int ItemAtDrag(DragEventArgs e)
        {
            Point c = PointToClient(new Point(e.X, e.Y));
            return IndexAt(c.X, c.Y);
        }

        bool OverTrash(DragEventArgs e)
        {
            int i = ItemAtDrag(e);
            return i >= 0 && items[i].Kind == Kind.Trash;
        }

        // Folders dropped on a dock icon are pinned (not opened with the app or moved into a folder icon); hold Shift/Ctrl to move/copy into a folder icon instead.
        static bool PinsFolders(string[] files, Item target, int keyState)
        {
            if (files == null || files.Length == 0) return false;
            foreach (string f in files) if (!Directory.Exists(f)) return false;
            if (target.Kind == Kind.Folder && (keyState & 12) != 0) return false;
            return true;
        }

        static DragDropEffects Pick(DragDropEffects allowed, params DragDropEffects[] prefer)
        {
            foreach (DragDropEffects p in prefer) if ((allowed & p) != 0) return p;
            return DragDropEffects.None;
        }

        // Which effect (cursor) the icon under a file drag offers; also tracks the highlight and the hover dwell.
        void UpdateDropTarget(DragEventArgs e)
        {
            int i = ItemAtDrag(e);
            string[] files = e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
            if (i != dropIndex) { dropIndex = i; dropSince = DateTime.UtcNow; }
            Item hot = null;
            if (files != null && i >= 0)
            {
                Item it = items[i];
                DragDropEffects eff = DragDropEffects.None;
                if (it.Kind == Kind.Trash) eff = Pick(e.AllowedEffect, DragDropEffects.Move, DragDropEffects.Copy);
                else if (it.Kind == Kind.Widget && ImageWidget.Accepts(it.Target, files)) { eff = Pick(e.AllowedEffect, DragDropEffects.Copy, DragDropEffects.Link); if (eff != DragDropEffects.None) hot = it; }
                else if (PinsFolders(files, it, e.KeyState)) eff = Pick(e.AllowedEffect, DragDropEffects.Copy, DragDropEffects.Link, DragDropEffects.Move);
                else if (it.Kind == Kind.Folder) eff = DockDrop.Choose(files, Environment.ExpandEnvironmentVariables(it.Target), e.KeyState, e.AllowedEffect);
                else if (it.Kind == Kind.App && DockDrop.CanOpenWith(it.Target)) eff = Pick(e.AllowedEffect, DragDropEffects.Copy, DragDropEffects.Link, DragDropEffects.Move);
                else eff = Pick(e.AllowedEffect, DragDropEffects.Copy, DragDropEffects.Link, DragDropEffects.Move); // anything else just pins the file
                if (it.Kind != Kind.Trash && PinsFolders(files, it, e.KeyState)) e.Effect = eff;
                else if (it.Kind == Kind.Trash || it.Kind == Kind.Folder || it.Kind == Kind.App && DockDrop.CanOpenWith(it.Target))
                {
                    e.Effect = eff;
                    if (eff != DragDropEffects.None) hot = it;
                }
                else e.Effect = eff;
            }
            else if (files != null) e.Effect = Pick(e.AllowedEffect, DragDropEffects.Copy, DragDropEffects.Link, DragDropEffects.Move);
            if (hot != dropHot) { dropHot = hot; Redraw(); }
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            UpdateDropTarget(e);
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            // The cursor may be moving onto a window preview: that closes itself, so leave it alone.
            dropIndex = -1; dropSince = DateTime.MaxValue;
            if (dropHot != null) { dropHot = null; Redraw(); }
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            int di = ItemAtDrag(e);
            Item target = di >= 0 ? items[di] : null;
            dropIndex = -1; dropSince = DateTime.MaxValue;
            if (dropHot != null) { dropHot = null; Redraw(); }

            string[] dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (dropped != null && target != null)
            {
                if (target.Kind == Kind.Widget && ImageWidget.Accepts(target.Target, dropped)) { if (e.Effect != DragDropEffects.None) ImageWidget.Drop(target.Target, dropped); return; }
                if (target.Kind == Kind.Trash)
                {
                    // Deferred so the drag source (Explorer) isn't blocked while confirmation/progress UI shows.
                    BeginInvoke((Action)(() => { RecycleBin.Delete(dropped); RebuildItems(); }));
                    return;
                }
                if (target.Kind != Kind.Trash && PinsFolders(dropped, target, e.KeyState))
                {
                    foreach (string f in dropped) AddPath(f);
                    return;
                }
                if (target.Kind == Kind.Folder)
                {
                    string dest = Environment.ExpandEnvironmentVariables(target.Target);
                    DragDropEffects eff = DockDrop.Choose(dropped, dest, e.KeyState, e.AllowedEffect);
                    if (eff != DragDropEffects.None) DockDrop.Transfer((string[])dropped.Clone(), dest, eff, null);
                    return;
                }
                if (target.Kind == Kind.App && DockDrop.CanOpenWith(target.Target))
                {
                    string[] files = (string[])dropped.Clone();
                    Program.Mark = "Activate:closing-preview"; if (preview != null) preview.Close(); Program.Mark = "Activate:preview-closed";
                    if (DockDrop.OpenWith(target.Target, files) && target.Handles.Count == 0)
                    {
                        target.LaunchStart = DateTime.Now;
                        target.FocusUntil = DateTime.Now.AddSeconds(20);
                        target.BounceVelocity = LaunchSpeed;
                        refreshTimer.Interval = 500;
                    }
                    return;
                }
            }

            // From Mission Control: "name\ntarget".
            string app = e.Data.GetData(AppDragFormat) as string;
            if (app != null)
            {
                string[] parts = app.Split('\n');
                if (parts.Length == 2) AddApp(parts[0], parts[1]);
                return;
            }

            if (dropped != null)
            {
                foreach (string f in dropped) AddPath(f);
                return;
            }
            string text = e.Data.GetData(DataFormats.UnicodeText) as string;
            if (text != null) AddWebsite(text);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DeskWidgets.Stop();
                MinimizedDock.Stop();
                StageManager.Stop();
                Genie.Uninstall();
                WindowTheme.Uninstall();
                ReleaseBottom();
                TaskbarControl.Restore();
                foreach (Item it in items) it.ClearScaled();
                foreach (Bitmap b in iconCache.Values) b.Dispose();
                if (surface != null) surface.Dispose();
                if (popup != null) popup.Close();
                vsync.Dispose();
                animTimer.Dispose();
                refreshTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---------- icons ----------

        readonly Dictionary<string, KeyValuePair<long, DateTime>> iconStamp = new Dictionary<string, KeyValuePair<long, DateTime>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> prevKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static long FileStamp(string path)
        {
            try { AppInfo.Probe(path); if (!string.IsNullOrEmpty(path) && path.Length > 2 && path[1] == ':' && File.Exists(path)) return File.GetLastWriteTimeUtc(path).Ticks; } catch { }
            return 0;
        }

        Bitmap GetIcon(Item it, bool force = false)
        {
            Program.Mark = "GetIcon " + it.Target;
            bool shared = (it.Kind == Kind.Url && !it.Target.StartsWith("http", StringComparison.OrdinalIgnoreCase)) || it.Kind == Kind.Start || it.Kind == Kind.Mission || it.Kind == Kind.Launchpad;
            string key = shared ? "@" + it.Kind : it.Kind == Kind.Trash ? "@Trash" + DockScan.TrashFull() : it.Target;
            // Disk cache for stable icons (not http site icons, which start as a globe, nor the changing Trash / coloured folders).
            bool disk = it.Kind != Kind.Trash && it.Kind != Kind.Folder && !(it.Kind == Kind.Url && it.Target.StartsWith("http", StringComparison.OrdinalIgnoreCase));
            Bitmap bmp;
            if (iconCache.TryGetValue(key, out bmp))
            {
                // Refresh: the exe changed on disk, the entry is 10 minutes old, or a new window just appeared.
                // The refresh runs in the background; the current icon keeps showing until the new one is ready.
                if (!shared && it.Kind != Kind.Trash && it.Kind != Kind.Folder)
                {
                    KeyValuePair<long, DateTime> st; long stamp = DockScan.Stamp(it.Target);
                    if (force || !iconStamp.TryGetValue(key, out st) || st.Key != stamp || DateTime.UtcNow - st.Value > TimeSpan.FromMinutes(10))
                    {
                        iconStamp[key] = new KeyValuePair<long, DateTime>(stamp, DateTime.UtcNow);
                        IconWorker.Request(this, key, it, disk, true, 0);
                    }
                }
                if (it.Kind == Kind.Folder && FolderArt.RetryDue(it.Target)) IconWorker.Request(this, key, it, false, true, 0);
                return bmp;
            }
            // New icon: the worker loads it (disk cache first) or builds it. Wait a moment so it usually appears at once;
            // otherwise a placeholder shows and the real icon is swapped in when ready (IconReady).
            var waited = Stopwatch.StartNew(); // one budget per rebuild: many new icons on a busy drive must not add up
            bmp = IconWorker.Request(this, key, it, disk, force, Math.Max(0, iconWaitMs));
            iconWaitMs -= (int)waited.ElapsedMilliseconds;
            if (bmp != null)
            {
                iconCache[key] = bmp;
                iconStamp[key] = new KeyValuePair<long, DateTime>(DockScan.Stamp(it.Target), DateTime.UtcNow);
                return bmp;
            }
            if (it.Kind == Kind.Folder) return FolderColor.Apply(it.Target, FolderArt.Draw(IconSource));
            return placeholder ?? (placeholder = Tile(Logo()));
        }
        static Bitmap placeholder;
        int iconWaitMs = 150;
        readonly DateTime startedAt = DateTime.Now;

        void IconReady(string key, Bitmap bmp)
        {
            iconCache[key] = bmp; // a replaced bitmap is left to the GC: an item on screen may still draw it
            iconStamp[key] = new KeyValuePair<long, DateTime>(DockScan.Stamp(key.StartsWith("@") ? null : key), DateTime.UtcNow);
            // Icons finish in bursts: one rebuild for the lot, not one each (they added up to seconds of blocked UI).
            if (iconsIn == null) { iconsIn = new System.Windows.Forms.Timer { Interval = 120 }; iconsIn.Tick += (s, e) => { if (PopAnim.Busy) return; iconsIn.Stop(); RebuildItems(); }; }
            if (!iconsIn.Enabled) iconsIn.Start();
        }
        System.Windows.Forms.Timer iconsIn;

        static bool IsWebFallback(Item it)
        {
            // A web app with no icon found yet shows a stand-in for now: don't let that stick on disk.
            return it.Kind == Kind.App && Pwa.IsWebApp(it.Target, it.Label) && Pwa.OwnIcon(it.Target, it.Label) == null;
        }

        static Bitmap BuildIcon(Item it)
        {
            if (it.Target == ActivityTarget) return Tile(ActivityIcon.Render(256));
            if (it.Target != null && MacWindow.NameOf(it.Target) != null) return IconPack.ForName(MacWindow.NameOf(it.Target)) ?? Tile(MacWindow.IconOf(it.Target));
            if (it.Target == UacTarget) { try { return Tile(SystemIcons.Shield.ToBitmap()); } catch { } }
            if (it.Kind == Kind.App)
            {
                Bitmap cust = IconChoice.Custom(it.Target, it.Label);
                if (cust != null) return Tile(cust);
            }
            // An installed icon pack wins when it has a macOS counterpart for this app.
            Bitmap packed = IconPack.ForItem(it.Kind, it.Target, it.Label);
            if (packed != null) return packed;

            switch (it.Kind)
            {
                case Kind.Start:
                    return StartIcon();
                case Kind.Mission:
                    return MissionIcon();
                case Kind.Launchpad:
                    return LaunchpadIcon();
                case Kind.Trash:
                    return TrashIcon(DockScan.TrashFull()); // same state as the cache key
                case Kind.Folder:
                    // Folders keep their own artwork, like the folder stacks in the macOS dock.
                    return FolderColor.Apply(it.Target, FolderArt.Load(it.Target));
                case Kind.Url:
                    // Drawn here instead of asking Windows for the ".url" icon: that lookup runs the browser's icon
                    // handler, which tries to write to the Favorites folder and trips Controlled Folder Access.
                    if (it.Target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return GearIcon();
                    Bitmap site = SiteIcons.Get(it.Target); // the site's own icon once fetched; globe until then
                    return site != null ? Tile(ScaleIcon(site)) : WebIcon();
                default:
                    if (Pwa.IsWebApp(it.Target, it.Label))
                    {
                        // The installed icon, else the one its window carries; shown as it is (no tile plate).
                        Bitmap own = Pwa.OwnIcon(it.Target, it.Label);
                        if (own == null && it.WinIcon != null) own = new Bitmap(it.WinIcon);
                        if (own == null && !Pwa.IsWebAppId(Pwa.IdOfTarget(it.Target))) own = ShellIcons.Load(it.Target, IconSource);
                        return own != null ? ScaleIcon(own) : Tile(Logo()); // never fall back to the browser's icon
                    }
                    if (ShellIcons.IsAppsFolderItem(it.Target))
                        return Tile((it.WinIcon != null ? new Bitmap(it.WinIcon) : null) ?? ShellIcons.Load(it.Target, IconSource) ?? Logo());

                    Bitmap icon = null;
                    // 1) the Start-menu entry of the window's own app id; 2) one whose name matches (Store exes)
                    string aumid = it.Aumid;
                    if (aumid == null && it.Target.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var listed = AppDirectory.Match(it.Label);
                        if (listed != null) aumid = listed.Value.Value;
                    }
                    if (aumid != null)
                    {
                        icon = ShellIcons.Load(ShellIcons.AppsFolderPrefix + aumid, IconSource);
                        if (icon != null && IsBlank(icon)) { icon.Dispose(); icon = null; }
                        if (icon != null) return Tile(icon);
                    }
                    // 3) the exe's shell icon, unless it came back empty; 4) the associated icon; 5) the generic app icon
                    icon = LoadShellIcon(it.Target, 0, 0);
                    if (icon != null && IsBlank(icon)) { icon.Dispose(); icon = null; }
                    if (icon == null)
                    {
                        try { using (Icon i = Icon.ExtractAssociatedIcon(it.Target)) icon = ScaleIcon(i.ToBitmap()); if (IsBlank(icon)) { icon.Dispose(); icon = Logo(); } }
                        catch { icon = Logo(); }
                    }
                    return Tile(icon);
            }
        }

        // A web app's icon, only resized.
        internal static Bitmap Unstyled(Bitmap icon) { return ScaleIcon(icon); }

        // Pulls the 256px shell icon so it stays sharp when zoomed.
        internal static Bitmap LoadShellIcon(string path, uint extraFlags, uint attrs)
        {
            if (extraFlags == 0 && attrs == 0) { Bitmap own = ExeIcon(path); if (own != null) return own; }
            try
            {
                var info = new NativeMethods.SHFILEINFO();
                IntPtr ok = NativeMethods.SHGetFileInfo(path, attrs, ref info, (uint)Marshal.SizeOf(info), SHGFI_SYSICONINDEX | extraFlags);
                Guid iid = typeof(NativeMethods.IImageList).GUID;
                NativeMethods.IImageList list;
                if (ok != IntPtr.Zero && NativeMethods.SHGetImageList(SHIL_JUMBO, ref iid, out list) == 0)
                {
                    IntPtr hIcon = IntPtr.Zero;
                    list.GetIcon(info.iIcon, ILD_TRANSPARENT, ref hIcon);
                    Marshal.ReleaseComObject(list);
                    if (hIcon != IntPtr.Zero)
                    {
                        Bitmap big;
                        big = ShellIcons.FromHIcon(hIcon);
                        if (big == null) using (Icon icon = Icon.FromHandle(hIcon)) big = icon.ToBitmap();
                        NativeMethods.DestroyIcon(hIcon);
                        return ScaleIcon(big);
                    }
                }
            }
            catch { }
            return null;
        }

        // The largest frame in the exe's own icon group, scaled to IconSource; null if not an exe or it has no icon.
        // The shell's jumbo image list can hand back a stretched 32 px icon while its cache is cold (blurry dock icons).
        static Bitmap ExeIcon(string path)
        {
            try
            {
                if (path == null || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
                var h = new IntPtr[1]; var id = new uint[1];
                if (PrivateExtractIcons(path, 0, 256, 256, h, id, 1, 0) != 1 || h[0] == IntPtr.Zero) return null;
                Bitmap big;
                try { big = ShellIcons.FromHIcon(h[0]); } finally { DestroyIcon(h[0]); }
                if (big == null) return null;
                if (IsBlank(big)) { big.Dispose(); return null; }
                return ScaleIcon(big);
            }
            catch { return null; }
        }

        // The macOS Trash (TrashArt.cs); the Windows shell icon is only the fallback.
        static Bitmap TrashIcon(bool full)
        {
            try { return TrashArt.Draw(IconSource, full, !Theme.Light); }
            catch { }
            try
            {
                int idx = RecycleBin.IconIndex(full);
                Guid iid = typeof(NativeMethods.IImageList).GUID;
                NativeMethods.IImageList list;
                if (idx >= 0 && NativeMethods.SHGetImageList(SHIL_JUMBO, ref iid, out list) == 0)
                {
                    IntPtr hIcon = IntPtr.Zero;
                    list.GetIcon(idx, ILD_TRANSPARENT, ref hIcon);
                    Marshal.ReleaseComObject(list);
                    if (hIcon != IntPtr.Zero)
                    {
                        Bitmap big = ShellIcons.FromHIcon(hIcon);
                        if (big == null) using (Icon icon = Icon.FromHandle(hIcon)) big = icon.ToBitmap();
                        NativeMethods.DestroyIcon(hIcon);
                        return ScaleIcon(big);
                    }
                }
            }
            catch { }
            return Logo();
        }

        static Bitmap ScaleIcon(Bitmap src)
        {
            var dst = new Bitmap(IconSource, IconSource);
            using (src)
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY); // no faded half-pixel rim
                    g.DrawImage(src, new Rectangle(0, 0, IconSource, IconSource), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                }
            }
            return dst;
        }

        // Puts the icon on a macOS-style rounded-square tile. Light icons get a dark tile so they stay visible.
        internal static Bitmap Tile(Bitmap icon)
        {
            int S = IconSource;
            // Icons that already are a full rounded-square tile (macOS-style, transparent corners) keep their own shape:
            // no extra plate behind them, scaled so the tile fills the slot.
            Rectangle full;
            if (IsFullTile(icon, out full))
            {
                var bare = new Bitmap(S, S);
                using (Graphics g = Graphics.FromImage(bare))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);
                    // Bounds were sampled on a coarse grid with A>100, which clips the soft anti-aliased rim: grow the crop so the edge stays smooth.
                    int pad = Math.Max(2, full.Width / 40);
                    var crop = Rectangle.Intersect(new Rectangle(full.X - pad, full.Y - pad, full.Width + 2 * pad, full.Height + 2 * pad), new Rectangle(0, 0, icon.Width, icon.Height));
                    using (var ia = new System.Drawing.Imaging.ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(icon, new Rectangle(1, 1, S - 2, S - 2), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                icon.Dispose();
                return bare;
            }

            // Solid square tiles (Windows UWP / Store apps like Maps, Movies & TV, Cortana):
            // reshape into a full macOS squircle with a refined vertical gradient instead of boxing a square inside a white plate.
            Rectangle sqBox;
            Color sqBg;
            bool hasSolidBg;
            if (IsSquareTile(icon, out sqBox, out sqBg, out hasSolidBg))
            {
                Bitmap reshaped = ReshapeSquareTile(icon, sqBox, sqBg, hasSolidBg, S);
                icon.Dispose();
                return reshaped;
            }

            Color top, bottom;
            if (AverageLuminance(icon) > 0.72)
            {
                top = Color.FromArgb(84, 90, 110);
                bottom = Color.FromArgb(38, 42, 56);
            }
            else
            {
                top = Color.FromArgb(255, 255, 255);
                bottom = Color.FromArgb(234, 238, 246);
            }

            var tile = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(tile))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath path = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, top, bottom, 90f))
                using (var rim = new Pen(Color.FromArgb(140, 255, 255, 255), 1.3f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(rim, path);
                }

                float inner = S * 0.68f;
                g.DrawImage(icon, (S - inner) / 2f, (S - inner) / 2f, inner, inner);
            }
            icon.Dispose();
            return tile;
        }

        static Color ShiftTone(Color c, float delta)
        {
            if (delta >= 0)
            {
                int r = (int)Math.Min(255, c.R + (255 - c.R) * delta);
                int g = (int)Math.Min(255, c.G + (255 - c.G) * delta);
                int b = (int)Math.Min(255, c.B + (255 - c.B) * delta);
                return Color.FromArgb(255, r, g, b);
            }
            float k = Math.Max(0f, 1f + delta);
            return Color.FromArgb(255, (int)(c.R * k), (int)(c.G * k), (int)(c.B * k));
        }

        static int ChannelDist(Color a, Color b)
        {
            return Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
        }

        static bool IsSquareTile(Bitmap icon, out Rectangle bounds, out Color solidBg, out bool hasSolidBg)
        {
            bounds = Rectangle.Empty;
            solidBg = Color.Empty;
            hasSolidBg = false;
            try
            {
                int w = icon.Width, h = icon.Height, minX = w, minY = h, maxX = -1, maxY = -1;
                for (int y = 0; y < h; y += 2)
                    for (int x = 0; x < w; x += 2)
                        if (icon.GetPixel(x, y).A > 100)
                        {
                            if (x < minX) minX = x; if (x > maxX) maxX = x;
                            if (y < minY) minY = y; if (y > maxY) maxY = y;
                        }
                if (maxX < 0) return false;
                int bw = Math.Min(w - minX, maxX - minX + 2), bh = Math.Min(h - minY, maxY - minY + 2);
                if (bw < w * 0.45 || bh < h * 0.45 || Math.Abs(bw - bh) > Math.Max(bw, bh) * 0.14) return false;

                int inset = Math.Max(1, Math.Min(3, bw / 20));
                int cx0 = Math.Min(w - 1, minX + inset), cy0 = Math.Min(h - 1, minY + inset);
                int cx1 = Math.Max(0, minX + bw - 1 - inset), cy1 = Math.Max(0, minY + bh - 1 - inset);
                int opaqueCorners = 0;
                if (icon.GetPixel(cx0, cy0).A > 180) opaqueCorners++;
                if (icon.GetPixel(cx1, cy0).A > 180) opaqueCorners++;
                if (icon.GetPixel(cx0, cy1).A > 180) opaqueCorners++;
                if (icon.GetPixel(cx1, cy1).A > 180) opaqueCorners++;
                if (opaqueCorners < 3) return false;

                int solid = 0, total = 0;
                for (int y = minY; y < minY + bh; y += 2)
                    for (int x = minX; x < minX + bw; x += 2) { total++; if (icon.GetPixel(x, y).A > 200) solid++; }
                if (total == 0 || solid < total * 0.85) return false;

                bounds = new Rectangle(minX, minY, bw, bh);

                // Sample a ring just inside the tile border to detect uniform UWP accent-color backgrounds.
                var border = new List<Color>();
                int ring = Math.Max(2, bw / 14);
                int bx0 = Math.Min(w - 1, minX + ring), bx1 = Math.Max(0, minX + bw - 1 - ring);
                int by0 = Math.Min(h - 1, minY + ring), by1 = Math.Max(0, minY + bh - 1 - ring);
                for (int x = bx0; x <= bx1; x += 2) { border.Add(icon.GetPixel(x, by0)); border.Add(icon.GetPixel(x, by1)); }
                for (int y = by0; y <= by1; y += 2) { border.Add(icon.GetPixel(bx0, y)); border.Add(icon.GetPixel(bx1, y)); }
                if (border.Count > 0)
                {
                    Color best = border[0];
                    int bestCount = 0;
                    for (int i = 0; i < border.Count; i++)
                    {
                        Color c = border[i];
                        if (c.A < 200) continue;
                        int cnt = 0;
                        for (int j = 0; j < border.Count; j++)
                            if (border[j].A >= 200 && ChannelDist(c, border[j]) <= 24) cnt++;
                        if (cnt > bestCount) { bestCount = cnt; best = c; }
                    }
                    if (bestCount >= border.Count * 72 / 100)
                    {
                        int sr = 0, sg = 0, sb = 0, sc = 0;
                        for (int i = 0; i < border.Count; i++)
                            if (border[i].A >= 200 && ChannelDist(best, border[i]) <= 24) { sr += border[i].R; sg += border[i].G; sb += border[i].B; sc++; }
                        if (sc > 0) { solidBg = Color.FromArgb(255, sr / sc, sg / sc, sb / sc); hasSolidBg = true; }
                    }
                }
                return true;
            }
            catch { return false; }
        }

        static Bitmap ReshapeSquareTile(Bitmap icon, Rectangle box, Color solidBg, bool hasSolidBg, int S)
        {
            var dst = new Bitmap(S, S, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                float rad = S * 0.225f;

                if (hasSolidBg)
                {
                    // Detect foreground glyph bounds inside the solid UWP tile.
                    int gx0 = box.Right, gy0 = box.Bottom, gx1 = box.Left - 1, gy1 = box.Top - 1;
                    int margin = Math.Max(2, box.Width / 16);
                    for (int y = box.Top + margin; y < box.Bottom - margin; y++)
                        for (int x = box.Left + margin; x < box.Right - margin; x++)
                        {
                            Color c = icon.GetPixel(x, y);
                            if (c.A > 120 && ChannelDist(c, solidBg) > 32)
                            {
                                if (x < gx0) gx0 = x; if (x > gx1) gx1 = x;
                                if (y < gy0) gy0 = y; if (y > gy1) gy1 = y;
                            }
                        }

                    using (GraphicsPath path = RoundedRect(rect, rad))
                    {
                        Color top = ShiftTone(solidBg, 0.16f);
                        Color bottom = ShiftTone(solidBg, -0.15f);
                        using (var fill = new LinearGradientBrush(rect, top, bottom, 90f))
                            g.FillPath(fill, path);

                        int gw = gx1 - gx0 + 1, gh = gy1 - gy0 + 1;
                        if (gx1 >= gx0 && gw >= 4 && gh >= 4 && gw < box.Width * 0.78f && gh < box.Height * 0.78f)
                        {
                            // Extract the centered glyph with smooth alpha matting against the solid UWP backdrop, then scale nicely.
                            int pad = 2;
                            int sx = Math.Max(box.Left, gx0 - pad), sy = Math.Max(box.Top, gy0 - pad);
                            int sw = Math.Min(box.Right - sx, gw + pad * 2), sh = Math.Min(box.Bottom - sy, gh + pad * 2);
                            using (var glyph = new Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                            {
                                for (int y = 0; y < sh; y++)
                                    for (int x = 0; x < sw; x++)
                                    {
                                        Color c = icon.GetPixel(sx + x, sy + y);
                                        int d = ChannelDist(c, solidBg);
                                        int a = d <= 16 ? 0 : d >= 44 ? c.A : (c.A * (d - 16) / 28);
                                        glyph.SetPixel(x, y, Color.FromArgb(a, c.R, c.G, c.B));
                                    }
                                float targetSpan = S * 0.54f;
                                float scale = targetSpan / Math.Max(sw, sh);
                                float dw = sw * scale, dh = sh * scale;
                                g.SetClip(path);
                                g.DrawImage(glyph, (S - dw) / 2f, (S - dh) / 2f, dw, dh);
                                g.ResetClip();
                            }
                        }
                        else
                        {
                            g.SetClip(path);
                            using (var ia = new System.Drawing.Imaging.ImageAttributes())
                            {
                                ia.SetWrapMode(WrapMode.TileFlipXY);
                                g.DrawImage(icon, new Rectangle(1, 1, S - 2, S - 2), box.X, box.Y, box.Width, box.Height, GraphicsUnit.Pixel, ia);
                            }
                            g.ResetClip();
                        }

                        // Subtle macOS top sheen & inner rim.
                        using (var sheen = new LinearGradientBrush(rect, Color.FromArgb(36, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                            g.FillPath(sheen, path);
                        using (var rim = new Pen(Color.FromArgb(85, 255, 255, 255), 1.2f))
                            g.DrawPath(rim, path);
                    }
                }
                else
                {
                    using (GraphicsPath path = RoundedRect(rect, rad))
                    {
                        g.SetClip(path);
                        using (var ia = new System.Drawing.Imaging.ImageAttributes())
                        {
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(icon, new Rectangle(1, 1, S - 2, S - 2), box.X, box.Y, box.Width, box.Height, GraphicsUnit.Pixel, ia);
                        }
                        g.ResetClip();
                        using (var rim = new Pen(Color.FromArgb(75, 255, 255, 255), 1.2f))
                            g.DrawPath(rim, path);
                    }
                }
            }
            return dst;
        }

        // A "full tile" icon: transparent corners, and a large, almost solid, roughly square body (bounds filled > 85%).
        static bool IsFullTile(Bitmap icon, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            try
            {
                int w = icon.Width, h = icon.Height, minX = w, minY = h, maxX = -1, maxY = -1;
                for (int y = 0; y < h; y += 2)
                    for (int x = 0; x < w; x += 2)
                        if (icon.GetPixel(x, y).A > 100)
                        {
                            if (x < minX) minX = x; if (x > maxX) maxX = x;
                            if (y < minY) minY = y; if (y > maxY) maxY = y;
                        }
                if (maxX < 0) return false;
                int bw = maxX - minX + 2, bh = maxY - minY + 2;
                if (bw < w * 0.6 || bh < h * 0.6 || Math.Abs(bw - bh) > Math.Max(bw, bh) * 0.06) return false;
                if (icon.GetPixel(minX, minY).A > 100) return false; // top-left corner of the body must be rounded away
                int solid = 0, total = 0;
                for (int y = minY; y <= maxY; y += 2)
                    for (int x = minX; x <= maxX; x += 2) { total++; if (icon.GetPixel(x, y).A > 200) solid++; }
                if (total == 0 || solid < total * 0.85) return false;
                bounds = new Rectangle(minX, minY, bw, bh);
                return true;
            }
            catch { return false; }
        }

        // The MacDock logo (embedded exe icon): used for every window and as the fallback so no icon is ever empty.
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[] ids, uint n, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        // The embedded logo at an exact size (crisp: picks the matching frame from the exe's icon group instead of upscaling 32 px).
        static Icon LogoSized(int px)
        {
            try
            {
                var h = new IntPtr[1]; var id = new uint[1];
                if (PrivateExtractIcons(Application.ExecutablePath, 0, px, px, h, id, 1, 0) == 1 && h[0] != IntPtr.Zero)
                    using (Icon tmp = Icon.FromHandle(h[0])) { Icon c = (Icon)tmp.Clone(); DestroyIcon(h[0]); return c; }
            }
            catch { }
            return null;
        }
        internal static Icon LogoIcon()
        {
            Icon i = LogoSized(48); if (i != null) return i;
            try { i = Icon.ExtractAssociatedIcon(Application.ExecutablePath); if (i != null) return i; } catch { }
            return (Icon)SystemIcons.Application.Clone();
        }
        internal static Bitmap Logo()
        {
            using (Icon i = LogoSized(256) ?? LogoIcon()) return ScaleIcon(i.ToBitmap());
        }
        // True when (nearly) every pixel is transparent: the shell returns that for some Store exes.
        static bool IsBlank(Bitmap icon)
        {
            try
            {
                for (int y = 0; y < icon.Height; y += 4)
                    for (int x = 0; x < icon.Width; x += 4)
                        if (icon.GetPixel(x, y).A > 16) return false;
            }
            catch { return false; }
            return true;
        }

        static double AverageLuminance(Bitmap icon)
        {
            using (var small = new Bitmap(icon, 16, 16))
            {
                double sum = 0;
                int count = 0;
                for (int y = 0; y < 16; y++)
                {
                    for (int x = 0; x < 16; x++)
                    {
                        Color c = small.GetPixel(x, y);
                        if (c.A < 40) continue;
                        sum += (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
                        count++;
                    }
                }
                return count == 0 ? 0.5 : sum / count;
            }
        }

        // A gear on a graphite plate: the Settings icon when no icon pack is installed.
        static Bitmap GearIcon()
        {
            int S = IconSource;
            var bmp = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath plate = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(172, 178, 190), Color.FromArgb(98, 103, 116), 90f))
                using (var rim = new Pen(Color.FromArgb(120, 255, 255, 255), 1.5f))
                {
                    g.FillPath(fill, plate);
                    g.DrawPath(rim, plate);
                }

                // Eight teeth around a ring, with a hole in the middle.
                float c = S / 2f, outer = S * 0.33f, inner = S * 0.255f;
                const int teeth = 8;
                var points = new List<PointF>();
                for (int i = 0; i < teeth; i++)
                {
                    double a0 = Math.PI * 2 * i / teeth;
                    double step = Math.PI * 2 / teeth;
                    foreach (double[] p in new[] { new[] { 0.0, inner }, new[] { 0.16, outer }, new[] { 0.34, outer }, new[] { 0.5, inner } })
                    {
                        double a = a0 + step * p[0];
                        points.Add(new PointF(c + (float)(Math.Cos(a) * p[1]), c + (float)(Math.Sin(a) * p[1])));
                    }
                }
                using (var gear = new GraphicsPath())
                {
                    gear.AddPolygon(points.ToArray());
                    gear.AddEllipse(c - S * 0.1f, c - S * 0.1f, S * 0.2f, S * 0.2f); // hole (even-odd fill)
                    using (var body = new LinearGradientBrush(rect, Color.FromArgb(250, 250, 252), Color.FromArgb(214, 218, 226), 90f))
                        g.FillPath(body, gear);
                }
            }
            return bmp;
        }

        // A globe on a blue plate for websites and other links.
        static Bitmap WebIcon()
        {
            int S = IconSource;
            var bmp = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath plate = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(90, 190, 255), Color.FromArgb(10, 110, 230), 90f))
                using (var rim = new Pen(Color.FromArgb(120, 255, 255, 255), 1.5f))
                {
                    g.FillPath(fill, plate);
                    g.DrawPath(rim, plate);
                }

                float c = S / 2f, r = S * 0.30f;
                using (var pen = new Pen(Color.FromArgb(240, 255, 255, 255), 2.6f))
                {
                    g.DrawEllipse(pen, c - r, c - r, r * 2, r * 2);
                    g.DrawEllipse(pen, c - r * 0.45f, c - r, r * 0.9f, r * 2);   // meridian
                    g.DrawLine(pen, c - r, c, c + r, c);                         // equator
                    g.DrawArc(pen, c - r, c - r * 0.55f, r * 2, r * 1.1f, 0, 180); // parallels
                    g.DrawArc(pen, c - r, c - r * 0.55f, r * 2, r * 1.1f, 180, 180);
                }
            }
            return bmp;
        }

        // Three overlapping windows on a dark plate, like the Mission Control icon.
        static Bitmap MissionIcon()
        {
            int S = IconSource;
            var bmp = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath plate = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(70, 74, 96), Color.FromArgb(28, 30, 42), 90f))
                using (var rim = new Pen(Color.FromArgb(110, 255, 255, 255), 1.5f))
                {
                    g.FillPath(fill, plate);
                    g.DrawPath(rim, plate);
                }

                float w = S * 0.30f, h = S * 0.22f;
                DrawWindowGlyph(g, S * 0.14f, S * 0.22f, w, h);
                DrawWindowGlyph(g, S * 0.56f, S * 0.22f, w, h);
                DrawWindowGlyph(g, S * 0.35f, S * 0.54f, w, h);
            }
            return bmp;
        }

        static void DrawWindowGlyph(Graphics g, float x, float y, float w, float h)
        {
            var r = new RectangleF(x, y, w, h);
            using (GraphicsPath p = RoundedRect(r, 4))
            using (var fill = new SolidBrush(Color.FromArgb(70, 255, 255, 255)))
            using (var pen = new Pen(Color.FromArgb(230, 255, 255, 255), 2f))
            using (var bar = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
            {
                g.FillPath(fill, p);
                g.DrawPath(pen, p);
                g.FillRectangle(bar, x + 3, y + 3, w - 6, 3);
            }
        }

        // A grid of colored squares, like Launchpad.
        static Bitmap LaunchpadIcon()
        {
            int S = IconSource;
            var bmp = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath plate = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(250, 250, 252), Color.FromArgb(206, 210, 222), 90f))
                using (var rim = new Pen(Color.FromArgb(120, 255, 255, 255), 1.5f))
                {
                    g.FillPath(fill, plate);
                    g.DrawPath(rim, plate);
                }

                Color[] colors =
                {
                    Color.FromArgb(255, 69, 58), Color.FromArgb(255, 159, 10), Color.FromArgb(255, 214, 10),
                    Color.FromArgb(52, 199, 89), Color.FromArgb(10, 132, 255), Color.FromArgb(94, 92, 230),
                    Color.FromArgb(191, 90, 242), Color.FromArgb(255, 55, 95), Color.FromArgb(100, 210, 255)
                };
                float cell = S * 0.19f, gap = S * 0.06f, start = (S - (3 * cell + 2 * gap)) / 2f;
                for (int i = 0; i < 9; i++)
                {
                    using (GraphicsPath p = RoundedRect(new RectangleF(start + (i % 3) * (cell + gap), start + (i / 3) * (cell + gap), cell, cell), 5))
                    using (var b = new SolidBrush(colors[i]))
                        g.FillPath(b, p);
                }
            }
            return bmp;
        }

        // The Start item replaces the hidden taskbar's Start button.
        static Bitmap StartIcon()
        {
            int S = IconSource;
            var bmp = new Bitmap(S, S);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1.5f, 1.5f, S - 3, S - 3);
                using (GraphicsPath path = RoundedRect(rect, S * 0.225f))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(70, 160, 255), Color.FromArgb(0, 84, 190), 90f))
                using (var rim = new Pen(Color.FromArgb(120, 255, 255, 255), 1.5f))
                using (var white = new SolidBrush(Color.White))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(rim, path);

                    float pane = S * 0.2f, gap = S * 0.04f, start = (S - (2 * pane + gap)) / 2f;
                    for (int row = 0; row < 2; row++)
                        for (int col = 0; col < 2; col++)
                            g.FillRectangle(white, start + col * (pane + gap), start + row * (pane + gap), pane, pane);
                }
            }
            return bmp;
        }

        // ---------- running windows ----------

        static readonly Dictionary<uint, string> PathCache = new Dictionary<uint, string>();
        static readonly Dictionary<IntPtr, uint> FramePid = new Dictionary<IntPtr, uint>(); // UWP frame window -> real app pid

        // Returns visible, titled app windows grouped by their exe path.
        internal static Dictionary<string, List<IntPtr>> EnumerateRunningWindows()
        {
            var result = new Dictionary<string, List<IntPtr>>(StringComparer.OrdinalIgnoreCase);
            var seenPids = new HashSet<uint>();
            uint self;
            using (Process me = Process.GetCurrentProcess()) self = (uint)me.Id;
            var className = new StringBuilder(256);

            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd)) return true;

                int ex = NativeMethods.GetWindowLong(hWnd, GWL_EXSTYLE);
                int sty = NativeMethods.GetWindowLong(hWnd, -16); // GWL_STYLE
                bool appWin = (ex & WS_EX_APPWINDOW) != 0, captioned = (sty & 0xC00000) == 0xC00000;
                if ((ex & WS_EX_TOOLWINDOW) != 0 && !appWin) return true;
                // Untitled windows still count when they look like a real app window (captioned or asking for a taskbar button).
                if (NativeMethods.GetWindowTextLength(hWnd) == 0 && (!(appWin || captioned) || (ex & 0x08000000) != 0)) return true; // WS_EX_NOACTIVATE

                int cloaked;
                if (NativeMethods.DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) return true;

                className.Clear();
                NativeMethods.GetClassName(hWnd, className, className.Capacity);
                string cls = className.ToString();
                if (cls == "ApplicationFrameWindow" && NativeMethods.GetWindowTextLength(hWnd) == 0) return true; // blank UWP shell frames
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return true;

                uint pid;
                NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                if (pid == self)
                {
                    // MacDock's own windows are hidden from the dock, except Settings and Activity Monitor: minimizing keeps them here.
                    var title = new StringBuilder(64);
                    Win32.GetWindowText(hWnd, title, title.Capacity);
                    if (title.ToString() != "MacDock Settings" && hWnd != TaskMgr.WindowHandle && !MacWindow.IsOne(hWnd)) return true;
                }

                // Owned windows (dialogs, pop-ups) are not taskbar buttons unless they ask for one, like the native taskbar.
                // Exception: a captioned window whose owner is hidden is the app's real main window (Delphi / Java / Qt style apps).
                if (!appWin)
                {
                    IntPtr owner = NativeMethods.GetWindow(hWnd, 4); // GW_OWNER
                    if (owner != IntPtr.Zero && (NativeMethods.IsWindowVisible(owner) || !captioned)) return true;
                }

                string exe;
                if (cls == "ApplicationFrameWindow")
                {
                    // A UWP / Settings window is hosted by ApplicationFrameHost.exe; the real app owns a CoreWindow child.
                    uint childPid = 0, hostPid = pid;
                    NativeMethods.EnumChildWindows(hWnd, (c, lp) =>
                    {
                        uint cp; NativeMethods.GetWindowThreadProcessId(c, out cp);
                        if (cp != 0 && cp != hostPid) { childPid = cp; return false; }
                        return true;
                    }, IntPtr.Zero);
                    // A minimized / suspended UWP window drops its CoreWindow child: reuse the pid seen while it was open,
                    // otherwise the window groups under ApplicationFrameHost and the dock shows the fallback logo.
                    lock (FramePid)
                    {
                        if (childPid != 0) FramePid[hWnd] = childPid;
                        else if (FramePid.TryGetValue(hWnd, out childPid)) { }
                    }
                    if (childPid != 0) pid = childPid;
                }
                seenPids.Add(pid);
                exe = null;
                lock (PathCache) PathCache.TryGetValue(pid, out exe);
                if (exe == null)
                {
                    exe = ProcessPath(pid);
                    if (exe != null) lock (PathCache) PathCache[pid] = exe; // a failed lookup (elevated / protected process) is retried next refresh
                }
                if (exe == null) exe = "elevated:" + cls; // access denied: still list the window, grouped by class
                // A pending UAC prompt waits as this minimized window until its taskbar button is clicked. The dock hides the
                // taskbar, so it must surface (and show) it itself, or the prompt stays invisible.
                if (cls.StartsWith("$$$Secure UAP Dummy Window", StringComparison.Ordinal)) exe = UacTarget;

                // A Brave / Edge / Chrome web app is its own app: group its windows under its AppsFolder id, not under
                // the browser's exe, so it neither merges into the browser nor into other web apps.
                if (cls == "Chrome_WidgetWin_1")
                {
                    string aumid = Pwa.AumidOfWindow(hWnd);
                    if (Pwa.IsWebAppId(aumid)) exe = Pwa.TargetFor(aumid);
                }

                // Safari (Aero Browser): a web app ("--app=URL" process) is its own app, not part of the browser's windows.
                if (exe.EndsWith("AeroBrowser.exe", StringComparison.OrdinalIgnoreCase))
                {
                    string cmd = CmdLineOf(pid);
                    int ai = cmd.IndexOf("--app=", StringComparison.OrdinalIgnoreCase);
                    if (ai >= 0)
                    {
                        string url = cmd.Substring(ai + 6).TrimStart('"');
                        int e1 = url.IndexOfAny(new[] { '"', ' ' }); if (e1 >= 0) url = url.Substring(0, e1);
                        int sc = url.IndexOf("://", StringComparison.Ordinal); if (sc >= 0) url = url.Substring(sc + 3);
                        int sl = url.IndexOf('/'); if (sl >= 0) url = url.Substring(0, sl);
                        if (url.Length > 0) exe = Pwa.TargetFor("Safari._app_" + url);
                    }
                }

                if (hWnd == TaskMgr.WindowHandle) exe = ActivityTarget; // its own tile and icon, not MacDock's
                string ownApp = MacWindow.TargetOf(hWnd); if (ownApp != null) exe = ownApp;

                List<IntPtr> handles;
                if (!result.TryGetValue(exe, out handles))
                {
                    handles = new List<IntPtr>();
                    result[exe] = handles;
                }
                handles.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            // Evict exited PIDs and closed UWP frame handles so caches never leak or misgroup reused PIDs/HWNDs.
            lock (PathCache)
            {
                if (PathCache.Count > seenPids.Count)
                {
                    var deadPids = new List<uint>();
                    foreach (uint p in PathCache.Keys) if (!seenPids.Contains(p)) deadPids.Add(p);
                    foreach (uint p in deadPids) PathCache.Remove(p);
                }
            }
            lock (FramePid)
            {
                if (FramePid.Count > 16)
                {
                    var deadFrames = new List<IntPtr>();
                    foreach (IntPtr fh in FramePid.Keys) if (!NativeMethods.IsWindow(fh)) deadFrames.Add(fh);
                    foreach (IntPtr fh in deadFrames) FramePid.Remove(fh);
                }
            }

            return result;
        }

        internal const string UacTarget = "uac:pending";
        internal const string ActivityTarget = "macdock:activity";
        static readonly HashSet<IntPtr> UacSurfaced = new HashSet<IntPtr>();

        // Restores each pending UAC prompt once, which makes Windows switch to the secure desktop (what a taskbar click does).
        static void SurfaceUac(Dictionary<string, List<IntPtr>> running)
        {
            List<IntPtr> w;
            if (!running.TryGetValue(UacTarget, out w)) { UacSurfaced.Clear(); return; }
            foreach (IntPtr h in w)
            {
                // The prompt belongs to an elevated SYSTEM process, so ShowWindow / SetForegroundWindow are blocked by UIPI.
                // SwitchToThisWindow (what a taskbar click uses) is not. Retry every refresh until it is no longer minimized.
                if (!NativeMethods.IsIconic(h)) { UacSurfaced.Add(h); continue; }
                try { SwitchToThisWindow(h, true); } catch (Exception ex) { Program.Log(ex); }
            }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);

        internal static string ProcessPath(uint pid)
        {
            // PROCESS_QUERY_LIMITED_INFORMATION works on elevated (admin) processes; Process.MainModule does not.
            IntPtr h = NativeMethods.OpenProcess(0x1000, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int n = sb.Capacity;
                    if (NativeMethods.QueryFullProcessImageName(h, 0, sb, ref n)) return sb.ToString();
                }
                catch { }
                finally { NativeMethods.CloseHandle(h); }
            }
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                    return p.MainModule.FileName;
            }
            catch
            {
                return null;
            }
        }
    }
}
