// StandBy screensaver (like iPhone StandBy): full-screen screens chosen in Settings (ScreensaverScreens.cs).
// Click, swipe, wheel or the arrow keys change panels; a vertical swipe or Up/Down changes the clock face; N toggles
// the red night look. Pointer movement only shows the pointer and page dots; Esc, other keys or a right click leave.
// No network of its own: weather is MacDock's own feed, asked only when "Weather panel" is switched on (off by default).

extern alias pf;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using pf::System.Windows;
using pf::System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shape = pf::System.Windows.Shapes.Path;
using Ellipse = pf::System.Windows.Shapes.Ellipse;
using Rectangle = pf::System.Windows.Shapes.Rectangle;

namespace MacDock
{
    // What every display shows; changed by input on any of them.
    class StandByState
    {
        public static readonly string[] Faces = { "digital", "rolling", "analog", "square", "wide", "solar", "numeral", "worldmap", "world", "float", "bold", "stacked", "minimal" };
        public static readonly string[] FaceNames = { "Digital", "Rolling digits", "Analog round", "Analog square", "Analog wide", "Solar", "Large numeral", "World map", "World cities", "Float", "Bold", "Stacked", "Minimal" };
        public static readonly string[] Colours = { "white", "orange", "green", "blue", "pink", "rainbow" };
        public static readonly string[] ColourNames = { "White", "Orange", "Green", "Blue", "Pink", "Rainbow" };
        public int Colour;
        public readonly List<string> Panels = new List<string>();
        public int Panel, From = -1, Dir = 1;
        // Each clock screen keeps its own face; Face is the one of the screen showing.
        public int[] FaceAt;
        public int Face { get { return FaceAt[Panel]; } }
        public bool Night, Weather;
        public double Now, Switched = -9, Pointed = -9;
        bool? forced; // N key or night= argument
        public SaverPhotos.Library Photos;
        // Switches (Settings > Screensaver > StandBy).
        public bool Animate, Sweep, ShowAlarm, ShowBattery, ShowCharging, Captions, Save;
        public int AlarmTest = -1, EditSide;
        public DateTime Alarm; // next alarm, or MinValue
        double alarmAsked = -99;
        // Pointer: a drag follows the finger; holding still on the widgets page edits the stacks.
        public bool Held, HeldUsed, Editing;
        public Point HeldAt;
        public double HeldSince, HeldWidth = 1, DragX, Slide0, Back, BackAt = -9, PluggedAt = -9;
        bool? plugged;
        public readonly StandByStacksState Stacks;

        // Shared by all displays, refreshed off the UI thread once a second.
        public MediaInfo Media;
        public BitmapSource Cover;
        System.Drawing.Bitmap coverOf;
        bool polling;
        double polled = -9, asked = -999;

        public StandByState(Func<string, string> opt, SaverPhotos.Library photos)
        {
            Photos = photos;
            Colour = Math.Max(0, Array.IndexOf(Colours, opt("colour") ?? Saver.StandByColour));
            Weather = (opt("weather") ?? (Saver.StandByWeather ? "on" : "off")) == "on";
            if (opt("night") != null) forced = opt("night") == "on";
            Func<string, string, bool> on = (arg, key) => opt(arg) != null ? opt(arg) == "on" : SetCfg.GetBool(key, true);
            Animate = on("animate", "standby-animations"); Sweep = on("sweep", "standby-sweep"); ShowAlarm = on("alarmline", "standby-alarm");
            ShowBattery = on("battery", "standby-battery"); ShowCharging = on("charge", "standby-charging"); Captions = on("captions", "standby-captions");
            Save = opt("nosave") == null;
            int minute; if (int.TryParse(opt("alarm"), out minute)) AlarmTest = minute;
            if (opt("charging") == "on") PluggedAt = 1.5;
            // The screens chosen in Settings (or given as arguments), starting with the chosen one.
            bool thumb = opt("thumb") != null;
            string listed = opt("screens"), face = opt("face"), wanted = opt("panel"), start = opt("start");
            List<string> chosen = listed != null ? listed.Split(',').ToList() : StandByScreens.Chosen();
            if (face != null) { start = "face:" + face; if (!chosen.Contains(start)) chosen.Insert(0, start); }
            if (wanted != null)
            {
                start = wanted == "calendar" ? "date+calendar" : wanted == "weather" ? "date+weather" : wanted == "clock" ? chosen.FirstOrDefault(x => x.StartsWith("face:")) ?? "face:digital" : wanted;
                if (!chosen.Contains(start)) chosen.Add(start);
            }
            Panels.AddRange(chosen.Where(x => thumb || Weather || !x.Contains("weather")));
            if (Panels.Count == 0) Panels.Add("face:digital");
            if (thumb) Weather = false; // previews never fetch
            FaceAt = Panels.Select(x => x.StartsWith("face:") ? Math.Max(0, Array.IndexOf(Faces, x.Substring(5))) : 0).ToArray();
            Stacks = new StandByStacksState(Save, Weather, opt("rotate") == null ? (bool?)null : opt("rotate") == "on");
            Editing = opt("edit") == "on";
            Panel = Math.Max(0, Panels.IndexOf(start ?? (listed != null ? Panels[0] : StandByScreens.Start())));
            Night = NightNow();
        }

        bool NightNow()
        {
            if (forced.HasValue) return forced.Value;
            string mode = Saver.StandByNight;
            int h = DateTime.Now.Hour;
            return mode == "on" || (mode == "auto" && (h >= 22 || h < 6));
        }

        public void ToggleNight() { forced = !Night; Night = forced.Value; }
        // The kind of screen showing: "clock", "pair" (two widgets), "widgets", "music" or "photos".
        public string Page { get { string id = Panels[Panel]; return id.StartsWith("face:") ? "clock" : id.Contains("+") ? "pair" : id; } }

        // Wheel and touchpad: up and down turns the clock face or the stack under the pointer (the page elsewhere);
        // with Shift, or a sideways wheel, the page follows the scroll and settles when it stops.
        double turned, wheelAt = -9, faceAt = -9;
        bool wheeling;
        public int FaceDir = 1;

        public void Wheel(int delta, bool pages, bool leftSide)
        {
            if (Held) return;
            if (!pages && (Page == "clock" || Page == "widgets"))
            {
                turned = turned * delta < 0 ? delta : turned + delta;
                if (Math.Abs(turned) < 100 || Now - faceAt < 0.25) return;
                int dir = turned < 0 ? 1 : -1;
                turned = 0; faceAt = Now;
                if (Page == "clock") NextFace(dir); else Stacks.Turn(Editing ? EditSide : leftSide ? 0 : 1, dir, Now);
                return;
            }
            if (!wheeling && Now - Switched < 0.45) return; // the last page is still sliding in
            wheeling = true; wheelAt = Now; Editing = false;
            DragX = Math.Max(-HeldWidth * 0.95, Math.Min(HeldWidth * 0.95, DragX + delta * HeldWidth * 0.0022));
        }

        void SettleWheel()
        {
            if (!wheeling || Now - wheelAt < 0.14) return;
            wheeling = false;
            double drag = DragX; DragX = 0;
            if (Math.Abs(drag) < HeldWidth * 0.15) { Back = drag; BackAt = Now; return; }
            Switched = -9; Go(drag < 0 ? 1 : -1); Slide0 = Math.Min(1, Math.Abs(drag) / HeldWidth);
        }

        public void Width(double w) { if (w > 0) HeldWidth = w; }

        public void Down(Point at, double width) { Held = true; HeldUsed = false; HeldAt = at; HeldSince = Now; HeldWidth = Math.Max(1, width); DragX = 0; }
        public void Move(Point at)
        {
            if (!Held || HeldUsed) return;
            double dx = at.X - HeldAt.X, dy = at.Y - HeldAt.Y;
            if (DragX != 0 || (Math.Abs(dx) > 14 && Math.Abs(dx) > Math.Abs(dy))) DragX = dx;
        }
        // Ends a drag or swipe. False: it was a plain click.
        public bool Release(Point at)
        {
            if (!Held) return true;
            Held = false;
            double dx = at.X - HeldAt.X, dy = at.Y - HeldAt.Y, drag = DragX;
            DragX = 0;
            if (HeldUsed) return true;
            if (Math.Abs(dx) > 50 && Math.Abs(dx) >= Math.Abs(dy))
            {
                double far = Math.Abs(drag) / HeldWidth;
                Switched = -9; Go(dx < 0 ? 1 : -1); Slide0 = Math.Min(1, far);
                return true;
            }
            if (Math.Abs(dy) > 50)
            {
                if (Page == "clock") NextFace(dy < 0 ? 1 : -1);
                else if (Page == "widgets") Stacks.Turn(Editing ? EditSide : HeldAt.X < HeldWidth / 2 ? 0 : 1, dy < 0 ? 1 : -1, Now);
                return true;
            }
            if (drag != 0) { Back = drag; BackAt = Now; return true; }
            return false;
        }
        public void Go(int dir)
        {
            if (Now - Switched < 0.3) return;
            From = Panel; Dir = dir; Switched = Now; Slide0 = 0; Editing = false;
            Panel = (Panel + dir + Panels.Count) % Panels.Count; Program.Log("SAVER panel " + Panels[Panel]);
        }
        public void NextFace(int dir) { FaceDir = dir; FaceAt[Panel] = (Face + dir + Faces.Length) % Faces.Length; Program.Log("SAVER face " + Faces[Face]); }
        public void NextColour() { Colour = (Colour + 1) % Colours.Length; }

        public void Tick(double t)
        {
            Now = t;
            Night = NightNow();
            if (Held && !HeldUsed && DragX == 0 && Page == "widgets" && t - HeldSince > 0.6) { Editing = true; HeldUsed = true; EditSide = HeldAt.X < HeldWidth / 2 ? 0 : 1; Program.Log("SAVER edit stacks"); }
            SettleWheel();
            if (t - alarmAsked >= 5 || t < alarmAsked) { alarmAsked = t; Alarm = AlarmTest >= 0 ? DateTime.Today.AddDays(1).AddMinutes(AlarmTest) : StandByData.NextAlarm(DateTime.Now); }
            bool power = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            if (plugged.HasValue && !plugged.Value && power) PluggedAt = t;
            plugged = power;
            Stacks.Tick(t, Media, Editing);
            if (Weather && t - asked >= 60) { asked = t; Task.Run(() => { try { WeatherFeed.Ensure(); } catch (Exception e) { Program.Log(e); } }); }
            if (polling || t - polled < 1) return;
            polling = true; polled = t;
            Task.Run(() =>
            {
                try
                {
                    MediaInfo m = MediaFeed.Poll();
                    if (m != null && m.Art != coverOf)
                    {
                        BitmapImage b = null;
                        if (m.Art != null)
                            using (var ms = new MemoryStream())
                            {
                                m.Art.Save(ms, System.Drawing.Imaging.ImageFormat.Png); ms.Position = 0;
                                b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.StreamSource = ms; b.EndInit(); b.Freeze();
                            }
                        Cover = b; coverOf = m.Art;
                    }
                    Media = m;
                }
                catch (Exception e) { Program.Log("SAVER media: " + e.Message); }
                finally { polling = false; }
            });
        }
    }

    class SaverStandBy : SaverScene
    {
        readonly StandByState state;
        readonly Dictionary<int, StandByPanel> panels = new Dictionary<int, StandByPanel>();
        readonly Grid stage = new Grid();
        readonly Canvas dots = new Canvas();
        readonly StandByExtras extras;
        bool night;
        double builtW, builtH;

        public SaverStandBy(StandByState state)
        {
            this.state = state; night = state.Night;
            extras = new StandByExtras(state);
            Root.Children.Add(stage); Root.Children.Add(extras.Root); Root.Children.Add(dots);
        }

        StandByPanel Get(int i)
        {
            StandByPanel p;
            if (panels.TryGetValue(i, out p)) return p;
            string name = state.Panels[i];
            int plus = name.IndexOf('+');
            p = name.StartsWith("face:") ? new StandByClock(state, i) : plus > 0 ? new StandByPair(state, name.Substring(0, plus), name.Substring(plus + 1))
              : name == "widgets" ? new StandByStacks(state) : name == "music" ? new StandByMusic(state) : (StandByPanel)new StandByPhotos(state);
            p.Root.Background = Brushes.Black;
            p.Root.RenderTransform = new TranslateTransform();
            panels[i] = p;
            stage.Children.Add(p.Root);
            return p;
        }

        public override void Frame(double t, double w, double h)
        {
            state.Tick(t);
            if (night != state.Night || w != builtW || h != builtH)
            {
                night = state.Night; builtW = w; builtH = h;
                panels.Clear(); stage.Children.Clear(); extras.Reset();
            }
            double k = state.Animate ? Math.Min(1, (t - state.Switched) / 0.45) : 1;
            k = 1 - Math.Pow(1 - k, 3);
            bool moving = k < 1 && state.From >= 0;
            double x = moving ? state.Dir * w * (1 - state.Slide0) * (1 - k) : 0, otherX = x - state.Dir * w;
            int other = moving ? state.From : -1;
            if (state.DragX != 0)
            {
                x = state.DragX; otherX = x + (x < 0 ? w : -w);
                other = (state.Panel + (x < 0 ? 1 : -1) + state.Panels.Count) % state.Panels.Count;
            }
            else if (!moving && t - state.BackAt < 0.3) x = state.Back * Math.Pow(1 - (t - state.BackAt) / 0.3, 3);
            StandByPanel now = Get(state.Panel), old = other >= 0 ? Get(other) : null;
            foreach (StandByPanel p in panels.Values) p.Root.Visibility = p == now || p == old ? Visibility.Visible : Visibility.Hidden;
            ((TranslateTransform)now.Root.RenderTransform).X = x;
            now.Frame(t, w, h);
            if (old != null) { ((TranslateTransform)old.Root.RenderTransform).X = otherX; old.Frame(t, w, h); }
            extras.Frame(t, w, h);
            Chrome(t, w, h);
        }

        // Page dots after a change or a pointer move.
        void Chrome(double t, double w, double h)
        {
            Color ink = night ? Color.FromRgb(255, 40, 30) : Colors.White;
            int n = state.Panels.Count;
            if (dots.Children.Count != n) { dots.Children.Clear(); for (int i = 0; i < n; i++) dots.Children.Add(new Ellipse { Width = 8, Height = 8 }); }
            double show = Math.Max(Fade(t - state.Switched), Fade(t - state.Pointed));
            for (int i = 0; i < n; i++)
            {
                var d = (Ellipse)dots.Children[i];
                d.Fill = new SolidColorBrush(Color.FromArgb((byte)(i == state.Panel ? 230 : 80), ink.R, ink.G, ink.B));
                Canvas.SetLeft(d, w / 2 - n * 9 + i * 18 + 5); Canvas.SetTop(d, h - 34);
            }
            dots.Opacity = show;
        }

        static double Fade(double age) { return age < 2.5 ? 1 : Math.Max(0, 1 - (age - 2.5) / 0.6); }
    }

    // Text, strokes and colours shared by the panels.
    abstract partial class StandByPanel : SaverScene
    {
        protected readonly StandByState State;
        protected readonly Canvas C = new Canvas();
        protected readonly Brush Ink, Dim, Faint, Accent;
        readonly Dictionary<Shape, string> written = new Dictionary<Shape, string>();

        protected StandByPanel(StandByState state)
        {
            State = state;
            bool n = state.Night;
            Ink = Paint(n ? Color.FromRgb(255, 45, 32) : Colors.White);
            Dim = Paint(n ? Color.FromRgb(168, 28, 20) : Color.FromRgb(160, 160, 168));
            Faint = Paint(n ? Color.FromRgb(70, 10, 8) : Color.FromRgb(44, 44, 48));
            Accent = Paint(n ? Color.FromRgb(255, 45, 32) : Color.FromRgb(255, 159, 10));
            Root.Children.Add(C);
        }

        static Brush Paint(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        protected void Forget() { written.Clear(); target = null; }
        internal T Put<T>(T e) where T : UIElement { return Add(e); }
        protected Brush Green { get { return State.Night ? Accent : new SolidColorBrush(Color.FromRgb(48, 209, 88)); } }

        // Part of a circle, from twelve o'clock clockwise.
        protected static Geometry Arc(double x, double y, double r, double part)
        {
            if (part >= 0.999) return new EllipseGeometry(new Point(x, y), r, r);
            var g = new StreamGeometry();
            if (part > 0.001)
                using (var c = g.Open())
                {
                    double q = part * 2 * Math.PI;
                    c.BeginFigure(new Point(x, y - r), false, false);
                    c.ArcTo(new Point(x + r * Math.Sin(q), y - r * Math.Cos(q)), new Size(r, r), 0, part > 0.5, SweepDirection.Clockwise, true, false);
                }
            return g;
        }

        protected Shape Ring(double x, double y, double r, double thick, double part, Brush ink)
        {
            if (part < 0.999) { Shape under = Add(Line(Faint, thick)); under.Data = Arc(x, y, r, 1); }
            Shape s = Add(Line(ink, thick)); s.Data = Arc(x, y, r, part); return s;
        }

        protected Shape Bolt(double x, double y, double size, Brush ink)
        {
            Shape s = Add(new Shape { Fill = ink, Data = Geometry.Parse("M 14,2 L 5,14 H 11 L 10,22 L 19,10 H 13 Z") });
            s.RenderTransform = new ScaleTransform(size / 24, size / 24); Canvas.SetLeft(s, x - size / 2); Canvas.SetTop(s, y - size / 2); return s;
        }

        protected void Laptop(double x, double y, double size, Brush ink)
        {
            Shape s = Add(Line(ink, 1.6, "M 5,6 H 19 V 16 H 5 Z M 2,19 H 22"));
            s.RenderTransform = new ScaleTransform(size / 24, size / 24); Canvas.SetLeft(s, x - size / 2); Canvas.SetTop(s, y - size / 2);
        }

        // Heavy fonts already on this PC, opened by file (never looked up by name).
        internal static readonly string Rounded = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "ARLRDBD.TTF")) ? "ARLRDBD" : "Inter-Bold";
        internal static readonly string Wide = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "seguibl.ttf")) ? "seguibl" : "Inter-Bold";

        protected Shape Icon(string data, double x, double y, double size, Brush ink, bool filled = false)
        {
            Shape s = Add(filled ? new Shape { Fill = ink, Data = Geometry.Parse(data) } : Line(ink, 2, data));
            s.RenderTransform = new ScaleTransform(size / 24, size / 24);
            Canvas.SetLeft(s, x - size / 2); Canvas.SetTop(s, y - size / 2);
            return s;
        }

        internal Shape LocationArrow(double x, double y, double size, Brush ink) { return Icon("M 21,3 L 3,11 L 11,13 L 13,21 Z", x, y, size, ink, true); }

        // Two beamed notes (like music.note), one stroke, centred on (x, y).
        protected Shape MusicNote(double x, double y, double size, Brush ink)
        {
            Shape s = Add(Line(ink, 1.7, "M 9.5,17.5 A 3,2.5 0 1 1 3.5,17.5 A 3,2.5 0 1 1 9.5,17.5 V 6.5 L 19.5,4 V 15.5 A 3,2.5 0 1 1 13.5,15.5 A 3,2.5 0 1 1 19.5,15.5 M 9.5,10.5 L 19.5,8"));
            s.RenderTransform = new ScaleTransform(size / 24, size / 24);
            Canvas.SetLeft(s, x - size * 11.5 / 24); Canvas.SetTop(s, y - size * 12 / 24);
            return s;
        }

        // Single-stroke weather symbols in a 24 x 24 box.
        protected void Symbol(int code, bool day, double x, double y, double size, Brush ink)
        {
            const string cloud = "M 7,18 C 4,18 2.5,16 2.5,14 C 2.5,12 4,10.5 6,10.5 C 6.5,8 8.7,6 11.5,6 C 14.5,6 16.8,8.2 17,11 C 19.6,10.8 21.5,12.4 21.5,14.5 C 21.5,16.6 19.8,18 17.5,18 Z";
            string d;
            if (code <= 1) d = day ? "M 12,8 A 4,4 0 1 1 11.99,8 Z M 12,2 V 4 M 12,20 V 22 M 2,12 H 4 M 20,12 H 22 M 5,5 L 6.4,6.4 M 17.6,17.6 L 19,19 M 19,5 L 17.6,6.4 M 6.4,17.6 L 5,19"
                                   : "M 20,14.5 C 18.8,15 17.6,15.3 16.3,15.3 C 11.7,15.3 8,11.6 8,7 C 8,5.9 8.2,4.9 8.6,4 C 5.9,5.3 4,8.2 4,11.5 C 4,16.1 7.7,19.8 12.3,19.8 C 15.8,19.8 18.8,17.6 20,14.5 Z";
            else if (code <= 48) d = cloud + (code >= 45 ? " M 5,21 H 19" : "");
            else if (code >= 95) d = cloud + " M 12.5,16 L 10,20 H 13 L 11,23";
            else if ((code >= 71 && code <= 77) || code == 85 || code == 86) d = cloud + " M 8,21 V 21.1 M 12,22.5 V 22.6 M 16,21 V 21.1";
            else d = cloud + " M 8,20 L 7,22.5 M 12.5,20 L 11.5,22.5 M 17,20 L 16,22.5";
            Shape s = Add(Line(ink, 1.6, d));
            s.RenderTransform = new ScaleTransform(size / 24, size / 24);
            Canvas.SetLeft(s, x); Canvas.SetTop(s, y);
        }

        protected T Add<T>(T e) where T : UIElement { (target ?? C).Children.Add(e); return e; }
        protected Shape Text(Brush fill) { return Add(new Shape { Fill = fill }); }

        // x is the left edge, centre or right edge (align 0, 0.5, 1); y is the baseline. Too long a line ends in "...".
        protected void Write(Shape s, string text, double size, double x, double y, double align = 0, double max = 0, string face = "Inter-SemiBold")
        {
            string key = text + "|" + size + "|" + x + "|" + y + "|" + max + "|" + face;
            string had;
            if (written.TryGetValue(s, out had) && had == key) return;
            written[s] = key;
            double wide;
            Geometry g = TextShape(text, face, size, out wide);
            for (int cut = text.Length - 1; max > 0 && wide > max && cut > 0; cut--) g = TextShape(text.Substring(0, cut).TrimEnd() + "\u2026", face, size, out wide);
            s.Data = g;
            Canvas.SetLeft(s, x - wide * align); Canvas.SetTop(s, y);
        }

        internal static Shape Line(Brush ink, double thick, string data = null)
        {
            return new Shape { Stroke = ink, StrokeThickness = thick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Data = data == null ? null : Geometry.Parse(data) };
        }

        protected static string Time(DateTime t)
        {
            bool h24 = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H");
            return t.ToString(h24 ? "HH:mm" : "h:mm", CultureInfo.InvariantCulture);
        }

        protected static string Day(DateTime t, string format)
        {
            if (!AppLanguage.IsChinese) return t.ToString(format, CultureInfo.InvariantCulture);
            if (format == "ddd") return AppLanguage.WeekdayShort(t.DayOfWeek);
            if (format == "dddd") return AppLanguage.WeekdayFull(t.DayOfWeek);
            if (format == "MMM") return AppLanguage.MonthShort(t);
            if (format == "MMMM") return AppLanguage.MonthFull(t);
            if (format == "ddd d MMM" || format == "ddd, d MMM") return AppLanguage.FormatDateShortWdMd(t);
            if (format == "dddd, d MMMM") return AppLanguage.FormatDateWdMd(t);
            if (format == "MMMM yyyy") return AppLanguage.FormatDateYm(t);
            if (format == "d MMMM yyyy" || format == "d MMM yyyy") return AppLanguage.FormatDateYmd(t);
            return t.ToString(format, AppLanguage.DisplayCulture);
        }
    }

    class StandByMusic : StandByPanel
    {
        double bw, bh;
        Rectangle cover, track, done;
        Shape title, artist, note, none;
        Grid play, back, next;
        Shape playIcon;
        bool? playing;

        public StandByMusic(StandByState s) : base(s) { }

        Grid Button(string data, double u, double x, double y, Action act, out Shape icon)
        {
            var g = new Grid { Width = u * 1.4, Height = u * 1.4, Background = Brushes.Transparent, Tag = act };
            icon = Line(Ink, 2, data);
            icon.RenderTransform = new ScaleTransform(u / 24, u / 24);
            icon.Margin = new Thickness(u * 0.2);
            g.Children.Add(icon);
            Canvas.SetLeft(g, x); Canvas.SetTop(g, y);
            return Add(g);
        }

        public override void Frame(double t, double w, double h)
        {
            double u = Math.Min(w / 16, h / 9), left = w / 2 - 6.8 * u, top = h / 2 - 2.8 * u, side = u * 5.6, tx = left + side + u * 0.8, room = u * 7.2;
            if (w != bw || h != bh)
            {
                bw = w; bh = h; C.Children.Clear(); playing = null;
                cover = Add(new Rectangle { Width = side, Height = side, RadiusX = u * 0.35, RadiusY = u * 0.35, Fill = Faint });
                Canvas.SetLeft(cover, left); Canvas.SetTop(cover, top);
                note = MusicNote(left + side / 2, top + side / 2, side * 0.5, Dim);
                title = Text(Ink); artist = Text(Dim);
                track = Add(new Rectangle { Width = room, Height = u * 0.12, RadiusX = u * 0.06, RadiusY = u * 0.06, Fill = Faint });
                done = Add(new Rectangle { Height = u * 0.12, RadiusX = u * 0.06, RadiusY = u * 0.06, Fill = Ink });
                foreach (var r in new[] { track, done }) { Canvas.SetLeft(r, tx); Canvas.SetTop(r, top + u * 3.3); }
                Shape i1, i2;
                back = Button("M 11,6 L 4,12 L 11,18 Z M 20,6 L 13,12 L 20,18 Z", u, tx + u * 1.1, top + u * 3.9, MediaFeed.Previous, out i1);
                play = Button("M 8,5 L 19,12 L 8,19 Z", u, tx + u * 2.9, top + u * 3.9, MediaFeed.TogglePlayPause, out playIcon);
                next = Button("M 4,6 L 11,12 L 4,18 Z M 13,6 L 20,12 L 13,18 Z", u, tx + u * 4.7, top + u * 3.9, MediaFeed.Next, out i2);
                none = Text(Dim);
            }
            MediaInfo m = State.Media;
            foreach (UIElement e in C.Children) e.Visibility = (m == null) == (e == none) ? Visibility.Visible : Visibility.Hidden;
            if (m == null) { Write(none, "Nothing is playing", u * 0.5, w / 2, h / 2, 0.5); return; }
            BitmapSource art = State.Cover;
            if (art != null && !State.Night) { var fill = cover.Fill as ImageBrush; if (fill == null || fill.ImageSource != art) cover.Fill = new ImageBrush(art) { Stretch = Stretch.UniformToFill }; note.Visibility = Visibility.Hidden; }
            else cover.Fill = Faint;
            Write(title, m.Title ?? "", u * 0.7, tx, top + u * 1.4, 0, room, "Inter-Bold");
            Write(artist, m.Artist ?? "", u * 0.48, tx, top + u * 2.3, 0, room);
            MediaTimeline line = MediaFeed.Timeline;
            double part = line == null || line.Duration <= 0 ? 0 : line.Now / line.Duration;
            done.Width = room * part;
            track.Visibility = done.Visibility = line == null ? Visibility.Hidden : Visibility.Visible;
            if (playing != m.Playing) { playing = m.Playing; playIcon.Data = Geometry.Parse(m.Playing ? "M 8,5 V 19 M 16,5 V 19" : "M 8,5 L 19,12 L 8,19 Z"); }
        }
    }

}
