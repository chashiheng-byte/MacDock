// Captures desktop chat/app message alerts that do not write to Windows' Toast database (Weixin/WeChat, QQ,
// DingTalk, Feishu/Lark, Slack, Discord, Telegram, etc., or whenever Windows' native Toast switch is off)
// and delivers them through MacDock's macOS top-right notification banners and Island feed.
//
// Purely uses supported Win32 APIs (RegisterShellHookWindow for HSHELL_FLASH + out-of-context EVENT_OBJECT_SHOW
// for known IM notification popups): no DLL injection, no UIA polling, zero impact on target processes.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    static class ShellNotices
    {
        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
        delegate bool EnumProc(IntPtr hwnd, IntPtr param);

        [DllImport("user32.dll")] static extern bool RegisterShellHookWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool DeregisterShellHookWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Win32.RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int count);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr param);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        const int HSHELL_FLASH = 0x8006;
        const uint EVENT_OBJECT_SHOW = 0x8002;
        const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
        const int MaxItems = 20;
        const long IdBase = -2000000000L; // distinct negative range from PhoneLink (-1..-999999)

        static readonly uint self = (uint)Process.GetCurrentProcess().Id;
        static readonly object gate = new object();
        static readonly List<NotificationInfo> items = new List<NotificationInfo>();
        static readonly Dictionary<string, int> lastSent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> lastToast = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static long nextId = IdBase;

        // Well-known chat / IM executables for friendly display names and popup-window mirroring.
        static readonly Dictionary<string, string> ChatNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "weixin", "微信" },
            { "wechat", "微信" },
            { "wechatappex", "微信" },
            { "qq", "QQ" },
            { "tim", "TIM" },
            { "wxwork", "企业微信" },
            { "dingtalk", "钉钉" },
            { "feishu", "飞书" },
            { "lark", "飞书" },
            { "telegram", "Telegram" },
            { "discord", "Discord" },
            { "slack", "Slack" },
            { "teams", "Microsoft Teams" },
            { "ms-teams", "Microsoft Teams" }
        };

        sealed class ListenerWindow : Form
        {
            uint shellMsg;
            IntPtr showHook;
            WinEventProc showProc;

            public ListenerWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Size = new System.Drawing.Size(1, 1);
                Location = new System.Drawing.Point(-32000, -32000);
                CreateHandle();
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= 0x80 | 0x08000000; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                    return cp;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                try
                {
                    shellMsg = RegisterWindowMessage("SHELLHOOK");
                    RegisterShellHookWindow(Handle);
                }
                catch (Exception ex) { Program.Log("ShellNotices hook: " + ex.Message); }
                try
                {
                    showProc = OnShowEvent;
                    showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, showProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                }
                catch (Exception ex) { Program.Log("ShellNotices show-hook: " + ex.Message); }
            }

            protected override void WndProc(ref Message m)
            {
                if (shellMsg != 0 && (uint)m.Msg == shellMsg)
                {
                    int code = unchecked((int)m.WParam.ToInt64());
                    if (code == HSHELL_FLASH && m.LParam != IntPtr.Zero)
                        HandleFlash(m.LParam);
                }
                base.WndProc(ref m);
            }

            protected override void Dispose(bool disposing)
            {
                try { if (showHook != IntPtr.Zero) { UnhookWinEvent(showHook); showHook = IntPtr.Zero; } } catch { }
                try { if (IsHandleCreated) DeregisterShellHookWindow(Handle); } catch { }
                base.Dispose(disposing);
            }
        }

        static ListenerWindow listener;

        // UI thread.
        public static void Start()
        {
            if (listener != null) return;
            try { listener = new ListenerWindow(); }
            catch (Exception ex) { Program.Log("ShellNotices start: " + ex.Message); }
        }

        // Called by NotificationFeed when a real Windows Toast arrives so a simultaneous taskbar flash won't duplicate it.
        public static void NoteToast(string app, string appId)
        {
            int now = Environment.TickCount;
            lock (gate)
            {
                if (!string.IsNullOrEmpty(app)) lastToast[app] = now;
                if (!string.IsNullOrEmpty(appId))
                {
                    lastToast[appId] = now;
                    try
                    {
                        string exe = Path.GetFileNameWithoutExtension(appId);
                        if (!string.IsNullOrEmpty(exe)) lastToast[exe] = now;
                    }
                    catch { }
                }
            }
        }

        public static void Forget(long id) { lock (gate) items.RemoveAll(x => x.Id == id); }
        public static void ForgetAll() { lock (gate) items.Clear(); }
        public static bool Owns(long id) { return id <= IdBase; }

        public static List<NotificationInfo> Merge(IEnumerable<NotificationInfo> existing)
        {
            var all = existing.Where(x => !Owns(x.Id)).ToList();
            lock (gate)
            {
                if (items.Count == 0) return all;
                all.AddRange(items);
            }
            return all.OrderByDescending(x => x.Time).ToList();
        }

        static bool RecentlyNotified(string key, int cooldownMs)
        {
            int now = Environment.TickCount;
            lock (gate)
            {
                int prev;
                if (lastToast.TryGetValue(key, out prev) && unchecked(now - prev) < 4000) return true;
                if (lastSent.TryGetValue(key, out prev) && unchecked(now - prev) < cooldownMs) return true;
                lastSent[key] = now;
                return false;
            }
        }

        static string ProcessExe(uint pid)
        {
            IntPtr h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(520);
                int n = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        static string FriendlyName(string exe, string procName)
        {
            string mapped;
            if (!string.IsNullOrEmpty(procName) && ChatNames.TryGetValue(procName, out mapped)) return mapped;
            if (!string.IsNullOrEmpty(exe))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                    if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
                }
                catch { }
            }
            return string.IsNullOrEmpty(procName) ? "App" : procName;
        }

        static bool IsShellClass(string cls)
        {
            return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd"
                || cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow";
        }

        static void HandleFlash(IntPtr hwnd)
        {
            try
            {
                if (!IsWindow(hwnd)) return;
                IntPtr fg = GetForegroundWindow();
                if (hwnd == fg || GetAncestor(fg, 3) == hwnd) return; // already in front: user sees it
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == self) return;

                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                if (IsShellClass(cls.ToString())) return;

                string exe = ProcessExe(pid);
                if (string.IsNullOrEmpty(exe)) return;
                string proc = Path.GetFileNameWithoutExtension(exe);
                string app = FriendlyName(exe, proc);
                if (RecentlyNotified(proc, 3500) || RecentlyNotified(app, 3500)) return;

                string winTitle = WinUtil.TitleOf(hwnd).Trim();
                string body;
                if (winTitle.Length > 0 && !string.Equals(winTitle, app, StringComparison.OrdinalIgnoreCase) && !string.Equals(winTitle, proc, StringComparison.OrdinalIgnoreCase))
                    body = winTitle;
                else
                    body = AppLanguage.Text("You have a new message");

                IntPtr targetWin = hwnd;
                int ex = GetWindowLong(hwnd, -20);
                Win32.RECT wr;
                bool smallOrTool = ((ex & 0x80) != 0 && (ex & 0x40000) == 0)
                    || (!IsIconic(hwnd) && GetWindowRect(hwnd, out wr) && ((wr.Right - wr.Left) <= 200 || (wr.Bottom - wr.Top) <= 150));
                if (smallOrTool) targetWin = FindMainWindow(pid, hwnd);

                Publish(app, exe, app, body, targetWin);
            }
            catch (Exception ex) { Program.Log("ShellNotices flash: " + ex.Message); }
        }

        // Detects standalone IM message-preview popups (e.g. Weixin/WeChat/QQ tray notification cards when the main
        // window is closed to tray and no taskbar flash or Windows toast is raised).
        static void OnShowEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return;
                if (GetAncestor(hwnd, 2) != hwnd) return;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == self) return;
                // Only inspect known IM processes to keep overhead near zero.
                string exe = ProcessExe(pid);
                if (string.IsNullOrEmpty(exe)) return;
                string proc = Path.GetFileNameWithoutExtension(exe);
                string app;
                if (!ChatNames.TryGetValue(proc, out app)) return;

                // Must be a small topmost/tool notification-style popup, not the main chat window or a tiny menu/tooltip.
                int ex = GetWindowLong(hwnd, -20);
                bool topmost = (ex & 0x8) != 0;
                if (!topmost) return;
                Win32.RECT r;
                if (!GetWindowRect(hwnd, out r)) return;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 160 || w > 560 || h < 48 || h > 320) return;

                // Ignore popups while the IM app itself is already the foreground app.
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    uint fgPid;
                    GetWindowThreadProcessId(fg, out fgPid);
                    if (fgPid == pid) return;
                }

                // Only treat popups near the bottom-right / notification corner of the screen as message alerts.
                Rectangle wa = Screen.FromHandle(hwnd).WorkingArea;
                if (r.Right < wa.Left + wa.Width / 2 || r.Bottom < wa.Top + wa.Height / 2) return;

                if (RecentlyNotified(proc, 4000) || RecentlyNotified(app, 4000)) return;

                string winTitle = WinUtil.TitleOf(hwnd).Trim();
                string body = winTitle.Length > 0 && !string.Equals(winTitle, app, StringComparison.OrdinalIgnoreCase)
                    ? winTitle
                    : AppLanguage.Text("You have a new message");

                IntPtr mainWin = FindMainWindow(pid, hwnd);
                // Never store the transient toast/preview popup handle: if main window is hidden in tray, leave IntPtr.Zero
                // so clicking the alert wakes the tray-resident main window instead of focusing a disappearing popup.
                Publish(app, exe, app, body, mainWin);
            }
            catch { }
        }

        static IntPtr FindMainWindow(uint pid, IntPtr exclude)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, p) =>
            {
                if (h == exclude) return true;
                uint wp;
                GetWindowThreadProcessId(h, out wp);
                if (wp != pid) return true;
                int ex = GetWindowLong(h, -20);
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;
                Win32.RECT r;
                if (IsWindowVisible(h) && GetWindowRect(h, out r) && (r.Right - r.Left) > 300 && (r.Bottom - r.Top) > 250)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static void Publish(string app, string exe, string title, string body, IntPtr hwnd)
        {
            long id;
            var info = new NotificationInfo
            {
                App = app,
                AppId = exe,
                Title = title,
                Body = body,
                Time = DateTime.Now,
                WindowHandle = hwnd
            };
            lock (gate)
            {
                id = --nextId;
                info.Id = id;
                items.Insert(0, info);
                while (items.Count > MaxItems) items.RemoveAt(items.Count - 1);
            }
            Feed.PushLocal(info);
        }
    }
}
