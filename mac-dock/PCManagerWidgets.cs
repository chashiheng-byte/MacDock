// PC Manager outside its window: the Island card and its sheet, and the desktop widget. Boost opens the app, which
// asks before deleting; "Free Up" only returns idle memory, so it runs at once.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace MacDock
{
    static class PcGlance
    {
        static int busy;
        static long freed = -1;
        static DateTime freedAt;

        public static string Status
        {
            get
            {
                if (busy == 1) return "Freeing memory…";
                return freed >= 0 && (DateTime.UtcNow - freedAt).TotalSeconds < 20 ? "Freed " + StorageInfo.Size(freed) : null;
            }
        }

        public static void FreeUp()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { freed = PcData.FreeMemory(); freedAt = DateTime.UtcNow; }
                catch (Exception ex) { Program.Log(ex); }
                finally { busy = 0; }
            });
        }

        public static void Read(out int load, out string memory, out double disk, out string storage)
        {
            long free, total;
            PcData.Memory(out load, out free, out total);
            memory = Status ?? AppLanguage.Format("{0} free of {1}", StorageInfo.Size(free), StorageInfo.Size(total));
            Volumes.Want();
            VolumeRow sys = Volumes.Rows.FirstOrDefault(v => v.System);
            disk = sys == null ? 0 : sys.Fraction;
            storage = sys == null ? AppLanguage.Text("Reading drives…") : AppLanguage.Format("{0} free on {1}", StorageInfo.Size(sys.Free), sys.Letter);
        }
    }

    sealed partial class IslandForm
    {
        void DrawPcCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            int load; string memory, storage; double disk;
            PcGlance.Read(out load, out memory, out disk, out storage);
            CardHeader(c, r, "drive", "PC Manager", SysBlue);
            float x = r.Left + 18, w = r.Width - 36;
            CardText(c, AppLanguage.Format("Memory {0}%", load), boldFont, Color.White, x, r.Top + 28 * s, w / 2, 18 * s);
            CardText(c, memory, nameFont, Secondary, x + w / 2, r.Top + 28 * s, w / 2, 18 * s, StringAlignment.Far);
            Bar(c, x, r.Top + 48 * s, w, 6 * s, load / 100.0, load > 85 ? SysOrange : SysBlue);
            CardText(c, AppLanguage.Format("Storage {0}%", (int)Math.Round(disk * 100)), boldFont, Color.White, x, r.Top + 60 * s, w / 2, 18 * s);
            CardText(c, storage, nameFont, Secondary, x + w / 2, r.Top + 60 * s, w / 2, 18 * s, StringAlignment.Far);
            Bar(c, x, r.Top + 80 * s, w, 6 * s, disk, disk > 0.9 ? SysOrange : SysTeal);
        }

        internal sealed class PcManagerView : SheetView
        {
            public override string Title { get { return "PC Manager"; } }
            public override string Symbol { get { return "drive"; } }
            public override Color Tint { get { return SysBlue; } }
            public override int RefreshMs { get { return 1000; } }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                float s = S.Ds, x = p.Left + 18, w = p.Width - 36, y = p.Top + 8 * s;
                int load; string memory, storage; double disk;
                PcGlance.Read(out load, out memory, out disk, out storage);
                foreach (var row in new[] { Tuple.Create(AppLanguage.Format("Memory {0}%", load), memory, load / 100f), Tuple.Create(AppLanguage.Format("Storage {0}%", (int)Math.Round(disk * 100)), storage, (float)disk) })
                {
                    S.Say(g, row.Item1, S.Row, S.White(a), new RectangleF(x, y, w, 20 * s), StringAlignment.Near);
                    S.Say(g, row.Item2, S.Caption, S.Gray(a), new RectangleF(x, y, w, 20 * s), StringAlignment.Far);
                    S.Slider(g, new RectangleF(x, y + 26 * s, w, 6 * s), row.Item3, SysBlue, a, null);
                    y += 52 * s;
                }
                float half = (w - 10) / 2;
                S.Button(g, new RectangleF(x, p.Bottom - 40 * s, half, 30 * s), "Free Up Memory", SysGreen, a, () => { PcGlance.FreeUp(); S.Invalidate(); });
                S.Button(g, new RectangleF(x + half + 10, p.Bottom - 40 * s, half, 30 * s), "Open PC Manager", SysBlue, a, () => S.CloseThen(PCManagerApp.OpenWindow));
            }
        }
    }

    static partial class DeskArt
    {
        internal static void PcTile(Graphics g, RectangleF r, int size, List<KeyValuePair<RectangleF, Action>> hits)
        {
            int load; string memory, storage; double disk;
            PcGlance.Read(out load, out memory, out disk, out storage);
            float w = r.Width - 32;
            T(g, "PC Manager", 13, true, Blue, 16, 12, w, 18);
            float y = 36, step = size == 0 ? 36 : 40;
            foreach (var row in new[] { Tuple.Create(AppLanguage.Format("Memory {0}%", load), memory, load / 100.0, load > 85), Tuple.Create(AppLanguage.Format("Storage {0}%", (int)Math.Round(disk * 100)), storage, disk, disk > 0.9) })
            {
                T(g, row.Item1, 12, true, Color.White, 16, y, w, 16);
                if (size != 0) T(g, row.Item2, 11, false, Color.FromArgb(160, 255, 255, 255), 16, y, w, 16, StringAlignment.Far);
                Fill(g, Color.FromArgb(45, 255, 255, 255), new RectangleF(16, y + 20, w, 6), 3);
                Fill(g, row.Item4 ? Orange : Blue, new RectangleF(16, y + 20, Math.Max(6, w * (float)Math.Min(1, row.Item3)), 6), 3);
                y += step;
            }
            if (size == 2)
                foreach (VolumeRow v in Volumes.Rows.Where(d => !d.System).Take(4))
                {
                    T(g, v.Title, 11, false, Color.White, 16, y + 4, w, 16);
                    T(g, AppLanguage.Format("{0} free", StorageInfo.Size(v.Free)), 11, false, Color.FromArgb(160, 255, 255, 255), 16, y + 4, w, 16, StringAlignment.Far);
                    Fill(g, Color.FromArgb(45, 255, 255, 255), new RectangleF(16, y + 22, w, 4), 2);
                    Fill(g, Blue, new RectangleF(16, y + 22, Math.Max(4, w * (float)v.Fraction), 4), 2);
                    y += 34;
                }
            float half = (w - 8) / 2, top = r.Height - 40;
            PcButton(g, new RectangleF(16, top, half, 26), size == 0 ? "Free" : "Free Up", Color.FromArgb(40, 255, 255, 255), PcGlance.FreeUp, hits);
            PcButton(g, new RectangleF(24 + half, top, half, 26), "Open", Blue, PCManagerApp.OpenWindow, hits);
        }

        static void PcButton(Graphics g, RectangleF b, string label, Color fill, Action run, List<KeyValuePair<RectangleF, Action>> hits)
        {
            Fill(g, fill, b, 13);
            T(g, label, 12, true, Color.White, b.X, b.Y + 4, b.Width, 18, StringAlignment.Center);
            hits.Add(new KeyValuePair<RectangleF, Action>(b, run));
        }
    }
}

namespace MacDock
{
    // The menu bar icon and its menu.
    sealed partial class TopBar
    {
        static void DrawPcGauge(Graphics g, float x, float y)
        {
            using (var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 1.6f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
            {
                g.DrawArc(pen, x - 7, y - 6.5f, 14, 14, 140, 260);
                g.DrawLine(pen, x, y + 0.5f, x + 3.2f, y - 2.7f);
            }
        }

        void OpenPcMenu(int x)
        {
            CloseMenu();
            ClosePanel();
            if (PopupOpening != null) PopupOpening();
            int load; string memory, storage; double disk;
            PcGlance.Read(out load, out memory, out disk, out storage);
            var m = new List<MenuEntry>
            {
                MenuEntry.Item(AppLanguage.Format("Memory {0}%  ·  {1}", load, memory), null, null),
                MenuEntry.Item(AppLanguage.Format("Storage: {0}", storage), null, null),
                MenuEntry.Sep(),
                MenuEntry.Item("Free Up Memory", null, PcGlance.FreeUp),
                MenuEntry.Item("Open PC Manager", null, PCManagerApp.OpenWindow),
                MenuEntry.Sep(),
                MenuEntry.Item("Remove from Menu Bar", null, BarLayout.Locked ? null : (Action)(() => { BarLayout.SetHidden("pcmanager", true); Redraw(); }))
            };
            popup = new MenuPopup(m, new Point(Left + Math.Max(0, Math.Min(x, Width - 260)), Top + BarHeight + 2), BarHeight, () => { popup = null; lastKey = null; });
            popup.Show();
        }
    }
}
