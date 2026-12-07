// Activity Monitor outside its window: the Island card and the desktop widget. Data is ActivityData. Written for C# 5.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;

namespace MacDock
{
    sealed partial class IslandForm
    {
        void DrawActivityCard(IslandCardContext c, RectangleF r)
        {
            ActivityData.Sample();
            float s = c.Scale, x = r.Left + 18, w = r.Width - 36;
            int last = ActivityData.Points - 1;
            double cpu = ActivityData.User[last] + ActivityData.Sys[last], mem = ActivityData.Mem[last];
            CardHeader(c, r, "network", "Activity Monitor", SysBlue);
            CardText(c, "CPU " + (int)Math.Round(cpu * 100) + "%", boldFont, Color.White, x, r.Top + 26 * s, w, 16 * s);
            // Rolling stacked bars: system (red) under user (blue).
            const int shown = 30;
            float step = w / shown, bw = Math.Max(1, step - 1.5f * s), h = 22 * s, bottom = r.Top + 66 * s;
            using (var back = new SolidBrush(c.Fade(Color.FromArgb(22, 255, 255, 255))))
            using (var sys = new SolidBrush(c.Fade(SysRed)))
            using (var user = new SolidBrush(c.Fade(SysBlue)))
                for (int i = 0; i < shown; i++)
                {
                    int k = ActivityData.Points - shown + i;
                    float bx = x + i * step, sh = h * ActivityData.Sys[k], uh = h * ActivityData.User[k];
                    c.G.FillRectangle(back, bx, bottom - h, bw, h);
                    c.G.FillRectangle(sys, bx, bottom - sh, bw, sh);
                    c.G.FillRectangle(user, bx, bottom - sh - uh, bw, uh);
                }
            CardText(c, AppLanguage.Format("Memory {0}%", (int)Math.Round(mem * 100)), nameFont, Secondary, x, r.Top + 68 * s, w, 15 * s);
            Bar(c, x, r.Top + 85 * s, w, 5 * s, mem, SysGreen);
        }
    }

    static partial class DeskArt
    {
        static void ActivityMonTile(Graphics g, RectangleF r, int size)
        {
            ActivityData.Sample();
            int last = ActivityData.Points - 1;
            float w = r.Width - 32;
            T(g, "Activity Monitor", 13, true, Blue, 16, 12, w, 18);
            string cpu = (int)Math.Round((ActivityData.User[last] + ActivityData.Sys[last]) * 100) + "%";
            string mem = (int)Math.Round(ActivityData.Mem[last] * 100) + "%";
            float[] load = ActivityData.User.Zip(ActivityData.Sys, (u, s) => u + s).ToArray();
            float netMax = Math.Max(65536, ActivityData.Down.Max()), diskMax = Math.Max(1048576, ActivityData.Read.Max());
            var names = new[] { "CPU", "Memory", "Network", "Disk" };
            var values = new[] { cpu, mem, "↓ " + Speed(ActivityData.Down[last]), ActivityData.DiskMissing ? "n/a" : Speed(ActivityData.Read[last]) };
            var data = new[] { load, ActivityData.Mem, ActivityData.Down, ActivityData.Read };
            var max = new[] { 1f, 1f, netMax, diskMax };
            var colors = new[] { Blue, Color.FromArgb(48, 209, 88), Color.FromArgb(100, 210, 255), Orange };
            // small: CPU and memory stacked; medium: all four side by side in two rows; large: four rows
            int count = size == 0 ? 2 : 4, columns = size == 1 ? 2 : 1, rows = count / columns;
            float cw = (w - 10 * (columns - 1)) / columns, ch = (r.Height - 36 - 12) / rows;
            for (int i = 0; i < count; i++)
            {
                float x = 16 + (i % columns) * (cw + 10), y = 36 + (i / columns) * ch;
                T(g, names[i], 11, false, Color.FromArgb(160, 255, 255, 255), x, y, cw, 15);
                T(g, values[i], 11, true, Color.White, x, y, cw, 15, StringAlignment.Far);
                Spark(g, new RectangleF(x, y + 17, cw, Math.Max(6, ch - 22)), data[i], max[i], colors[i]);
            }
        }

        static string Speed(float bytes)
        {
            if (bytes >= 1048576) return (bytes / 1048576).ToString("0.0") + " MB/s";
            return (bytes / 1024).ToString("0") + " KB/s";
        }

        static void Spark(Graphics g, RectangleF r, float[] h, float max, Color c)
        {
            Fill(g, Color.FromArgb(24, 255, 255, 255), r, 5);
            var pts = new PointF[h.Length];
            for (int i = 0; i < h.Length; i++)
                pts[i] = new PointF(r.X + r.Width * i / (h.Length - 1), r.Bottom - 1 - (r.Height - 3) * Math.Max(0, Math.Min(1, h[i] / max)));
            var state = g.Save();
            using (GraphicsPath clip = Layered.RoundedRect(r, 5)) g.SetClip(clip, CombineMode.Intersect);
            var area = new List<PointF>(pts) { new PointF(r.Right, r.Bottom), new PointF(r.Left, r.Bottom) };
            using (var b = new SolidBrush(Color.FromArgb(70, c))) g.FillPolygon(b, area.ToArray());
            using (var pen = new Pen(c, 1.2f)) g.DrawLines(pen, pts);
            g.Restore(state);
        }
    }
}
