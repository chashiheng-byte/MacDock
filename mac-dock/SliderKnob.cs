// The macOS 27 slider knob: a small white capsule on the thin track. While held it eases into slightly larger clear
// glass that magnifies the track toward its ends, and eases back on release. Every draggable slider draws it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MacDock
{
    static class SliderKnob
    {
        const double GrowMs = 150;
        sealed class Press { public double P; public double At; public bool Queued; }
        static readonly Dictionary<object, Press> live = new Dictionary<object, Press>(); // knobs not at rest (UI thread)
        static readonly Stopwatch clock = Stopwatch.StartNew();

        // "s" is the DPI factor; "value" is 0..1 along the track; "fill" and "rest" are the track's two colours.
        // "key" names the slider across redraws; "repaint" draws it again for the next step of the press animation.
        public static void Draw(Graphics g, RectangleF track, double value, bool held, float s, Color fill, Color rest, object key = null, Action repaint = null, float knobScale = 1f)
        {
            float t = (float)Step(key, held, repaint);
            float ks = knobScale <= 0 ? 1f : knobScale;
            float edge = Math.Min(10 * s * ks, track.Width / 2);
            float end = track.Left + track.Width * (float)Math.Max(0, Math.Min(1, value));
            float x = Math.Max(track.Left + edge, Math.Min(track.Right - edge, end));
            float w = (28 + 10 * t) * s * ks, h = (18 + 6 * t) * s * ks, cy = track.Top + track.Height / 2;
            var k = new RectangleF(x - w / 2, cy - h / 2, w, h);
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // soft shadow, a little deeper under the glass
            for (int i = 3; i >= 1; i--)
            {
                RectangleF under = RectangleF.Inflate(k, i * s / 2, i * s / 2);
                under.Offset(0, (0.5f + t) * s);
                Capsule(g, under, Color.FromArgb(9, 0, 0, 0));
            }
            if (t > 0.01f)
            {
                Capsule(g, k, Color.FromArgb((int)(10 * t), 255, 255, 255));
                Magnified(g, track, k, end, 0.6f * t, fill, rest);
                if (GlassRim.On) GlassRim.Draw(g, RectangleF.Inflate(k, -0.5f, -0.5f), k.Height / 2, s, false, false, t);
                using (GraphicsPath glass = Layered.RoundedRect(k, k.Height / 2))
                using (var pen = new Pen(Color.FromArgb((int)(55 * t), 0, 0, 0), s)) g.DrawPath(pen, glass);
            }
            if (t < 0.99f) Capsule(g, k, Color.FromArgb((int)(255 * (1 - t)), 255, 255, 255));
            g.Restore(state);
        }

        // 0 at rest, 1 fully glass, eased. Asks for the next frame while it is on its way.
        static double Step(object key, bool held, Action repaint)
        {
            if (key == null || repaint == null || Motion.Reduced) return held ? 1 : 0;
            Press p;
            double now = clock.Elapsed.TotalMilliseconds;
            if (!live.TryGetValue(key, out p))
            {
                if (!held) return 0;
                if (live.Count > 32) live.Clear(); // sliders that went away mid-press
                live[key] = p = new Press { At = now - 16 };
            }
            double move = Math.Min(40, now - p.At) / GrowMs, to = held ? 1 : 0;
            p.P = held ? Math.Min(1, p.P + move) : Math.Max(0, p.P - move);
            p.At = now;
            if (!held && p.P <= 0) { live.Remove(key); return 0; }
            if ((p.P != to || held) && !p.Queued) // while held it also watches for the release
            {
                p.Queued = true;
                var next = new Timer { Interval = p.P != to ? 15 : 60 };
                next.Tick += (o, e) =>
                {
                    next.Dispose();
                    p.Queued = false;
                    try { repaint(); } catch (Exception ex) { Program.Log(ex); }
                };
                next.Start();
            }
            return p.P * p.P * (3 - 2 * p.P);
        }

        static void Capsule(Graphics g, RectangleF r, Color c)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        // The track as the glass shows it: its true height in the middle, taller toward the ends. Drawn as shapes that
        // already stop at the glass's edge, so nothing is clipped and every edge stays smooth.
        static void Magnified(Graphics g, RectangleF track, RectangleF k, float end, float amount, Color fill, Color rest)
        {
            const int Steps = 24;
            float cx = k.Left + k.Width / 2, cy = track.Top + track.Height / 2, th = track.Height / 2, radius = k.Height / 2;
            float flat = k.Width / 2 - radius;
            Func<float, float> grown = x =>
            {
                float t = Math.Min(1, Math.Abs(x - cx) / (k.Width / 2));
                return 1 + amount * t * t * t * t;
            };
            Func<float, float> inside = x =>
            {
                float past = Math.Max(0, Math.Abs(x - cx) - flat);
                return (float)Math.Sqrt(Math.Max(0, radius * radius - past * past));
            };
            float stop = Math.Max(k.Left, Math.Min(k.Right, end));
            if (stop > k.Left + 0.5f) // filled side, with its round end
                Band(g, k.Left, stop, Steps, cy, fill, null, x =>
                {
                    float into = x - (end - th);
                    float half = into <= 0 ? th : (float)Math.Sqrt(Math.Max(0, th * th - into * into));
                    return Math.Min(inside(x), half * grown(x));
                });
            if (k.Right > stop + 0.5f) // unfilled side: only what swells past the straight track already drawn
            {
                Func<float, float> over = x => Math.Max(th, Math.Min(inside(x), th * grown(x)));
                Band(g, stop, k.Right, Steps, cy, rest, th, over);
            }
        }

        // The area between cy - half(x) and cy + half(x); with "hole", only the two strips outside cy +- hole.
        static void Band(Graphics g, float from, float to, int steps, float cy, Color c, float? hole, Func<float, float> half)
        {
            var top = new PointF[steps + 1];
            var low = new PointF[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float x = from + (to - from) * i / steps, h = half(x);
                top[i] = new PointF(x, cy - h);
                low[i] = new PointF(x, cy + h);
            }
            using (var b = new SolidBrush(c))
            {
                if (hole == null)
                {
                    var all = new List<PointF>(top);
                    for (int i = steps; i >= 0; i--) all.Add(low[i]);
                    g.FillPolygon(b, all.ToArray());
                    return;
                }
                foreach (PointF[] side in new[] { top, low })
                {
                    float inner = side == top ? cy - hole.Value : cy + hole.Value;
                    var strip = new List<PointF>(side);
                    strip.Add(new PointF(to, inner));
                    strip.Add(new PointF(from, inner));
                    g.FillPolygon(b, strip.ToArray());
                }
            }
        }
    }
}
