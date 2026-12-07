// File Share inside Control Center: the tile grows into the QR code, progress and buttons (see CcSheet.cs for the sheet).
// The web page runs only while that card is open; a running transfer or the file picker keeps it a little longer.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class ShareCard
    {
        static PhoneShareServer server;
        static bool[,] code;
        static string problem = "";
        static string[] waiting = new string[0]; // files chosen while the feature is still off
        static bool shown, picking, stopping;
        static DateTime keepUntil;
        static System.Windows.Forms.Timer tick, opener;

        public static PhoneShareServer Server { get { return server; } }
        public static bool[,] Code { get { return code; } }
        public static string Problem { get { return problem; } }
        // What the card shows: it is redrawn when this changes.
        public static string State { get { return server == null ? "off|" + PhoneShareServer.Enabled + problem : server.Headline + "|" + server.Note + "|" + server.Progress; } }

        // Opens Control Center on the File Share card, adding any files (from the island, LocalSend or Settings).
        public static void Open(string[] paths)
        {
            TopBar bar = Application.OpenForms.OfType<TopBar>().FirstOrDefault();
            if (bar == null) { Program.Log("File Share: no menu bar"); return; }
            if (bar.InvokeRequired) { bar.BeginInvoke(new Action(() => Open(paths))); return; }
            Add((paths ?? new string[0]).Where(x => File.Exists(x) || Directory.Exists(x)).ToArray());
            keepUntil = DateTime.UtcNow.AddSeconds(4);
            if (!GlassPanel.HasControlPanel) bar.OpenPanel("control");
            if (opener != null) opener.Dispose();
            int tries = 0;
            var t = opener = new System.Windows.Forms.Timer { Interval = 60 };
            t.Tick += (s, e) => { if (GlassPanel.ShowShare() || ++tries > 50) t.Dispose(); };
            t.Start();
        }

        // The card is about to show.
        public static void Enter()
        {
            shown = true; stopping = false;
            if (server == null && PhoneShareServer.Enabled) Begin();
        }

        // The card went away (back, Stop, or Control Center closed).
        public static void Leave()
        {
            shown = false;
            if (stopping || (!picking && DateTime.UtcNow > keepUntil && server != null && !server.Busy)) Stop();
        }

        public static void StopOnLeave() { stopping = true; }

        public static void Begin()
        {
            Stop();
            var one = new PhoneShareServer();
            one.Add(waiting);
            if (!one.Start()) { problem = one.Status; one.Dispose(); return; }
            server = one; problem = ""; code = Qr.Make(one.Url);
            if (tick == null) { tick = new System.Windows.Forms.Timer { Interval = 500 }; tick.Tick += (s, e) => Poll(); }
            tick.Start();
        }

        static void Stop()
        {
            if (server != null) { server.Dispose(); server = null; waiting = new string[0]; }
            if (tick != null) tick.Stop();
        }

        static void Add(string[] paths)
        {
            waiting = waiting.Union(paths).ToArray();
            if (server != null) server.Add(paths);
        }

        static void Poll()
        {
            if (server == null) return;
            double idle = (DateTime.UtcNow - server.LastUse).TotalSeconds;
            if (!PhoneShareServer.Enabled || (!server.Busy && !picking && (idle > 300 || (!shown && idle > 30 && DateTime.UtcNow > keepUntil)))) Stop();
        }

        public static void Pick()
        {
            picking = true;
            TopBar bar = Application.OpenForms.OfType<TopBar>().FirstOrDefault();
            var t = new Thread(() =>
            {
                string[] picked = new string[0];
                try
                {
                    using (var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000), Size = new Size(1, 1) })
                    using (var dlg = new MacOpenDialog { Multiselect = true, Title = "Send files", CheckFileExists = true })
                    {
                        owner.Show();
                        if (dlg.ShowDialog(owner) == DialogResult.OK) picked = dlg.FileNames;
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
                if (bar != null && !bar.IsDisposed) bar.BeginInvoke(new Action(() => { picking = false; Open(picked); }));
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        public static void OpenReceived()
        {
            if (server == null) return;
            try
            {
                string dir = ShotFolder.Problem(server.SaveDir) == null ? server.SaveDir : PhoneShareServer.DefaultDir;
                Directory.CreateDirectory(dir); Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static List<PanelRow> Rows()
        {
            int tall = server != null ? 410 : 128;
            return new List<PanelRow> { PanelRow.Title("File Share"), new PanelRow { Kind = RowKind.Custom, Tall = tall } };
        }
    }

    sealed partial class GlassPanel
    {
        string shareSeen;

        internal static bool HasControlPanel { get { return Application.OpenForms.OfType<GlassPanel>().Any(f => f.glass && !f.closing); } }

        // Grows the File Share card in the open Control Center; false while the panel is not ready yet.
        internal static bool ShowShare()
        {
            GlassPanel p = Application.OpenForms.OfType<GlassPanel>().LastOrDefault(f => f.glass && !f.closing);
            if (p == null || p.Opening || !p.IsHandleCreated) return false;
            if (p.media != null)
            {
                if (p.media.Sheet == "share" && p.media.Goal > 0) { p.SheetSet(ShareCard.Rows()); return true; }
                p.CollapseMedia(); return false;
            }
            // The tile may have been removed from Control Center: grow from the top corner then.
            PanelRow tile = p.rows.FirstOrDefault(r => SheetOf(r) == "share");
            if (tile == null)
            {
                tile = PanelRow.Tile("File Share", "", "iphone", false, true, null);
                tile.Key = "iphone#x";
                tile.Rect = new Rectangle(Gutter, Gutter, Sx(CcLayout.Unit), Sx(CcLayout.Unit));
            }
            p.ExpandSheet(tile);
            return p.media != null;
        }

        void DrawShare(Graphics g, Rectangle rc, Color fg, Color dim)
        {
            PhoneShareServer server = ShareCard.Server;
            shareSeen = ShareCard.State;
            int x = rc.Left + Sx(8), w = rc.Width - Sx(16), y = rc.Top;
            Func<int, RectangleF> line = h => { var r = new RectangleF(x, y, w, Sx(h)); y += Sx(h); return r; };
            if (server == null)
            {
                bool off = !PhoneShareServer.Enabled, failed = !off && ShareCard.Problem.Length > 0;
                MediaText(g, off ? "File Share is off" : failed ? "Can't start" : "File Share stopped", semibold, fg, line(24), StringAlignment.Center);
                MediaText(g, failed ? ShareCard.Problem : "Opens a page on your Wi-Fi only", small, dim, line(18), StringAlignment.Center);
                if (!failed) MediaText(g, "while this card is open.", small, dim, line(18), StringAlignment.Center);
                ShareButton(g, new Rectangle(x, rc.Bottom - Sx(42), w, Sx(34)), off ? "Turn On" : "Try Again", null, Blue, Color.White,
                    () => { PhoneShareServer.Enabled = true; ShareCard.Begin(); SheetSet(ShareCard.Rows()); });
                return;
            }
            MediaText(g, "Scan with a phone camera on the same Wi-Fi", small, dim, line(20), StringAlignment.Center);
            y += Sx(8);
            DrawQr(g, new Rectangle(x + (w - Sx(188)) / 2, y, Sx(188), Sx(188)));
            y += Sx(198);
            MediaText(g, AppLanguage.Format("Code {0}", server.Code), semibold, fg, line(22), StringAlignment.Center);
            MediaText(g, AppLanguage.Format("or open {0}", server.Address), small, dim, line(18), StringAlignment.Center);
            y += Sx(8);
            MediaText(g, server.Headline, body, fg, line(20), StringAlignment.Center);
            MediaText(g, server.Note, small, dim, line(18), StringAlignment.Center);
            int done = server.Progress;
            if (done >= 0) MediaBar(g, new Rectangle(x + Sx(16), y + Sx(3), w - Sx(32), Sx(4)), done / 100.0, Blue);
            int half = (w - Sx(8)) / 2, top = rc.Bottom - Sx(84);
            Color pill = Color.FromArgb(30, fg);
            ShareButton(g, new Rectangle(x, top, half, Sx(34)), "Add Files", "plus", pill, fg, () => { ShareCard.Pick(); BeginClose(); });
            ShareButton(g, new Rectangle(x + w - half, top, half, Sx(34)), "Received", "folder", pill, fg, ShareCard.OpenReceived);
            ShareButton(g, new Rectangle(x, top + Sx(42), w, Sx(34)), "Stop Sharing", "stop",
                Theme.Light ? Color.FromArgb(255, 59, 48) : Color.FromArgb(255, 69, 58), Color.White, () => { ShareCard.StopOnLeave(); CollapseMedia(); });
        }

        // A capsule button, with its symbol before the label.
        void ShareButton(Graphics g, Rectangle r, string text, string symbol, Color fill, Color ink, Action click)
        {
            bool hot = media.Hits.Count == media.Hover;
            FillRound(g, r, r.Height / 2f, fill);
            if (hot) FillRound(g, r, r.Height / 2f, Color.FromArgb(34, Color.White));
            int icon = symbol == null ? 0 : Sx(18), tw = TextWidth(g, text, semibold, r.Width - icon - Sx(12));
            float left = r.Left + (r.Width - tw - icon) / 2f, cy = r.Top + r.Height / 2f, s = PanelRow.Scale;
            if (symbol != null)
            {
                float cx = left + Sx(6);
                using (var p = new Pen(ink, 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                using (var b = new SolidBrush(ink))
                {
                    if (symbol == "plus") { g.DrawLine(p, cx - 5 * s, cy, cx + 5 * s, cy); g.DrawLine(p, cx, cy - 5 * s, cx, cy + 5 * s); }
                    else if (symbol == "stop") using (GraphicsPath sq = Layered.RoundedRect(new RectangleF(cx - 4.5f * s, cy - 4.5f * s, 9 * s, 9 * s), 2 * s)) g.FillPath(b, sq);
                    else // folder
                        g.DrawPolygon(p, new[] { new PointF(cx - 6 * s, cy - 4.5f * s), new PointF(cx - 2 * s, cy - 4.5f * s), new PointF(cx, cy - 2.5f * s),
                            new PointF(cx + 6 * s, cy - 2.5f * s), new PointF(cx + 6 * s, cy + 5 * s), new PointF(cx - 6 * s, cy + 5 * s) });
                }
            }
            MediaText(g, text, semibold, ink, new RectangleF(left + icon, r.Top, tw + Sx(4), r.Height), StringAlignment.Near);
            media.Hits.Add(new KeyValuePair<Rectangle, Action>(r, click));
        }

        // Black on a white rounded card, whole pixels per module, so the camera reads it cleanly.
        static void DrawQr(Graphics g, Rectangle r)
        {
            bool[,] code = ShareCard.Code;
            if (code == null) return;
            using (GraphicsPath card = Layered.RoundedRect(r, Sx(16)))
            using (var white = new SolidBrush(Color.White)) g.FillPath(white, card);
            int n = code.GetLength(0), m = r.Width / (n + 6), side = m * n, x0 = r.Left + (r.Width - side) / 2, y0 = r.Top + (r.Height - side) / 2;
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.None; g.PixelOffsetMode = PixelOffsetMode.None;
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) if (code[x, y]) g.FillRectangle(Brushes.Black, x0 + x * m, y0 + y * m, m, m);
            g.Restore(state);
        }
    }
}
