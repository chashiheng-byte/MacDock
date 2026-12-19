// Cheap system readings for the top bar and island, plus the background feed for notifications and media.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacDock
{
    enum NetKind { None, Wifi, Ethernet }

    static class SystemInfo
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        public static bool HasBattery;
        public static int BatteryPercent;
        public static bool OnAc;
        public static bool Charging;
        public static bool Saver;               // Windows battery saver is on
        public static int BatterySecondsLeft = -1; // -1 when Windows can't estimate it
        public static int Cpu;
        public static int Ram;
        public static NetKind Net;
        public static int DiskPct;              // system drive used %
        public static long NetDownBps, NetUpBps; // bytes/s over all up interfaces
        public static int TempC = -1;            // -1 = not exposed by this PC
        static NetworkInterface[] nics = new NetworkInterface[0];
        static long lastRx, lastTx, lastNetTick;
        static int tempTick;
        public static string Weather = "";       // e.g. "24°C Delhi"; empty until fetched

        static long lastIdle, lastKernel, lastUser;

        // Battery, CPU and memory: a few cheap kernel calls.
        public static void UpdateFast()
        {
            SYSTEM_POWER_STATUS p;
            if (GetSystemPowerStatus(out p))
            {
                HasBattery = (p.BatteryFlag & 128) == 0 && p.BatteryLifePercent <= 100;
                BatteryPercent = p.BatteryLifePercent <= 100 ? p.BatteryLifePercent : 0;
                OnAc = p.ACLineStatus == 1;
                Charging = (p.BatteryFlag & 8) != 0;
                Saver = p.SystemStatusFlag == 1;
                BatterySecondsLeft = p.BatteryLifeTime;
            }

            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long dIdle = idle - lastIdle, dKernel = kernel - lastKernel, dUser = user - lastUser;
                long total = dKernel + dUser; // kernel time already includes idle time
                if (lastKernel != 0 && total > 0) Cpu = (int)Math.Max(0, Math.Min(100, 100 - dIdle * 100 / total));
                lastIdle = idle; lastKernel = kernel; lastUser = user;
            }

            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            if (GlobalMemoryStatusEx(ref mem)) Ram = (int)mem.dwMemoryLoad;
        }

        // Disk usage, network speed and (when ACPI exposes it) temperature. Cheap except the temp query, which runs on a worker.
        public static void UpdateExtra(bool disk, bool net, bool temp)
        {
            try
            {
                if (disk)
                {
                    var d = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory));
                    DiskPct = (int)Math.Round(100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize);
                }
                if (net)
                {
                    if (nics.Length == 0) nics = NetworkInterface.GetAllNetworkInterfaces();
                    long rx = 0, tx = 0;
                    foreach (var ni in nics)
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        var st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent;
                    }
                    long now = Environment.TickCount;
                    if (lastNetTick != 0 && now > lastNetTick && rx >= lastRx)
                    {
                        long ms = now - lastNetTick;
                        NetDownBps = (rx - lastRx) * 1000 / ms; NetUpBps = Math.Max(0, (tx - lastTx) * 1000 / ms);
                    }
                    lastRx = rx; lastTx = tx; lastNetTick = now;
                }
                if (temp && ++tempTick % 10 == 1)
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            using (var q = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                                foreach (System.Management.ManagementObject o in q.Get())
                                { TempC = (int)Math.Round(Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15); break; }
                        }
                        catch { TempC = -1; }
                    });
            }
            catch { }
        }

        public static string Speed(long bps)
        {
            if (bps >= 1048576) return (bps / 1048576.0).ToString("0.0") + "MB/s";
            return (bps / 1024) + "KB/s";
        }

        // The menu bar readout: same city, unit and cache as the other weather views.
        public static void UpdateWeather()
        {
            if (!NetCfg.Weather) { Weather = NetCfg.Allowed ? "Weather off" : "Internet off"; return; }
            WeatherFeed.Ensure();
            var w = WeatherFeed.Current;
            Weather = w == null ? "" : w.Temp + (WeatherFeed.Fahrenheit ? "°F " : "°C ") + Typography.Safe(w.City);
        }

        // Which kind of connection is up. Slower, so called every few seconds.
        public static void UpdateNet()
        {
            NetKind kind = NetKind.None;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) { kind = NetKind.Wifi; break; }
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet && ni.GetIPProperties().GatewayAddresses.Count > 0)
                        kind = NetKind.Ethernet;
                }
            }
            catch { }
            Net = kind;
            nics = new NetworkInterface[0]; // re-read the adapter list next sample
        }
    }

    // Polls notifications and media on a worker thread and raises events on the UI thread.
    static class Feed
    {
        public static List<NotificationInfo> History = new List<NotificationInfo>();
        public static MediaInfo Media;
        public static int Unread;
        public static event Action<NotificationInfo> Arrived;
        public static event Action Changed;

        static SynchronizationContext ui;

        public static void Start()
        {
            ui = SynchronizationContext.Current;
            ThreadPool.QueueUserWorkItem(_ => { AppDirectory.Build(); MissionControl.Preload();
                DockForm d = DockForm.Instance; // icons built before the app list existed (Store apps) are rebuilt now
                try { if (d != null && d.IsHandleCreated) d.BeginInvoke((Action)d.RefreshIcons); } catch { } }); // friendly app names for notifications and search
            var thread = new Thread(Loop) { IsBackground = true, Name = "MacDock feed" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            PhoneLink.Apply(); // does nothing unless phone notifications are switched on
        }

        // Phone notifications (PhoneLink.cs) share this list; popup is the one that just arrived, if it should show.
        public static void PhoneChanged(NotificationInfo popup)
        {
            if (ui == null) return;
            ui.Post(_ =>
            {
                History = ShellNotices.Merge(PhoneLink.Merge(History));
                if (popup != null) { Unread++; if (Arrived != null) Arrived(popup); }
                if (Changed != null) Changed();
            }, null);
        }

        // Local desktop notifications (e.g. Weixin/WeChat/QQ taskbar flash or IM popup) delivered on the UI thread.
        public static void PushLocal(NotificationInfo popup)
        {
            if (popup == null) return;
            Action deliver = () =>
            {
                History = ShellNotices.Merge(History);
                Unread++;
                if (Arrived != null) Arrived(popup);
                if (Changed != null) Changed();
            };
            if (ui != null) ui.Post(_ => deliver(), null);
            else
            {
                DockForm d = DockForm.Instance;
                if (d != null && d.IsHandleCreated) d.BeginInvoke(deliver);
            }
        }

        public static void PhoneClear() { PhoneLink.ForgetAll(); PhoneChanged(null); }

        public static void ClearAll()
        {
            PhoneLink.ForgetAll();
            ShellNotices.ForgetAll();
            NotificationFeed.DismissAll(); // before the poll can re-read Windows' database and bring them back
            History = new List<NotificationInfo>();
            Unread = 0;
            ThreadPool.QueueUserWorkItem(_ => NotificationFeed.ClearAll());
            if (Changed != null) Changed();
        }

        // Dismisses one notification (swipe or click). Windows' own copy is left alone: its ids differ from the listener's.
        public static void Remove(NotificationInfo n)
        {
            if (n == null) return;
            if (ShellNotices.Owns(n.Id)) ShellNotices.Forget(n.Id);
            else if (n.Id < 0) PhoneLink.Forget(n.Id); // phone entries live in memory only
            else NotificationFeed.Dismiss(n.Id);
            var next = new List<NotificationInfo>(History);
            int removed = next.RemoveAll(x => x.Id == n.Id);
            History = next;
            if (removed > 0 && Unread > 0) Unread = Math.Max(0, Unread - removed);
            if (History.Count == 0) Unread = 0;
            if (Changed != null) Changed();
        }

        // Clears unread count and matching entries for an app when the user clicks its notification banner or opens it.
        public static void MarkAppRead(string app, string appId)
        {
            var next = new List<NotificationInfo>(History);
            int removed = 0;
            for (int i = next.Count - 1; i >= 0; i--)
            {
                NotificationInfo x = next[i];
                bool match = (!string.IsNullOrEmpty(appId) && string.Equals(x.AppId, appId, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(app) && string.Equals(x.App, app, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
                if (ShellNotices.Owns(x.Id)) ShellNotices.Forget(x.Id);
                else if (x.Id < 0) PhoneLink.Forget(x.Id);
                else NotificationFeed.Dismiss(x.Id);
                next.RemoveAt(i);
                removed++;
            }
            History = next;
            if (next.Count == 0) Unread = 0;
            else if (removed > 0) Unread = Math.Max(0, Math.Min(next.Count, Unread - removed));
            else if (Unread > 0) Unread = Math.Max(0, Unread - 1);
            if (Changed != null) Changed();
        }

        static void Loop()
        {
            int failures = 0;
            try
            {
                while (true)
                {
                    try
                    {
                        List<NotificationInfo> added;
                        List<NotificationInfo> all = NotificationFeed.Poll(out added);
                        MediaInfo media = MediaFeed.Poll();
                        foreach (NotificationInfo n in added) ShellNotices.NoteToast(n.App, n.AppId);

                        // Only wake the UI thread when something actually changed.
                        List<NotificationInfo> currentHistory = History;
                        List<NotificationInfo> shown = currentHistory == null ? new List<NotificationInfo>() : currentHistory.Where(x => x.Id >= 0).ToList();
                        MediaInfo currentMedia = Media;
                        bool changed = added.Count > 0
                            || all.Count != shown.Count
                            || (all.Count > 0 && shown.Count > 0 && all[0].Id != shown[0].Id)
                            || (media == null) != (currentMedia == null)
                            || (media != null && currentMedia != null && (media.Title != currentMedia.Title || media.Playing != currentMedia.Playing || media.Art != currentMedia.Art));

                        if (ui != null && changed)
                        {
                            ui.Post(_ =>
                            {
                                History = ShellNotices.Merge(PhoneLink.Merge(all.Where(x => !NotificationFeed.IsDismissed(x)))); // a poll in flight may predate a dismissal
                                Media = media;
                                foreach (NotificationInfo n in added)
                                {
                                    Unread++;
                                    if (Arrived != null) Arrived(n);
                                }
                                if (Changed != null) Changed();
                            }, null);
                        }
                        failures = 0;
                    }
                    catch (ThreadAbortException) { return; }
                    catch (Exception ex)
                    {
                        failures++;
                        try { Program.Log("Feed.Loop: " + ex); } catch { }
                    }
                    int delay = failures == 0 ? 700 : Math.Min(30000, 700 * (1 << Math.Min(failures, 5)));
                    Thread.Sleep(delay); // each poll only compares file timestamps unless something changed
                }
            }
            catch (ThreadAbortException) { }
            catch (Exception ex)
            {
                try { Program.Log("Feed.Loop fatal: " + ex); } catch { }
            }
        }
    }
}
