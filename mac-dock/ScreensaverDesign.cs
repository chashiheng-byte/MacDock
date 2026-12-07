// StandBy layouts measured on a 2576 x 1188 design sheet (a landscape phone), fitted to the screen: the shared drawing
// helpers, the analog dials, and the clock faces and widget contents placed to those measurements. Original drawings.

extern alias pf;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using pf::System.Windows;
using pf::System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shape = pf::System.Windows.Shapes.Path;
using Ellipse = pf::System.Windows.Shapes.Ellipse;
using Rectangle = pf::System.Windows.Shapes.Rectangle;

namespace MacDock
{
    abstract partial class StandByPanel
    {
        internal const double DW = 2576, DH = 1188;
        protected Canvas target; // where Add puts things; null: the panel itself

        // The phone layout is wider than a monitor: Zoom fills the height, Extra is the spare height above and below
        // (design units) that anchored things move into.
        protected static double Zoom(double w, double h) { return Math.Max(1, h * DW / (w * DH)); }
        protected static double Extra(double w, double h) { return (Zoom(w, h) - 1) * DH / 2; }

        // A design-sized canvas centred on a w x h screen; what is added next goes onto it.
        protected Canvas Sheet(double w, double h, double zoom = 1)
        {
            double s = Math.Min(w / DW, h / DH) * zoom;
            var d = new Canvas { Width = DW, Height = DH, RenderTransform = new MatrixTransform(s, 0, 0, s, (w - DW * s) / 2, (h - DH * s) / 2) };
            C.Children.Add(d);
            return target = d;
        }

        internal Brush Rgb(byte r, byte g, byte b) { return State.Night ? Night((byte)((r * 30 + g * 59 + b * 11) / 100)) : Paint(Color.FromRgb(r, g, b)); }
        static Brush Night(byte level) { return Paint(Color.FromRgb(level, (byte)(level * 18 / 100), (byte)(level * 13 / 100))); }
        internal Brush White { get { return State.Night ? Ink : Brushes.White; } }
        internal Brush Red { get { return State.Night ? Accent : Paint(Color.FromRgb(255, 66, 69)); } }
        internal Brush Grey { get { return Rgb(142, 141, 146); } }
        internal Brush Orange { get { return State.Night ? Accent : Paint(Color.FromRgb(255, 159, 10)); } }

        protected static double Measure(string text, double size, string face) { double wide; TextShape(text, face, size, out wide); return wide; }

        internal Shape T(Brush ink, string text, double size, double x, double baseline, double align = 0, string face = "Inter-SemiBold", double max = 0)
        {
            Shape s = Text(ink);
            Write(s, text, size, x, baseline, align, max, face);
            return s;
        }

        // Two words in two colours on one line, aligned as a whole.
        internal void Pair(string a, Brush inkA, string b, Brush inkB, double size, double x, double y, double align, string face = "Inter-SemiBold")
        {
            double first = Measure(a, size, face), gap = size * 0.27, all = first + gap + Measure(b, size, face);
            T(inkA, a, size, x - all * align, y, 0, face);
            T(inkB, b, size, x - all * align + first + gap, y, 0, face);
        }

        // The outline of a text stretched to fill a box exactly.
        internal static Geometry Fitted(string text, string face, Rect box, double turn = 0)
        {
            double wide;
            Geometry g = TextShape(text, face, 500, out wide);
            Rect b = g.Bounds;
            if (b.IsEmpty || b.Width < 1) return Geometry.Empty;
            double sx = box.Width / b.Width, sy = box.Height / b.Height;
            var m = new Matrix(sx, 0, 0, sy, box.X - b.X * sx, box.Y - b.Y * sy);
            if (turn != 0) m.RotateAt(turn, box.X + box.Width / 2, box.Y + box.Height / 2);
            var all = new GeometryGroup { FillRule = FillRule.Nonzero, Transform = new MatrixTransform(m) };
            all.Children.Add(g);
            all.Freeze();
            return all;
        }

        // Letter-spaced text ending at x.
        internal Shape Spaced(Brush ink, string text, double size, double right, double baseline, double spacing, string face)
        {
            var all = new GeometryGroup { FillRule = FillRule.Nonzero };
            double x = 0;
            foreach (char ch in text)
            {
                double wide;
                Geometry g = TextShape(ch.ToString(), face, size, out wide).Clone();
                if (ch == ' ') wide = size * 0.28;
                var one = new GeometryGroup { Transform = new TranslateTransform(x, 0) };
                one.Children.Add(g); all.Children.Add(one);
                x += wide + spacing;
            }
            Shape s = Add(new Shape { Fill = ink, Data = all });
            Canvas.SetLeft(s, right - x + spacing); Canvas.SetTop(s, baseline);
            return s;
        }

        // A filled alarm clock, size d, centred on (x, y).
        internal void AlarmClock(double x, double y, double d, Brush ink)
        {
            var face = Add(new Ellipse { Width = d * 0.76, Height = d * 0.76, Fill = ink });
            Canvas.SetLeft(face, x - d * 0.38); Canvas.SetTop(face, y - d * 0.33);
            foreach (int side in new[] { -1, 1 })
            {
                Shape bell = Add(Line(ink, d * 0.17)); bell.Data = new LineGeometry(new Point(x + side * d * 0.38, y - d * 0.30), new Point(x + side * d * 0.25, y - d * 0.41));
                Shape leg = Add(Line(ink, d * 0.09)); leg.Data = new LineGeometry(new Point(x + side * d * 0.24, y + d * 0.37), new Point(x + side * d * 0.33, y + d * 0.47));
            }
            Shape hands = Add(Line(Brushes.Black, d * 0.085));
            hands.Data = Geometry.Parse(string.Format(CultureInfo.InvariantCulture, "M {0},{1} V {2} H {3}", x, y - d * 0.15, y + d * 0.05, x - d * 0.14));
        }

        // "6:50" with a smaller "AM"; returns nothing when there is no alarm or the line is switched off.
        internal void AlarmText(DateTime at, double x, double baseline, double size, double align, Brush ink)
        {
            if (!State.ShowAlarm || at == DateTime.MinValue) return;
            bool h24 = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H");
            string time = at.ToString(h24 ? "HH:mm" : "h:mm", CultureInfo.InvariantCulture), half = h24 ? "" : at.ToString("tt", AppLanguage.DisplayCulture);
            double a = Measure(time, size, "Inter-SemiBold"), b = half == "" ? 0 : Measure(half, size * 0.74, "Inter-SemiBold") + size * 0.08, left = x - (a + b) * align;
            T(ink, time, size, left, baseline);
            if (half != "") T(ink, half, size * 0.74, left + a + size * 0.08, baseline);
        }

        // Alarm clock and time together, centred on x.
        internal void AlarmMark(DateTime at, double x, double baseline, double size, double align, Brush icon, Brush ink)
        {
            if (!State.ShowAlarm || at == DateTime.MinValue) return;
            double all = size * 1.3 + Measure("00:00 AM", size * 0.9, "Inter-SemiBold"), left = x - all * align;
            AlarmClock(left + size * 0.45, baseline - size * 0.36, size * 0.95, icon);
            AlarmText(at, left + size * 1.15, baseline, size, 0, ink);
        }

        // Today's date: "Mon Nov" over a huge day number, centred on x (design units).
        protected void DateBlock(DateTime now, double x)
        {
            Pair(Day(now, "ddd"), Red, Day(now, "MMM"), Grey, 200, x, 338, 0.5);
            string day = now.Day.ToString();
            double wide = 925 * Measure(day, 100, "Inter-SemiBold") / Measure("30", 100, "Inter-SemiBold");
            Add(new Shape { Fill = White, Data = Fitted(day, "Inter-SemiBold", new Rect(x - wide / 2, 455, wide, 590)) });
        }

        // The month grid (design units): red month, grey Sundays, today in a red circle.
        protected void Month(DateTime now, double x0)
        {
            T(Red, Day(now, "MMMM").ToUpperInvariant(), 82, x0 + 74, 178, 0, "Inter-Bold");
            var first = new DateTime(now.Year, now.Month, 1);
            int start = (int)AppLanguage.FirstDayOfWeek, lead = ((int)first.DayOfWeek - start + 7) % 7;
            int days = DateTime.DaysInMonth(now.Year, now.Month), rows = (lead + days + 6) / 7;
            double pitch = rows > 5 ? 122 : 147;
            for (int i = 0; i < 7; i++) T((start + i) % 7 == 0 ? Grey : White, AppLanguage.WeekdayInitial((DayOfWeek)((start + i) % 7)), 73, x0 + 104 + i * 140.2, 326, 0.5);
            for (int d = 1; d <= days; d++)
            {
                int cell = lead + d - 1;
                double x = x0 + 104 + cell % 7 * 140.2, y = 447 + cell / 7 * pitch;
                bool today = d == now.Day;
                if (today)
                {
                    var dot = Add(new Ellipse { Width = 130, Height = 130, Fill = Red });
                    Canvas.SetLeft(dot, x - 65); Canvas.SetTop(dot, y - 65);
                }
                Brush ink = today ? (State.Night ? Brushes.Black : Brushes.White) : (start + cell % 7) % 7 == 0 ? Grey : White;
                T(ink, d.ToString(), 73, x, y + 26, 0.5, today ? "Inter-Bold" : "Inter-SemiBold");
            }
        }

        // Today's events, or an all-clear (design units).
        protected void Agenda(DateTime now, double x)
        {
            T(Red, Day(now, "ddd, d MMM"), 112, x, 202);
            var events = new List<CalEvent>();
            try { events = LocalEvents.Range(now, now.Date.AddDays(1), true).OrderBy(e => e.Start).Take(4).ToList(); } catch (Exception e) { Program.Log(e); }
            if (events.Count == 0)
            {
                T(White, "No Events Today", 102, x, 327, 0, "Inter-Regular", 960);
                T(Grey, "Your day is clear", 102, x, 452, 0, "Inter-Regular", 960);
            }
            for (int i = 0; i < events.Count; i++)
            {
                double y = 340 + i * 200;
                Shape bar = Add(Line(Red, 14)); bar.Data = new LineGeometry(new Point(x + 8, y - 60), new Point(x + 8, y + 85));
                T(White, events[i].Title, 85, x + 45, y, 0, "Inter-Regular", 900);
                T(Grey, events[i].AllDay ? "All day" : Time(events[i].Start), 62, x + 45, y + 80);
            }
        }
    }

    // An analog clock in design units: "round" (all twelve numerals), "square" (four, rounded square) or "wide".
    class StandByDial
    {
        readonly RotateTransform hour, minute, second;
        public readonly Shape SecondHand;

        public StandByDial(StandByPanel on, string kind, double x, double y, double k, bool numerals, Brush ink, Brush accent, double taller = 0)
        {
            bool wide = kind == "wide", square = kind == "square", round = !wide && !square;
            for (int i = 0; i < 60; i++)
            {
                double q = i * Math.PI / 30, dx = Math.Sin(q), dy = -Math.Cos(q);
                bool major = i % 5 == 0;
                Point from, to;
                double thick;
                Brush brush;
                if (round)
                {
                    to = new Point(x + dx * 466 * k, y + dy * 466 * k); from = new Point(x + dx * 433 * k, y + dy * 433 * k);
                    thick = 11; brush = major ? ink : on.Rgb(90, 90, 92);
                }
                else
                {
                    double edge = wide ? Math.Min(Math.Abs(dx) < 1e-6 ? 1e9 : 1148 / Math.Abs(dx), Math.Abs(dy) < 1e-6 ? 1e9 : (522 + taller) / Math.Abs(dy))
                                       : 484 / Math.Pow(Math.Pow(Math.Abs(dx), 9) + Math.Pow(Math.Abs(dy), 9), 1.0 / 9);
                    bool side = wide && Math.Abs(dx) * (522 + taller) > Math.Abs(dy) * 1148;
                    double ratio = !major ? (wide ? (side ? 0.935 : 0.87) : 0.90) : wide ? (i % 30 == 0 ? 0.87 : i % 15 == 0 ? 0.81 : 0.573) : (i % 15 == 0 ? 0.80 : 0.70);
                    to = new Point(x + dx * edge * k, y + dy * edge * k); from = new Point(x + dx * edge * ratio * k, y + dy * edge * ratio * k);
                    thick = major ? (wide ? 11 : 8) : wide ? 6 : 9;
                    brush = major ? (wide ? on.Rgb(166, 166, 168) : ink) : wide ? (side ? on.Rgb(106, 106, 108) : on.Rgb(62, 62, 64)) : on.Rgb(90, 90, 92);
                }
                Shape tick = on.Put(StandByPanel.Line(brush, thick * k));
                tick.Data = new LineGeometry(from, to);
            }
            for (int n = 1; numerals && n <= 12; n++)
            {
                if (!round && n % 3 != 0) continue;
                double q = n * Math.PI / 6;
                if (wide)
                {
                    Rect box = n == 12 ? new Rect(-99, -403, 195, 108) : n == 3 ? new Rect(745, -54, 126, 110) : n == 6 ? new Rect(-66, 291, 130, 110) : new Rect(-870, -54, 126, 110);
                    if (n == 12) box.Y -= taller; else if (n == 6) box.Y += taller;
                    box = new Rect(x + box.X * k, y + box.Y * k, box.Width * k, box.Height * k);
                    on.Put(new Shape { Fill = ink, Data = StandByPanel.Fitted(n.ToString(), StandByPanel.Wide, box) });
                    continue;
                }
                double at = (round ? 355 : 295) * k, size = (round ? 117 : 148) * k, width;
                Shape num = on.Put(new Shape { Fill = ink, Data = SaverScene.Glyphs(n.ToString(), "Inter-SemiBold", size, out width) });
                Canvas.SetLeft(num, x + Math.Sin(q) * at - width / 2); Canvas.SetTop(num, y - Math.Cos(q) * at + size * 0.363);
            }
            double blade = wide ? 40 : 32;
            hour = Hand(on, x, y, 276 * k, blade * k, k, ink);
            minute = Hand(on, x, y, (wide ? 480 : square ? 494 : 452) * k, blade * 0.93 * k, k, ink);
            double hub = (wide ? 24 : 31) * k;
            var disc = on.Put(new Ellipse { Width = hub * 2, Height = hub * 2, Fill = ink });
            Canvas.SetLeft(disc, x - hub); Canvas.SetTop(disc, y - hub);
            second = new RotateTransform(0, x, y);
            SecondHand = on.Put(StandByPanel.Line(accent, (wide ? 8 : 6) * k));
            SecondHand.Data = new LineGeometry(new Point(x, y + (wide ? 92 : 82) * k), new Point(x, y - (wide ? 522 : square ? 482 : 466) * k));
            SecondHand.RenderTransform = second;
            double ring = (wide ? 17 : 20) * k, hole = (wide ? 7 : 9) * k;
            var orange = on.Put(new Ellipse { Width = ring * 2, Height = ring * 2, Fill = accent });
            Canvas.SetLeft(orange, x - ring); Canvas.SetTop(orange, y - ring);
            var black = on.Put(new Ellipse { Width = hole * 2, Height = hole * 2, Fill = Brushes.Black });
            Canvas.SetLeft(black, x - hole); Canvas.SetTop(black, y - hole);
        }

        // A thin neck at the centre, then a thick rounded blade.
        static RotateTransform Hand(StandByPanel on, double x, double y, double length, double thick, double k, Brush ink)
        {
            var turn = new RotateTransform(0, x, y);
            Shape neck = on.Put(StandByPanel.Line(ink, 14 * k)), bar = on.Put(StandByPanel.Line(ink, thick));
            neck.Data = new LineGeometry(new Point(x, y), new Point(x, y - 90 * k));
            bar.Data = new LineGeometry(new Point(x, y - 78 * k - thick / 2), new Point(x, y - length + thick / 2));
            neck.RenderTransform = bar.RenderTransform = turn;
            return turn;
        }

        // sweep: the second hand glides; otherwise it steps with a short spring.
        public void Set(DateTime now, bool sweep)
        {
            double part = now.Millisecond / 1000.0, s = now.Second + part;
            if (!sweep) { double k = Math.Min(1, part / 0.22); s = now.Second - 1 + k + Math.Sin(k * Math.PI) * 0.18; }
            double m = now.Minute + (now.Second + part) / 60;
            second.Angle = s * 6; minute.Angle = m * 6; hour.Angle = (now.Hour % 12 + m / 60) * 30;
        }
    }

    // The clock faces drawn on the design sheet.
    partial class StandByClock
    {
        static readonly bool HasImpact = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "impact.ttf"));

        static bool IsDesign(string name) { return name == "analog" || name == "square" || name == "wide" || name == "rolling" || name == "bold" || name == "worldmap"; }

        readonly Dictionary<int, char> figure = new Dictionary<int, char>();
        readonly Dictionary<int, double> figureSince = new Dictionary<int, double>();
        readonly List<Shape> figureShapes = new List<Shape>();
        StandByDial face2;
        string designed;
        double designedAt;

        void Design(string name, DateTime now, double t, double w, double h)
        {
            string time = Time(now);
            bool dialled = name == "analog" || name == "square" || name == "wide";
            string key = name + (dialled ? now.ToString("yyyyMMdd") : now.ToString("yyyyMMddHHmm")) + State.Alarm.Ticks + State.ShowAlarm + colour;
            if (key != designed)
            {
                designed = key; designedAt = t;
                C.Children.Clear(); Forget(); figureShapes.Clear();
                Sheet(w, h, name == "wide" || name == "worldmap" ? 1 : Zoom(w, h));
                if (dialled)
                {
                    Brush white = colour == 0 ? Rgb(244, 244, 246) : tint;
                    face2 = new StandByDial(this, name == "analog" ? "round" : name, 1288, 594, 1, true, white, Orange, name == "wide" ? Extra(w, h) : 0);
                    if (name == "wide")
                    {
                        // Over the dial but under nothing that moves through them: alarm on the left, day on the right.
                        if (State.ShowAlarm && State.Alarm != DateTime.MinValue) { AlarmClock(730, 592, 52, Orange); AlarmText(State.Alarm, 772, 617, 66, 0, White); }
                        Pair(Day(now, "ddd").ToUpperInvariant(), Red, now.Day.ToString(), White, 66, 1680, 617, 0);
                    }
                }
                else if (name == "rolling") Blobs(time, now, t);
                else if (name == "bold") Tall(time, now);
                else Map(now, time, w, h);
            }
            if (dialled) face2.Set(now, State.Sweep);
            if (name == "rolling")
            {
                // A figure that changed rises into place.
                double k = State.Animate ? Math.Min(1, (t - designedAt) / 0.55) : 1, e = 1 - Math.Pow(1 - k, 3);
                foreach (Shape s in figureShapes)
                {
                    bool fresh = figureSince.ContainsKey((int)s.Tag) && Math.Abs(figureSince[(int)s.Tag] - designedAt) < 0.001;
                    ((TranslateTransform)s.RenderTransform).Y = fresh ? (1 - e) * 220 : 0;
                    s.Opacity = fresh ? k : 1;
                }
            }
            if (name == "worldmap" && halo != null)
            {
                double pulse = (t % 2) / 2;
                halo.Opacity = State.Animate ? 0.45 * (1 - pulse) : 0;
                halo.RenderTransform = new ScaleTransform(0.6 + pulse * 1.2, 0.6 + pulse * 1.2);
            }
        }

        // Huge rounded figures that overlap, the middle one darker, with two frosted colon dots.
        void Blobs(string time, DateTime now, double t)
        {
            string figures = time.Replace(":", "");
            int n = figures.Length, colon = time.IndexOf(':'), middle = n / 2;
            Rect[] boxes = n == 3 ? new[] { new Rect(445, 188, 536, 797), new Rect(1025, 185, 622, 798), new Rect(1555, 190, 590, 805) }
                                  : new[] { new Rect(150, 188, 450, 797), new Rect(560, 190, 520, 797), new Rect(1380, 185, 560, 798), new Rect(1860, 190, 540, 805) };
            double[] turns = n == 3 ? new[] { 2.5, -4.0, 1.5 } : new[] { 2.5, 1.0, -4.0, 1.5 };
            Color yellow = colour == 0 ? Color.FromRgb(253, 218, 79) : Solid[Math.Min(colour, Solid.Length - 1)];
            Brush bright = State.Night ? Rgb(255, 90, 80) : colour == Solid.Length ? tint : new SolidColorBrush(yellow);
            Brush dark = State.Night ? Rgb(120, 20, 15) : new SolidColorBrush(Color.FromRgb((byte)(yellow.R * 0.70), (byte)(yellow.G * 0.70), (byte)(yellow.B * 0.56)));
            var shapes = new Geometry[n];
            for (int i = 0; i < n; i++)
            {
                shapes[i] = Fitted(figures.Substring(i, 1), Rounded, boxes[i], turns[i]);
                if (!figure.ContainsKey(i) || figure[i] != figures[i]) { if (figure.ContainsKey(i)) figureSince[i] = t; figure[i] = figures[i]; }
                Shape s = Add(new Shape { Fill = i == middle ? dark : bright, Data = shapes[i], Tag = i, RenderTransform = new TranslateTransform() });
                figureShapes.Add(s);
            }
            // Where the next figure lies over the darker one the light adds up.
            if (middle + 1 < n)
            {
                Shape lit = Add(new Shape { Fill = State.Night ? Rgb(255, 130, 120) : new SolidColorBrush(Color.FromRgb(255, 240, 112)), Data = Geometry.Combine(shapes[middle], shapes[middle + 1], GeometryCombineMode.Intersect, null), Tag = middle + 1, RenderTransform = new TranslateTransform() });
                figureShapes.Add(lit);
            }
            double cx = n == 3 ? 986 : 1230;
            foreach (Point at in new[] { new Point(cx - 6, 409), new Point(cx + 6, 778) })
            {
                var disc = new EllipseGeometry(at, 98, 98);
                Add(new Shape { Fill = Rgb(192, 192, 192), Data = disc });
                for (int i = 0; i < n; i++)
                {
                    Geometry over = Geometry.Combine(disc, shapes[i], GeometryCombineMode.Intersect, null);
                    if (!over.IsEmpty()) Add(new Shape { Fill = new SolidColorBrush(State.Night ? Color.FromArgb(150, 255, 110, 100) : Color.FromArgb(215, 247, 239, 206)), Data = over });
                }
            }
            if (State.ShowAlarm && State.Alarm != DateTime.MinValue)
            {
                Canvas sheet = target;
                var slanted = new Canvas { RenderTransform = new RotateTransform(-6, 1860, 1070) };
                sheet.Children.Add(slanted); target = slanted;
                AlarmClock(1732, 1072, 58, State.Night ? Accent : new SolidColorBrush(Color.FromRgb(255, 40, 0)));
                AlarmText(State.Alarm, 1776, 1096, 68, 0, White);
                target = sheet;
            }
        }

        // Condensed heavy figures over the left three quarters; day top right, alarm bottom right.
        void Tall(string time, DateTime now)
        {
            Brush blue = State.Night ? Ink : colour != 0 ? tint : new SolidColorBrush(Color.FromRgb(122, 169, 242));
            string heavy = HasImpact ? "impact" : Wide, figures = time.Replace(":", "");
            int n = figures.Length;
            Rect[] boxes = n == 3 ? new[] { new Rect(280, 171, 354, 852), new Rect(879, 171, 416, 852), new Rect(1341, 161, 380, 871) }
                                  : new[] { new Rect(250, 171, 300, 852), new Rect(590, 171, 330, 852), new Rect(1100, 171, 330, 852), new Rect(1470, 171, 330, 852) };
            for (int i = 0; i < n; i++) Add(new Shape { Fill = blue, Data = Fitted(figures.Substring(i, 1), heavy, boxes[i]) });
            double cx = n == 3 ? 680 : 936;
            Add(new Shape { Fill = blue, Data = new EllipseGeometry(new Point(cx + 74, 373), 74, 77) });
            Add(new Shape { Fill = blue, Data = new EllipseGeometry(new Point(cx + 74, 820), 74, 77) });
            Pair(Day(now, "ddd").ToUpperInvariant(), blue, now.Day.ToString(), White, 80, 1898, 226, 0);
            if (State.ShowAlarm && State.Alarm != DateTime.MinValue) { AlarmClock(1930, 892, 70, blue); AlarmText(State.Alarm, 1895, 1020, 80, 0, White); }
        }

        // The dot map: land dots on a regular grid, lit where it is day, with the day/night line.
        void Map(DateTime now, string time, double w, double h)
        {
            DateTime utc = now.ToUniversalTime();
            double dec = -23.44 * Math.Cos(2 * Math.PI * (utc.DayOfYear + 10) / 365.0) * Math.PI / 180, sunLon = -15 * (utc.TimeOfDay.TotalHours - 12);
            if (Math.Abs(dec) < 0.01) dec = 0.01;
            double zoom = Zoom(w, h), extra = Extra(w, h);
            Func<double, double> tall = y => 594 + (y - 594) * zoom;
            Func<double, double> px = lon => 278 + (lon + 172) * 6.25, py = lat => tall(127 + (78 - lat) * 7.14);
            var day = new GeometryGroup(); var night = new GeometryGroup();
            for (double y = 127; y < 1060; y += 36.9)
                for (double x = 278; x < 2460; x += 36.8)
                {
                    double lon = (x - 278) / 6.25 - 172, lat = 78 - (y - 127) / 7.14;
                    if (!Land.Any(p => Inside(p, lon, lat))) continue;
                    double q = lat * Math.PI / 180, up = Math.Sin(q) * Math.Sin(dec) + Math.Cos(q) * Math.Cos(dec) * Math.Cos((lon - sunLon) * Math.PI / 180);
                    (up > 0 ? day : night).Children.Add(new EllipseGeometry(new Point(x, tall(y)), 11, 11));
                }
            var line = new StreamGeometry();
            using (var g = line.Open())
                for (int i = 0; i <= 120; i++)
                {
                    double x = 255 + i * (2483 - 255) / 120.0, lon = (x - 278) / 6.25 - 172;
                    double lat = Math.Atan(-Math.Cos((lon - sunLon) * Math.PI / 180) / Math.Tan(dec)) * 180 / Math.PI;
                    var p = new Point(x, Math.Max(tall(150), Math.Min(tall(1112), py(lat))));
                    if (i == 0) g.BeginFigure(p, false, false); else g.LineTo(p, true, true);
                }
            line.Freeze();
            var picture = new DrawingVisual();
            using (DrawingContext d = picture.RenderOpen())
            {
                d.PushTransform(new TranslateTransform(0, extra));
                d.DrawGeometry(Rgb(80, 80, 82), null, night);
                d.DrawGeometry(Rgb(204, 204, 204), null, day);
                var fade = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, tall(250)), EndPoint = new Point(0, tall(1112)) };
                fade.GradientStops.Add(new GradientStop(State.Night ? Color.FromRgb(180, 30, 22) : Color.FromRgb(153, 153, 153), 0));
                fade.GradientStops.Add(new GradientStop(State.Night ? Color.FromRgb(40, 6, 4) : Color.FromRgb(24, 24, 24), 1));
                d.DrawGeometry(null, new Pen(fade, 11) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, line);
            }
            // Thousands of dots: painted into one picture once a minute.
            var source = PresentationSource.FromVisual(Root);
            double scale = Math.Min(w / DW, h / DH) * (source == null ? 1 : source.CompositionTarget.TransformToDevice.M11);
            var bitmap = new RenderTargetBitmap((int)(DW * scale), (int)((DH + 2 * extra) * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(picture); bitmap.Freeze();
            var shown = Add(new pf::System.Windows.Controls.Image { Source = bitmap, Width = DW, Height = DH + 2 * extra });
            Canvas.SetTop(shown, -extra);
            place = WeatherFeed.Where(); // the weather place or the time zone's city: nothing is fetched
            var here = new Point(px(place.Lon), py(place.Lat));
            halo = Add(new Ellipse { Width = 50, Height = 50, Fill = Orange, RenderTransformOrigin = new Point(0.5, 0.5) });
            var dot = Add(new Ellipse { Width = 50, Height = 50, Fill = State.Night ? Accent : new SolidColorBrush(Color.FromRgb(255, 146, 48)) });
            foreach (Ellipse e in new[] { halo, dot }) { Canvas.SetLeft(e, here.X - 25); Canvas.SetTop(e, here.Y - 25); }
            LocationArrow(168, 123 - extra, 62, White);
            T(White, time, 72, 212, 150 - extra);
            T(dot.Fill, place.Name ?? "", 72, 138, 818 + extra, 0, "Inter-SemiBold", 900);
            T(White, time, 250, 134, 1050 + extra);
        }
    }
}
