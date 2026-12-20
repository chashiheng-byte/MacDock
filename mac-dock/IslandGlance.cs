// Island panel inserts under the header: system glance (CPU, memory, network, Bluetooth batteries) and the
// "who is using it" rows (IslandPrivacy.cs). Sampled on a worker only while the panel is open.
// Setting (dock.txt): island-glance.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MacDock
{
    sealed class BtBattery
    {
        public string Name;
        public int Percent;
    }

    // Immutable snapshot handed from the worker to the UI thread.
    sealed class GlanceData
    {
        public int Cpu = -1, Ram = -1, Gpu = -1;
        public long Down = -1, Up = -1;
        public List<BtBattery> Bt = new List<BtBattery>();
        public List<CapUse> Uses = new List<CapUse>();
    }

    static class GlanceSampler
    {
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong a, b, c, d, e, f, g;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        public static volatile GlanceData Data = new GlanceData();
        static readonly System.Diagnostics.Stopwatch mono = System.Diagnostics.Stopwatch.StartNew();
        static long wantedMs = -10000;
        static int started;
        static int sleeping;
        static readonly System.Threading.AutoResetEvent kick = new System.Threading.AutoResetEvent(false);

        // Called on every layout pass while the panel is open; sampling stops 2 s after the last call.
        public static void Want()
        {
            long now = mono.ElapsedMilliseconds;
            System.Threading.Interlocked.Exchange(ref wantedMs, now);
            if (System.Threading.Interlocked.CompareExchange(ref started, 1, 0) == 0)
            {
                var t = new System.Threading.Thread(Run) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal };
                t.Start();
            }
            else if (System.Threading.Interlocked.CompareExchange(ref sleeping, 0, 0) != 0)
            {
                kick.Set();
            }
        }

        static void Run()
        {
            long lastIdle = 0, lastTotal = 0, rx0 = 0, tx0 = 0;
            long lastAt = -100000, btAt = -100000;
            var bt = new List<BtBattery>();
            while (true)
            {
                if (mono.ElapsedMilliseconds - System.Threading.Interlocked.Read(ref wantedMs) > 2000)
                {
                    System.Threading.Interlocked.Exchange(ref sleeping, 1);
                    if (mono.ElapsedMilliseconds - System.Threading.Interlocked.Read(ref wantedMs) > 2000)
                    {
                        kick.WaitOne();
                        System.Threading.Interlocked.Exchange(ref sleeping, 0);
                        continue;
                    }
                    System.Threading.Interlocked.Exchange(ref sleeping, 0);
                }
                try
                {
                    var d = new GlanceData();
                    long now = mono.ElapsedMilliseconds;
                    bool fresh = now - lastAt > 3000; // after a pause the old counters would give an average, not "now"
                    long idle, kernel, user, rx = 0, tx = 0;
                    if (GetSystemTimes(out idle, out kernel, out user))
                    {
                        long total = kernel + user;
                        if (!fresh && total > lastTotal) d.Cpu = (int)Math.Max(0, Math.Min(100, 100 - (idle - lastIdle) * 100 / (total - lastTotal)));
                        lastIdle = idle; lastTotal = total;
                    }
                    var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                    if (GlobalMemoryStatusEx(ref mem)) d.Ram = (int)mem.dwMemoryLoad;
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        // Only interfaces with a gateway: virtual adapters would count the same traffic twice.
                        if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback
                            || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel || ni.GetIPProperties().GatewayAddresses.Count == 0) continue;
                        var st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent;
                    }
                    if (!fresh && now > lastAt && rx >= rx0 && tx >= tx0) { d.Down = (rx - rx0) * 1000 / (now - lastAt); d.Up = (tx - tx0) * 1000 / (now - lastAt); }
                    rx0 = rx; tx0 = tx; lastAt = now;

                    if (PlusCfg.On("gpu") && IslandCfg.GlanceOn) d.Gpu = GpuLoad.Read();
                    d.Bt = bt;
                    d.Uses = Data.Uses;
                    if (IslandCfg.PrivacyAppsOn) d.Uses = PrivacyScan.Run(); else d.Uses = new List<CapUse>();
                    Data = d;
                    if (IslandCfg.GlanceOn && now - btAt > 20000)
                    {
                        btAt = now;
                        bt = BtBatteries.Read();
                        Data = new GlanceData { Cpu = d.Cpu, Ram = d.Ram, Gpu = d.Gpu, Down = d.Down, Up = d.Up, Bt = bt, Uses = d.Uses };
                    }
                    System.Threading.Thread.Sleep(fresh ? 400 : 1000);
                }
                catch (Exception ex) { Program.Log("island glance: " + ex.Message); System.Threading.Thread.Sleep(5000); }
            }
        }
    }

    // Battery level Windows keeps on Bluetooth device nodes (the value Settings shows), for connected devices only.
    static class BtBatteries
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DEVINFO { public uint cbSize; public Guid Class; public uint DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        struct KEY { public Guid fmtid; public uint pid; }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(IntPtr cls, string enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DEVINFO info);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DEVINFO info, StringBuilder id, int size, out int need);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDevicePropertyW")]
        static extern bool SetupDiGetDeviceProperty(IntPtr set, ref DEVINFO info, ref KEY key, out uint type, byte[] buf, int size, out int need, uint flags);

        static byte[] Prop(IntPtr set, ref DEVINFO info, string fmtid, uint pid)
        {
            var key = new KEY { fmtid = new Guid(fmtid), pid = pid };
            var buf = new byte[512];
            uint type; int need;
            if (!SetupDiGetDeviceProperty(set, ref info, ref key, out type, buf, buf.Length, out need, 0)) return null;
            Array.Resize(ref buf, need);
            return buf;
        }

        public static List<BtBattery> Read()
        {
            var found = new List<BtBattery>();
            var classic = new Dictionary<ulong, string>();
            foreach (BtDevice d in BtClassic.Paired()) if (d.Connected) classic[d.Address] = d.Name;
            foreach (string enumerator in new[] { "BTHENUM", "BTHLE" })
            {
                IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, 0x2 | 0x4); // present, all classes
                if (set == new IntPtr(-1)) continue;
                try
                {
                    var info = new DEVINFO { cbSize = (uint)Marshal.SizeOf(typeof(DEVINFO)) };
                    for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
                    {
                        byte[] level = Prop(set, ref info, "104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
                        if (level == null || level.Length < 1 || level[0] > 100) continue;
                        var sb = new StringBuilder(512); int need;
                        if (!SetupDiGetDeviceInstanceId(set, ref info, sb, sb.Capacity, out need)) continue;
                        string name = null;
                        if (enumerator == "BTHLE")
                        {
                            byte[] on = Prop(set, ref info, "83DA6326-97A6-4088-9453-A1923F573B29", 15);
                            if (on == null || on.Length < 1 || on[0] == 0) continue;
                            byte[] n = Prop(set, ref info, "a45c254e-df1c-4efd-8020-67d146a850e0", 14);
                            if (n == null) n = Prop(set, ref info, "a45c254e-df1c-4efd-8020-67d146a850e0", 2);
                            if (n != null) name = Encoding.Unicode.GetString(n).TrimEnd('\0');
                        }
                        else
                        {
                            // The classic node's id carries the device address: ...&0&2CBEEEA2403F_C00000000
                            Match m = Regex.Match(sb.ToString(), @"&([0-9A-Fa-f]{12})_");
                            ulong addr;
                            if (!m.Success || !ulong.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out addr) || !classic.TryGetValue(addr, out name)) continue;
                        }
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        name = Typography.Safe(name.Trim());
                        if (!found.Exists(f => f.Name == name)) found.Add(new BtBattery { Name = name, Percent = level[0] });
                    }
                }
                finally { SetupDiDestroyDeviceInfoList(set); }
            }
            return found;
        }
    }

    sealed partial class IslandForm
    {
        static int GlanceRowH { get { return (int)(38 * Ds); } }
        static int BtRowH { get { return (int)(22 * Ds); } }

        // Extra panel height under the header.
        int InsertHeight()
        {
            if (mode != Mode.Panel || dropOver) return 0;
            bool glance = IslandCfg.GlanceOn, apps = IslandCfg.PrivacyAppsOn;
            if (!glance && !apps) return 0;
            GlanceSampler.Want();
            GlanceData d = GlanceSampler.Data;
            int h = apps ? PrivacyRowsHeight(d) : 0;
            if (glance) h += GlanceRowH + (d.Bt.Count > 0 ? BtRowH : 0) + IslandTheme.CardInset;
            return h;
        }

        float DrawInserts(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            int total = InsertHeight();
            if (total == 0) return 0;
            GlanceData d = GlanceSampler.Data;
            float top = pill.Top + y;
            if (IslandCfg.PrivacyAppsOn) top += DrawPrivacyRows(g, pill, top, d, white, gray, alpha);
            if (!IslandCfg.GlanceOn) return total;

            var card = new RectangleF(pill.Left + IslandTheme.CardInset, top, pill.Width - 2 * IslandTheme.CardInset, GlanceRowH + (d.Bt.Count > 0 ? BtRowH : 0));
            using (var path = Continuous(card, 14f))
            using (var fb = new System.Drawing.Drawing2D.LinearGradientBrush(RectangleF.Inflate(card, 0, 1), A(Color.FromArgb(30, 255, 255, 255), alpha), A(Color.FromArgb(18, 255, 255, 255), alpha), 90f))
            using (var rim = new Pen(A(Color.FromArgb(28, 255, 255, 255), alpha), 1f))
            {
                g.FillPath(fb, path);
                if (!GlassRim.Around(g, card, 14f, alpha / 255f * GlassRim.Soft * 0.85f)) g.DrawPath(rim, path);
            }

            bool gpu = PlusCfg.On("gpu") && d.Gpu >= 0;
            // Weight columns by content width so network speeds ("0KB/s", "12.5MB/s") never truncate.
            float[] weights = gpu ? new[] { 0.165f, 0.175f, 0.245f, 0.245f, 0.170f } : new[] { 0.21f, 0.21f, 0.29f, 0.29f };
            float cx = card.Left + 4 * Ds, innerW = card.Width - 8 * Ds;
            float[] colX = new float[weights.Length], colW = new float[weights.Length];
            for (int i = 0; i < weights.Length; i++) { colX[i] = cx; colW[i] = innerW * weights[i]; cx += colW[i]; }

            using (var div = new Pen(A(Color.FromArgb(18, 255, 255, 255), alpha), 1f))
                for (int i = 1; i < weights.Length; i++)
                    g.DrawLine(div, colX[i], top + 11 * Ds, colX[i], top + GlanceRowH - 11 * Ds);

            DrawStat(g, colX[0], top, colW[0], "cpu", Color.FromArgb(10, 132, 255), d.Cpu < 0 ? "–" : d.Cpu + "%", white, alpha);
            DrawStat(g, colX[1], top, colW[1], "memorychip", Color.FromArgb(191, 90, 242), d.Ram < 0 ? "–" : d.Ram + "%", white, alpha);
            DrawStat(g, colX[2], top, colW[2], "arrow.down", Color.FromArgb(48, 209, 88), d.Down < 0 ? "–" : SystemInfo.Speed(d.Down), white, alpha);
            DrawStat(g, colX[3], top, colW[3], "arrow.up", Color.FromArgb(255, 159, 10), d.Up < 0 ? "–" : SystemInfo.Speed(d.Up), white, alpha);
            if (gpu) DrawStat(g, colX[4], top, colW[4], "gpu", Color.FromArgb(255, 55, 95), d.Gpu + "%", white, alpha);

            if (d.Bt.Count > 0)
            {
                using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                using (var fmtFar = new StringFormat(fmt) { Alignment = StringAlignment.Far })
                {
                    int n = Math.Min(3, d.Bt.Count);
                    float bw = card.Width / n, cy = top + GlanceRowH + BtRowH / 2f - 2;
                    for (int i = 0; i < n; i++)
                    {
                        float x = card.Left + i * bw;
                        int pct = d.Bt[i].Percent;
                        Color c = pct <= 20 ? Color.FromArgb(255, 69, 58) : Color.FromArgb(48, 209, 88);
                        IslandSharp.Cc(g, "bluetooth", x + 16 * Ds, cy, 0.55f * Ds, A(Color.FromArgb(150, 255, 255, 255), alpha));
                        string pc = pct + "%";
                        g.DrawStringAA(d.Bt[i].Name, Typography.FontFor(nameFont, d.Bt[i].Name), gray, new RectangleF(x + 25 * Ds, cy - BtRowH / 2f, bw - 70 * Ds, BtRowH), fmt);
                        using (var cb = new SolidBrush(A(c, alpha)))
                            g.DrawStringAA(pc, nameFont, cb, new RectangleF(x + bw - 44 * Ds, cy - BtRowH / 2f, 42 * Ds, BtRowH), fmtFar);
                    }
                }
            }
            return total;
        }

        void DrawStat(Graphics g, float x, float top, float w, string glyph, Color tint, string value, Brush white, int alpha)
        {
            float cy = top + GlanceRowH / 2f;
            float iconScale = 0.66f * Ds;
            float iconBox = 15f * Ds, gap = 4.5f * Ds;
            float availText = Math.Max(14f, w - iconBox - gap - 6f * Ds);
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
            {
                Font f = nameFont;
                Font temp = null;
                try
                {
                    float tw = g.MeasureStringAA(value, f, PointF.Empty, fmt).Width;
                    if (tw > availText && tw > 1f)
                    {
                        float sz = Math.Max(f.Size * 0.72f, f.Size * availText / tw * 0.96f);
                        temp = new Font(f.FontFamily, sz, f.Style, f.Unit);
                        f = temp;
                        tw = g.MeasureStringAA(value, f, PointF.Empty, fmt).Width;
                    }
                    float groupW = iconBox + gap + tw;
                    float sx = x + Math.Max(3f * Ds, (w - groupW) / 2f);
                    IslandSharp.Cc(g, glyph, sx + iconBox / 2f, cy, iconScale, A(tint, alpha));
                    g.DrawStringAA(value, f, white, new RectangleF(sx + iconBox + gap, top, Math.Max(tw + 4f, availText), GlanceRowH), fmt);
                }
                finally { if (temp != null) temp.Dispose(); }
            }
        }
    }
}
