// Keeps app windows above the dock's reserved strip. The appbar reservation already moves the work area, but some
// apps ignore it (custom frames, restored-to-full-screen sizes, windows opened before the reservation). Every ~350 ms
// a maximized (or monitor-sized, framed) window on the dock's display that reaches below the strip is shortened to end at it.
// Elevated windows can't be resized from here (UIPI); Windows already honours the work area for those.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    static class DockClamp
    {
        struct ClampState
        {
            public bool DockActive;
            public int DockTop;
            public Rectangle DockMonitor;
            public bool BarActive;
            public int BarBottom;
            public Rectangle BarMonitor;
        }

        const int MinClampedHeight = 120;
        static readonly object stateLock = new object();
        static ClampState state;

        // Screen y of the top of the reserved strip; 0 = nothing reserved (kept for compatibility).
        internal static int Top
        {
            get { lock (stateLock) { return state.DockActive ? state.DockTop : 0; } }
            set { lock (stateLock) { state.DockTop = value; state.DockActive = value != 0; } }
        }
        internal static Rectangle Monitor
        {
            get { lock (stateLock) { return !state.DockMonitor.IsEmpty ? state.DockMonitor : state.BarMonitor; } }
            set { lock (stateLock) { state.DockMonitor = value; state.BarMonitor = value; } }
        }
        // Screen y of the bottom of the top status bar; windows whose title bar sits above it are slid down (0 = off).
        internal static int BarBottom
        {
            get { lock (stateLock) { return state.BarActive ? state.BarBottom : 0; } }
            set { lock (stateLock) { state.BarBottom = value; state.BarActive = value != 0; } }
        }

        internal static void SetDock(int top, Rectangle monitor)
        {
            lock (stateLock)
            {
                state.DockTop = top;
                state.DockMonitor = monitor;
                state.DockActive = !monitor.IsEmpty;
            }
        }

        internal static void ClearDock()
        {
            lock (stateLock)
            {
                state.DockActive = false;
                state.DockTop = 0;
                state.DockMonitor = Rectangle.Empty;
            }
        }

        internal static void SetBar(int bottom, Rectangle monitor)
        {
            lock (stateLock)
            {
                state.BarBottom = bottom;
                state.BarMonitor = monitor;
                state.BarActive = !monitor.IsEmpty;
            }
        }

        internal static void ClearBar()
        {
            lock (stateLock)
            {
                state.BarActive = false;
                state.BarBottom = 0;
                state.BarMonitor = Rectangle.Empty;
            }
        }

        static readonly List<IntPtr> lower = new List<IntPtr>();

        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Win32.RECT r);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Win32.RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

        static readonly uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        static readonly Dictionary<IntPtr, int> tries = new Dictionary<IntPtr, int>();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
        static Timer timer;

        // Runs on its own thread with its own message loop: the window scan and the all-process location hook make cross-process
        // calls (DWM, other apps' windows) that block while those processes are busy. On the UI thread that froze hover and clicks.
        static System.Threading.Thread worker;
        internal static void Start()
        {
            lock (stateLock)
            {
                if (worker != null) return;
                worker = new System.Threading.Thread(() =>
                {
                    try
                    {
                        timer = new Timer { Interval = 350 };
                        timer.Tick += delegate { try { Tick(); } catch { } };
                        timer.Start();
                        Application.Run();
                    }
                    catch { }
                });
                worker.IsBackground = true; worker.Name = "DockClamp"; worker.Start();
            }
        }

        // No mid-drag clamp: moving a window while Windows is dragging it makes it jump between the two positions on every
        // mouse step (flashing during drag-to-top snap). Tick slides it below the bar once the button is up.

        static void Tick()
        {
            ClampState snap;
            lock (stateLock) { snap = state; }
            bool hasDock = snap.DockActive && !snap.DockMonitor.IsEmpty;
            bool hasBar = snap.BarActive && !snap.BarMonitor.IsEmpty;
            if (!hasDock && !hasBar) return;
            if (Fullscreen.Exclusive()) return; // never move or resize windows while a D3D exclusive-fullscreen game owns the display
            IntPtr fg = Fullscreen.Active ? Win32.GetForegroundWindow() : IntPtr.Zero;
            var fix = new List<IntPtr>();
            lower.Clear();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                if (fg != IntPtr.Zero && h == fg) return true; // active fullscreen game / video / F11 window: never clamp it
                int ex = GetWindowLong(h, -20), st = GetWindowLong(h, -16);
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;       // tool window (not app window)
                bool hasCaption = (st & 0x00C00000) == 0x00C00000;
                if (!hasCaption && (st & 0x00040000) == 0) return true; // no full caption and no sizing frame: fullscreen/borderless, leave it
                int cloaked; DwmGetWindowAttribute(h, 14, out cloaked, 4);
                if (cloaked != 0) return true;
                bool zoomed = IsZoomed(h);
                if ((ex & 0x8) != 0 && !zoomed) return true; // topmost popups/toasts (Drive notifications etc.): never move or resize
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == self) return true;
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return true;
                Win32.RECT r;
                if (DwmGetWindowAttribute(h, 9, out r, 16) != 0 && !GetWindowRect(h, out r)) return true; // visible frame
                int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
                bool onDockMon = hasDock && snap.DockMonitor.Contains(cx, cy);
                bool onBarMon = hasBar && snap.BarMonitor.Contains(cx, cy);
                if (!onDockMon && !onBarMon) return true;
                Win32.RECT wr;
                if (!GetWindowRect(h, out wr)) return true; // outer rect includes the invisible resize border
                if (onBarMon)
                {
                    bool coversBarMon = wr.Left <= snap.BarMonitor.Left && wr.Top <= snap.BarMonitor.Top && wr.Right >= snap.BarMonitor.Right && wr.Bottom >= snap.BarMonitor.Bottom;
                    if (!zoomed && !coversBarMon && r.Top < snap.BarBottom && r.Bottom > snap.BarBottom + 40) lower.Add(h);
                }
                if (onDockMon)
                {
                    // A non-zoomed window covering the whole monitor (borderless game, video fullscreen, browser F11) must never be moved or resized.
                    bool coversDockMon = wr.Left <= snap.DockMonitor.Left && wr.Top <= snap.DockMonitor.Top && wr.Right >= snap.DockMonitor.Right && wr.Bottom >= snap.DockMonitor.Bottom;
                    if (!zoomed && coversDockMon) return true;
                    bool tall = zoomed || (wr.Top <= snap.DockMonitor.Top + 2 && wr.Bottom >= snap.DockMonitor.Bottom - 2);
                    if (r.Bottom > snap.DockTop + 1 && (tall || r.Top < snap.DockTop - 60)) fix.Add(h); // any normal window reaching into the strip (not only maximized ones)
                    else tries.Remove(h);
                }
                return true;
            }, IntPtr.Zero);

            if (tries.Count > 32)
            {
                var dead = new List<IntPtr>();
                foreach (IntPtr k in tries.Keys) if (!IsWindow(k)) dead.Add(k);
                foreach (IntPtr k in dead) tries.Remove(k);
            }

            if (lower.Count > 0 && (GetAsyncKeyState(0x01) & 0x8000) == 0) // not mid-drag
                foreach (IntPtr h in lower)
                {
                    bool stillSameBar;
                    lock (stateLock) { stillSameBar = state.BarActive && state.BarBottom == snap.BarBottom && state.BarMonitor == snap.BarMonitor; }
                    if (!stillSameBar) break;
                    Win32.RECT w, vis;
                    if (!GetWindowRect(h, out w)) continue;
                    if (DwmGetWindowAttribute(h, 9, out vis, 16) != 0) vis = w;
                    int down = snap.BarBottom - vis.Top;
                    if (down > 0) SetWindowPos(h, IntPtr.Zero, w.Left, w.Top + down, 0, 0, 0x0001 | 0x0004 | 0x0010 | 0x4000); // NOSIZE | NOZORDER | NOACTIVATE
                }

            foreach (IntPtr h in fix)
            {
                bool stillSameDock;
                lock (stateLock) { stillSameDock = state.DockActive && state.DockTop == snap.DockTop && state.DockMonitor == snap.DockMonitor; }
                if (!stillSameDock) break;
                int n; tries.TryGetValue(h, out n);
                if (n >= 4) continue; // the app keeps resizing itself back (or it is elevated): stop fighting
                tries[h] = n + 1;
                Win32.RECT w, vis;
                if (!GetWindowRect(h, out w)) continue;
                if (DwmGetWindowAttribute(h, 9, out vis, 16) != 0) vis = w;
                int curW = w.Right - w.Left;
                int curH = w.Bottom - w.Top;
                if (curW <= 0 || curH <= 0) continue;
                int over = vis.Bottom - snap.DockTop;
                if (over <= 0) continue;
                int minH = Math.Min(curH, MinClampedHeight);
                if (!IsZoomed(h) && !(w.Top <= snap.DockMonitor.Top + 2 && w.Bottom >= snap.DockMonitor.Bottom - 2))
                {
                    // ordinary resized/moved window: don't fight a drag; first slide it up, shrink only if it still doesn't fit
                    if ((GetAsyncKeyState(0x01) & 0x8000) != 0) { tries[h] = n; continue; }
                    int workTop = Screen.FromRectangle(snap.DockMonitor).WorkingArea.Top;
                    if (hasBar && snap.BarMonitor == snap.DockMonitor && snap.BarBottom > workTop) workTop = snap.BarBottom;
                    int up = Math.Min(over, Math.Max(0, vis.Top - workTop));
                    int rest = over - up;
                    if (rest > 0 && curH < snap.DockMonitor.Height * 2 / 3) rest = 0; // small windows/popups: slide only, never shrink (clipped bottom)
                    int newH = curH - rest;
                    if (newH < minH) newH = minH;
                    if (newH <= 0) continue;
                    if (up == 0 && newH == curH) { tries.Remove(h); continue; }
                    SetWindowPos(h, IntPtr.Zero, w.Left, w.Top - up, curW, newH, 0x0004 | 0x0010 | 0x4000);
                    tries.Remove(h);
                    continue;
                }
                int zoomedH = curH - over;
                if (zoomedH < minH || zoomedH <= 0) continue;
                // NOMOVE | NOZORDER | NOACTIVATE
                SetWindowPos(h, IntPtr.Zero, 0, 0, curW, zoomedH, 0x0002 | 0x0004 | 0x0010 | 0x4000); // 0x4000 ASYNCWINDOWPOS: a busy app can't stall the dock
            }
        }
    }
}
