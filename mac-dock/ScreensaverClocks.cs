// StandBy clock faces (original drawings): rolling digits, three analog dials, solar, large numeral, a dot world map
// with the day/night curve, world cities, float, bold, stacked and minimal; in a choice of colours or a moving rainbow.
// The red night look overrides every colour.

extern alias pf;

using System;
using System.Collections.Generic;
using System.Globalization;
using pf::System.Windows;
using pf::System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using Shape = pf::System.Windows.Shapes.Path;
using Ellipse = pf::System.Windows.Shapes.Ellipse;
using Rectangle = pf::System.Windows.Shapes.Rectangle;

namespace MacDock
{
    // Digits that roll up to their next value, each clipped to its own slot.
    class RollingDigits
    {
        sealed class Slot { public Canvas Box; public Shape Now, Old; public char Value; public double Since = -9; }
        readonly List<Slot> slots = new List<Slot>();
        string layout;
        double high;

        public void Set(Canvas into, string text, double t, double size, double centre, double baseline, string face, Brush fill, bool animate)
        {
            string key = text.Length + "|" + size + "|" + centre + "|" + baseline;
            if (key != layout)
            {
                foreach (Slot s in slots) into.Children.Remove(s.Box);
                slots.Clear(); layout = key; high = size;
                double total = 0;
                var widths = new double[text.Length];
                for (int i = 0; i < text.Length; i++) total += widths[i] = size * (text[i] == ':' ? 0.30 : 0.66);
                double x = centre - total / 2;
                for (int i = 0; i < text.Length; i++)
                {
                    var s = new Slot { Box = new Canvas { Clip = new RectangleGeometry(new Rect(-size * 0.05, 0, widths[i] + size * 0.1, size)) }, Now = new Shape { Fill = fill }, Old = new Shape { Fill = fill } };
                    s.Box.Children.Add(s.Old); s.Box.Children.Add(s.Now);
                    Canvas.SetLeft(s.Box, x); Canvas.SetTop(s.Box, baseline - size * 0.86);
                    foreach (Shape p in new[] { s.Now, s.Old }) { Canvas.SetLeft(p, widths[i] / 2); Canvas.SetTop(p, size * 0.86); p.RenderTransform = new TranslateTransform(); }
                    into.Children.Add(s.Box); slots.Add(s); x += widths[i];
                }
            }
            for (int i = 0; i < slots.Count; i++)
            {
                Slot s = slots[i];
                if (s.Value != text[i])
                {
                    if (s.Value != 0) { s.Old.Data = s.Now.Data; s.Since = t; }
                    s.Value = text[i];
                    double wide;
                    Geometry g = SaverScene.Glyphs(text.Substring(i, 1), face, size, out wide).Clone();
                    g.Transform = new TranslateTransform(-wide / 2, 0);
                    s.Now.Data = g;
                }
                double k = animate ? Math.Min(1, (t - s.Since) / 0.55) : 1;
                double e = 1 - Math.Pow(1 - k, 3);
                ((TranslateTransform)s.Now.RenderTransform).Y = (1 - e) * high;
                ((TranslateTransform)s.Old.RenderTransform).Y = -e * high;
                s.Old.Opacity = 1 - k; s.Old.Visibility = k < 1 ? Visibility.Visible : Visibility.Hidden;
            }
        }
        public void Clear() { slots.Clear(); layout = null; }
    }

    partial class StandByClock : StandByPanel
    {
        static readonly Color[] Solid = { Colors.White, Color.FromRgb(255, 159, 10), Color.FromRgb(48, 209, 88), Color.FromRgb(10, 132, 255), Color.FromRgb(255, 100, 160) };
        static readonly string[][] Cities =
        {
            new[] { "Cupertino", "Pacific Standard Time" }, new[] { "New York", "Eastern Standard Time" },
            new[] { "London", "GMT Standard Time" }, new[] { "Tokyo", "Tokyo Standard Time" },
        };

        int face = -1, colour = -1;
        double changed = -9;
        double bw, bh;
        Shape a, b, c;
        Brush tint, mark;
        GradientStopCollection rainbow;
        readonly RollingDigits roll = new RollingDigits();
        // Solar
        GradientStop skyTop, skyLow;
        Ellipse sun, glow;
        // World cities
        readonly StandByDial[] dials = new StandByDial[4];
        readonly Shape[] cityName = new Shape[4], cityTime = new Shape[4];
        // Float
        readonly Shape[] digits = new Shape[5];
        // World map
        Ellipse halo;
        WxPlace place;

        readonly int slot;
        public StandByClock(StandByState s, int slot) : base(s) { this.slot = slot; }

        void Build(double w, double h)
        {
            C.Children.Clear();
            Forget(); roll.Clear();
            a = b = c = null; rainbow = null; skyTop = null; designed = null; target = null; halo = null;
            figure.Clear(); figureSince.Clear();
            Color solid = Solid[Math.Min(colour, Solid.Length - 1)];
            if (State.Night) tint = Ink;
            else if (colour < Solid.Length) tint = new SolidColorBrush(solid);
            else
            {
                rainbow = new GradientStopCollection();
                for (int i = 0; i < 4; i++) rainbow.Add(new GradientStop(Colors.White, i / 3.0));
                tint = new LinearGradientBrush { GradientStops = rainbow, MappingMode = BrushMappingMode.RelativeToBoundingBox, StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            }
            mark = State.Night || colour == 0 ? Accent : tint;
            string name = StandByState.Faces[face];
            double r = Math.Min(w, h) * 0.44;
            if (IsDesign(name)) return; // drawn in Frame, on the design sheet
            else if (name == "solar")
            {
                var sky = Add(new Rectangle { Width = w, Height = h });
                skyTop = new GradientStop(Colors.Black, 0); skyLow = new GradientStop(Colors.Black, 1);
                sky.Fill = new LinearGradientBrush(new GradientStopCollection { skyTop, skyLow }, new Point(0, 0), new Point(0, 1));
                glow = Add(new Ellipse { Width = h * 0.5, Height = h * 0.5 });
                sun = Add(new Ellipse { Width = h * 0.12, Height = h * 0.12 });
                Shape horizon = Add(Line(State.Night ? Faint : new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 2));
                horizon.Data = new LineGeometry(new Point(w * 0.05, h * 0.74), new Point(w * 0.95, h * 0.74));
                a = Text(tint); b = Text(State.Night ? Dim : Brushes.White);
            }
            else if (name == "numeral") { a = Text(tint); b = Text(State.Night ? Dim : Brushes.White); c = Text(Dim); a.Opacity = 0.92; }
            else if (name == "world")
            {
                double cr = Math.Min(w / 10.5, h * 0.24);
                for (int i = 0; i < 4; i++)
                {
                    double x = w * (i + 0.5) / 4;
                    dials[i] = new StandByDial(this, "round", x, h * 0.43, cr / 466, false, Ink, mark);
                    dials[i].SecondHand.Visibility = Visibility.Hidden;
                    cityName[i] = Text(tint); cityTime[i] = Text(Dim);
                }
            }
            else if (name == "float")
                for (int i = 0; i < 5; i++)
                {
                    digits[i] = Text(tint);
                    digits[i].Stroke = tint; digits[i].StrokeLineJoin = PenLineJoin.Round;
                    digits[i].Opacity = 0.88;
                    digits[i].RenderTransform = new TransformGroup { Children = { new RotateTransform(), new TranslateTransform() } };
                }
            else { a = Text(tint); b = Text(name == "stacked" ? mark : Dim); c = Text(Dim); }
        }

        static Color Mix(Color p, Color q, double k) { return Color.FromRgb((byte)(p.R + (q.R - p.R) * k), (byte)(p.G + (q.G - p.G) * k), (byte)(p.B + (q.B - p.B) * k)); }

        // Sky colours through the day: hour, top, bottom.
        static readonly double[] Hours = { 0, 5, 7, 9, 16, 18, 20, 24 };
        static readonly Color[] Top = { Color.FromRgb(4, 6, 20), Color.FromRgb(18, 24, 62), Color.FromRgb(62, 104, 176), Color.FromRgb(28, 108, 208), Color.FromRgb(40, 100, 190), Color.FromRgb(48, 40, 110), Color.FromRgb(10, 12, 40), Color.FromRgb(4, 6, 20) };
        static readonly Color[] Low = { Color.FromRgb(14, 18, 44), Color.FromRgb(122, 72, 108), Color.FromRgb(255, 170, 110), Color.FromRgb(140, 200, 248), Color.FromRgb(170, 205, 235), Color.FromRgb(255, 120, 70), Color.FromRgb(46, 34, 80), Color.FromRgb(14, 18, 44) };

        // Coastlines drawn coarsely for MacDock: longitude, latitude pairs. Only dots inside them are shown.
        static readonly double[][] Land =
        {
            new double[] { -168,66, -156,71, -128,70, -95,72, -80,73, -62,60, -55,52, -66,45, -76,35, -81,25, -90,30, -97,26, -97,19, -88,21, -83,10, -78,8, -86,12, -105,20, -112,30, -124,40, -125,49, -135,58, -152,59, -165,55 },
            new double[] { -73,78, -60,83, -25,83, -18,76, -32,68, -43,60, -52,66, -58,76 },
            new double[] { -78,8, -62,11, -50,0, -35,-6, -39,-16, -48,-26, -58,-36, -65,-42, -68,-55, -74,-50, -72,-30, -70,-18, -81,-5 },
            new double[] { -17,15, -17,28, -6,36, 10,37, 20,32, 32,31, 43,12, 51,12, 40,-5, 40,-16, 32,-29, 20,-35, 15,-27, 12,-15, 9,4, -8,4 },
            new double[] { 43,-12, 50,-15, 47,-25, 43,-22 },
            new double[] { -9,37, -9,43, -2,44, -5,48, 4,52, 8,55, 5,60, 15,69, 28,71, 40,66, 60,69, 70,73, 105,78, 140,73, 170,70, 180,65, 163,60, 156,51, 142,59, 135,44, 129,35, 122,40, 121,31, 108,21, 108,11, 100,13, 104,2, 98,8, 94,16, 88,22, 80,15, 77,8, 72,21, 62,25, 57,26, 59,22, 45,12, 35,28, 36,36, 27,37, 22,37, 19,42, 13,46, 18,40, 12,44, 3,43, -2,37 },
            new double[] { -6,50, 1,51, -2,56, -5,58 },
            new double[] { 130,31, 136,35, 141,36, 142,45, 140,41, 133,35 },
            new double[] { 95,5, 106,-6, 115,-8, 106,-2 }, new double[] { 109,1, 117,7, 119,1, 114,-4, 110,-3 }, new double[] { 131,-1, 141,-3, 150,-10, 141,-9, 134,-4 },
            new double[] { 113,-22, 122,-18, 130,-12, 137,-12, 142,-11, 146,-19, 153,-25, 150,-37, 140,-38, 131,-32, 115,-35 },
            new double[] { 167,-46, 174,-41, 178,-38, 173,-35, 173,-42 },
        };

        static bool Inside(double[] p, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = p.Length - 2; i < p.Length; j = i, i += 2)
                if ((p[i + 1] > y) != (p[j + 1] > y) && x < (p[j] - p[i]) * (y - p[i + 1]) / (p[j + 1] - p[i + 1]) + p[i]) inside = !inside;
            return inside;
        }

        public override void Frame(double t, double w, double h)
        {
            DateTime now = DateTime.Now;
            int showing = State.FaceAt[slot];
            if (face != showing || colour != State.Colour || w != bw || h != bh)
            {
                if (face >= 0 && face != showing && State.Animate) changed = t;
                face = showing; colour = State.Colour; bw = w; bh = h;
                Build(w, h);
            }
            // A new face slides in the way the wheel or swipe went.
            double slid = Math.Min(1, (t - changed) / 0.35), eased = 1 - Math.Pow(1 - slid, 3);
            C.Opacity = eased;
            C.RenderTransform = slid < 1 ? new TranslateTransform(0, State.FaceDir * h * 0.18 * (1 - eased)) : Transform.Identity;
            if (rainbow != null) for (int i = 0; i < rainbow.Count; i++) rainbow[i].Color = Hue(t * 14 + i * 75, 0.7, 1, 255);
            double s = now.Second + now.Millisecond / 1000.0, hr = now.Hour + (now.Minute + s / 60) / 60;
            string name = StandByState.Faces[face];
            if (IsDesign(name)) Design(name, now, t, w, h);
            else if (name == "solar")
            {
                int k = 0; while (k < Hours.Length - 2 && hr >= Hours[k + 1]) k++;
                double f = (hr - Hours[k]) / (Hours[k + 1] - Hours[k]);
                if (!State.Night) { skyTop.Color = Mix(Top[k], Top[k + 1], f); skyLow.Color = Mix(Low[k], Low[k + 1], f); }
                // The sun crosses the sky from 6:00 to 18:00, the moon the other twelve hours.
                bool day = hr >= 6 && hr < 18;
                double part = ((hr + 18) % 24) % 12 / 12, x = w * (0.08 + 0.84 * part), y = h * (0.74 - 0.56 * Math.Sin(Math.PI * part));
                Color body = State.Night ? Color.FromRgb(255, 45, 32) : day ? Color.FromRgb(255, 214, 90) : Color.FromRgb(225, 232, 255);
                var fill = sun.Fill as SolidColorBrush;
                if (fill == null || fill.Color != body)
                {
                    sun.Fill = new SolidColorBrush(body);
                    glow.Fill = new RadialGradientBrush(Color.FromArgb(150, body.R, body.G, body.B), Color.FromArgb(0, body.R, body.G, body.B));
                }
                Canvas.SetLeft(sun, x - sun.Width / 2); Canvas.SetTop(sun, y - sun.Height / 2);
                Canvas.SetLeft(glow, x - glow.Width / 2); Canvas.SetTop(glow, y - glow.Height / 2);
                Write(a, Time(now), h * 0.17, w * 0.06, h * 0.94, 0);
                Write(b, Day(now, "dddd, d MMMM"), h * 0.04, w * 0.94, h * 0.9, 1);
            }
            else if (name == "numeral")
            {
                // The hour as tall as the screen in colour, the minutes over its corner.
                string[] parts = Time(now).Split(':');
                double size = Math.Min(h * 1.22, w * (parts[0].Length > 1 ? 0.62 : 0.9));
                Write(a, parts[0], size, w * 0.40, h / 2 + size * 0.36, 0.5, 0, "Inter-Bold");
                Write(b, parts[1], h * 0.27, w * 0.95, h * 0.86, 1, 0, "Inter-Bold");
                Write(c, Day(now, "ddd d MMM").ToUpperInvariant(), h * 0.045, w * 0.95, h * 0.58, 1);
            }
            else if (name == "world")
            {
                for (int i = 0; i < 4; i++)
                {
                    DateTime there = now;
                    try { there = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, Cities[i][1]); } catch (Exception e) { Program.Log(e); }
                    dials[i].Set(there, true);
                    int days = (there.Date - now.Date).Days;
                    double x = w * (i + 0.5) / 4;
                    Write(cityName[i], Cities[i][0], h * 0.05, x, h * 0.76, 0.5);
                    Write(cityTime[i], AppLanguage.FormatTime(there) + " · " + AppLanguage.Text(days == 0 ? "Today" : days > 0 ? "Tomorrow" : "Yesterday"), h * 0.032, x, h * 0.83, 0.5);
                }
            }
            else if (name == "float")
            {
                string text = Time(now);
                double size = Math.Min(h * 0.5, w * 0.27), step = size * 0.62, from = w / 2 - step * (text.Length - 1) / 2.0;
                for (int i = 0; i < digits.Length; i++)
                {
                    bool on = i < text.Length;
                    digits[i].Visibility = on ? Visibility.Visible : Visibility.Hidden;
                    if (!on) continue;
                    digits[i].StrokeThickness = size * 0.055;
                    Write(digits[i], text.Substring(i, 1), size, from + i * step, h / 2 + size * 0.36, 0.5, 0, "Inter-Bold");
                    var g = (TransformGroup)digits[i].RenderTransform;
                    var turn = (RotateTransform)g.Children[0];
                    turn.Angle = 7 * Math.Sin(t * 0.7 + i * 1.7); turn.CenterY = -size * 0.36;
                    ((TranslateTransform)g.Children[1]).Y = size * 0.07 * Math.Sin(t * 0.9 + i * 1.3);
                }
            }
            else if (name == "stacked")
            {
                string[] parts = Time(now).Split(':');
                double size = h * 0.55;
                Write(a, parts[0], size, w * 0.5, h * 0.485, 0.5);
                Write(b, parts[1], size, w * 0.5, h * 0.925, 0.5);
                Write(c, Day(now, "dddd, d MMMM"), h * 0.032, w * 0.04, h * 0.08);
            }
            else if (name == "minimal")
            {
                Write(a, Time(now), h * 0.16, w * 0.06, h * 0.84, 0, 0, "Inter-Medium");
                Write(b, Day(now, "dddd"), h * 0.045, w * 0.062, h * 0.9, 0, 0, "Inter-Medium");
            }
            else
            {
                double size = Math.Min(h * 0.5, w * 0.31);
                roll.Set(C, Time(now), t, size, w / 2, h / 2 + size * 0.36, "Inter-Bold", tint, State.Animate);
                Write(b, Day(now, "dddd, d MMMM"), size * 0.13, w / 2, h / 2 - size * 0.52, 0.5);
            }
        }
    }
}
