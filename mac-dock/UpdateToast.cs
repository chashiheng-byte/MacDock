// macOS notification banners at the top right, on live glass with the soft rim of the menus: "Check for Updates..."
// (one banner, rewritten by each new state) and the app's short messages (ScreenCapture.Toast), newest on top.
// A click dismisses one.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class UpdateToast : Form
    {
        const float W = 348, Radius = 22, Pad = 14, IconSize = 40, TextX = Pad + IconSize + 11;
        const double InMs = 340, OutMs = 200;
        const string UpdateTitle = "Software Update";
        const int Most = 4;

        static readonly List<UpdateToast> open = new List<UpdateToast>(); // newest first; UI thread only
        static readonly object fallbackGate = new object();
        static UpdateToast fallbackHost;

        // "seconds": how long it stays once shown. Safe from any thread.
        internal static void Post(string body, int seconds = 6) { OnUi(() => Open(UpdateTitle, body, seconds)); }
        internal static void Notify(string title, string body, int seconds = 4) { OnUi(() => Open(title, body, seconds)); }
        internal static void Dismiss()
        {
            OnUi(() => { var b = open.Find(x => x.heading == UpdateTitle && !x.leaving); if (b != null) b.Leave(); });
        }

        static void OnUi(Action a)
        {
            DockForm dock = DockForm.Instance;
            Action safe = () => { try { a(); } catch (Exception ex) { Program.Log("banner: " + ex); } };
            if (dock != null && dock.IsHandleCreated)
            {
                if (dock.InvokeRequired) dock.BeginInvoke(safe); else safe();
            }
            else if (Application.MessageLoop) safe();
            else
            {
                UpdateToast host;
                lock (fallbackGate) host = fallbackHost;
                if (host != null && !host.IsDisposed && host.IsHandleCreated)
                {
                    try { host.BeginInvoke(safe); return; }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
                // No dock and no message loop on this thread: give the banner its own.
                var t = new System.Threading.Thread(() =>
                {
                    safe();
                    UpdateToast first = open.Count > 0 ? open[0] : null;
                    if (first == null || first.IsDisposed) return;
                    lock (fallbackGate) fallbackHost = first;
                    try { Application.Run(first); }
                    finally { lock (fallbackGate) if (fallbackHost == first) fallbackHost = null; }
                });
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
            }
        }

        // The update banner is rewritten in place; a repeat of a showing message only restarts its time.
        static void Open(string title, string body, int seconds)
        {
            title = Typography.Safe(title);
            string safeBody = Typography.Safe(body);
            var same = open.Find(x => x.open_ == null && !x.leaving &&!x.IsDisposed && x.heading == title && (title == UpdateTitle || x.text == safeBody));
            if (same != null) { same.Say(body, seconds); Arrange(); return; }
            var banner = new UpdateToast { heading = title };
            banner.Say(body, seconds);
            Place(banner);
        }

        static void Place(UpdateToast banner)
        {
            open.Insert(0, banner);
            IntPtr drawn = banner.Handle; // draws it now, so its height is known before the others are placed
            Arrange();
            banner.y = banner.targetY;
            banner.Show();
            var staying = open.FindAll(x => !x.leaving);
            for (int i = Most; i < staying.Count; i++) staying[i].Leave();
        }

        // Stacks the banners that are staying under one another; the others glide to their new places.
        static void Arrange()
        {
            int at = int.MinValue;
            foreach (UpdateToast b in open)
            {
                if (b.leaving) continue;
                if (at == int.MinValue) at = b.box.Y;
                if (b.targetY != at)
                {
                    b.targetY = at;
                    if (b.vsync != null) { b.clock.Reset(); b.vsync.Wake(); }
                }
                at += b.box.Height + (int)Math.Round(8 * b.scale);
            }
        }

        readonly float scale, system;
        static Bitmap sharedLogo;
        static Bitmap SharedLogo { get { return sharedLogo ?? (sharedLogo = DockForm.Logo()); } }
        readonly Timer life = new Timer();
        readonly FrameClock clock = new FrameClock();
        VsyncDriver vsync;
        Surface surface;
        string text = "", heading = "";
        Rectangle box;
        double animT, shown, from, y;
        int targetY;
        bool leaving, started;

        UpdateToast()
        {
            Screen screen = Screen.PrimaryScreen;
            scale = Dpi.Of(screen);
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) system = g.DpiX / 96f;
            FormBorderStyle = FormBorderStyle.None; AutoScaleMode = AutoScaleMode.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            Rectangle wa = screen.WorkingArea;
            int w = (int)Math.Round(W * scale), margin = (int)Math.Round(12 * scale);
            int top = wa.Top > screen.Bounds.Top ? wa.Top + margin / 2 + 2 : wa.Top + (int)Math.Round(40 * scale); // under the menu bar
            box = new Rectangle(wa.Right - w - margin, top, w, 1);
            y = targetY = top;
            life.Tick += (s, e) => Leave();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x8 | 0x08000000; // layered, tool window, topmost, no-activate
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        void Say(string body, int seconds)
        {
            text = Typography.Safe(body);
            life.Stop(); life.Interval = Math.Max(1, seconds) * 1000; life.Start();
            if (IsHandleCreated) Redraw();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            vsync = new VsyncDriver(this, Animate);
            Redraw();
            vsync.Wake();
        }

        void Leave()
        {
            if (leaving || IsDisposed) return;
            leaving = true; life.Stop();
            from = shown; animT = 0; started = false;
            clock.Reset();
            if (vsync != null) vsync.Wake();
            else
            {
                open.Remove(this);
                if (IsHandleCreated) Close();
                else Dispose();
            }
            Arrange();
        }

        void Animate()
        {
            if (IsDisposed || !IsHandleCreated || vsync == null) return;
            double dt = clock.Next();
            if (started) animT += vsync.Frame(dt) * 1000; else { started = true; animT = vsync.Dt * 1000; }
            double length = Motion.Reduced ? 0 : leaving ? OutMs : InMs;
            double t = length <= 0 ? 1 : Math.Min(1, animT / length);
            shown = leaving ? from * (1 - t) : 1 - Math.Pow(1 - t, 3);
            if (leaving && t >= 1) { vsync.Sleep(); Close(); return; }
            y = Motion.Reduced ? targetY : y + (targetY - y) * (1 - Math.Exp(-Math.Min(dt, 0.05) * 16));
            if (Math.Abs(targetY - y) < 0.5) y = targetY;
            Push();
            if (t >= 1 && y == targetY) vsync.Sleep();
        }

        // Slides in from the right while fading, and leaves the same way. The blur follows the window.
        void Push()
        {
            if (surface == null) return;
            int slide = (int)Math.Round((1 - shown) * 48 * scale);
            surface.Present(Handle, box.X + slide + drag,(int)Math.Round(y), (byte)Math.Round(255 * Math.Max(0, Math.Min(1, shown))));
        }

        // The symbol for what the message is about; the app update and anything unmatched keep the MacDock logo.
        static string SymbolFor(string heading, string text)
        {
            if (heading == UpdateTitle) return null;
            string s = (heading + " " + text).ToLowerInvariant();
            Func<string[], bool> has = words => Array.Exists(words, w => s.Contains(w));
            if (text.StartsWith("Saved ") || text == "Saving…") return "arrow.down";
            if (has(new[] { "recycle bin", "delete" })) return "trash";
            if (has(new[] { "airdrop" })) return "airdrop";
            if (has(new[] { "folder" }) && has(new[] { "can't", "couldn't open", "blocked" })) return "folder";
            if (has(new[] { "record" })) return "rec";
            if (has(new[] { "copied", "copy that", "clipboard" })) return "doc.on.doc";
            if (has(new[] { "print" })) return "printer";
            if (has(new[] { "search", "not found" })) return "search";
            if (has(new[] { "screenshot", "capture" })) return "shot";
            if (has(new[] { "share" })) return "square.and.arrow.up";
            if (has(new[] { "reduce", "convert", "image" })) return "photo";
            if (has(new[] { "markup", "pdf" })) return "pencil";
            if (has(new[] { "waveform", "save", "file" })) return "doc";
            return null;
        }

        // A macOS app-style tile with a white symbol: red for recording, orange when something went wrong.
        void Icon(Graphics g, RectangleF r)
        {
            if (picture != null)
            {
                using (GraphicsPath clip = Layered.RoundedRect(r, 9f))
                {
                    g.SetClip(clip);
                    g.DrawImage(picture, r);
                    g.ResetClip();
                }
                return;
            }
            string name = SymbolFor(heading, text);
            if (name == null) { g.DrawImage(SharedLogo, r); return; }
            string s = text.ToLowerInvariant();
            bool wrong = s.Contains("couldn't") || s.Contains("can't") || s.Contains("failed") || s.Contains("blocked") || s.Contains("no longer");
            Color tone = wrong ? Color.FromArgb(255, 149, 10) : name == "rec" ? Color.FromArgb(255, 69, 58)
                : name == "trash" ? Color.FromArgb(122, 122, 130) : Color.FromArgb(10, 122, 255);
            var tile = RectangleF.Inflate(r, -1, -1);
            using (GraphicsPath p = Layered.RoundedRect(tile, 9))
            using (var fill = new LinearGradientBrush(r, ControlPaint.Light(tone, 0.35f), tone, 90f))
                g.FillPath(fill, p);
            float x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
            if (name == "shot" || name == "rec" || name == "airdrop") CcGlyphs.Draw(g, name, x, y, 1.2f, Color.White);
            else if (name == "search") StackSymbols.Draw(g, name, x, y, 1.2f, Color.White);
            else if (name == "arrow.down") HubArt.Draw(g, name, x, y, 1.2f, Color.White);
            else MenuGlyphs.Draw(g, name, x, y, 1.2f, Color.White);
        }

        void Redraw()
        {
            string locHeading = AppLanguage.Text(heading);
            string locText = AppLanguage.Text(text);
            Font title = Typography.FontFor(Typography.Text(10f / system, Weight.Semibold), locHeading), when = Typography.Text(8.5f / system);
            Font body = Typography.FontFor(Typography.Text(10f / system), locText);
            float textW = W - TextX - Pad, titleH, bodyH;
            using (var probe = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(probe))
            using (var sf = Wrap())
            {
                Typography.Prepare(g);
                titleH = title.GetHeight(g);
                bodyH = Math.Min((float)Math.Ceiling(body.GetHeight(g) * (open_ == null ? 3 : 5)) + 1, g.MeasureString(locText, body, new SizeF(textW, 400), sf).Height);
            }
            float h = Math.Max(IconSize + Pad * 2, Pad + titleH + 1 + bodyH + Pad) + ButtonSpace;
            int ph = (int)Math.Round(h * scale);
            if (surface == null || surface.Height != ph)
            {
                if (surface != null) surface.Dispose();
                surface = new Surface(box.Width, ph);
                box.Height = ph;
            }

            bool light = Theme.Light;
            Color ink = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(244, 244, 247);
            Color soft = light ? Color.FromArgb(150, 40, 40, 46) : Color.FromArgb(150, 235, 235, 245);
            var edge = new RectangleF(0.5f, 0.5f, box.Width / scale - 1.5f, box.Height / scale - 1.5f);
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Typography.Prepare(g);
                g.ScaleTransform(scale, scale);
                using (GraphicsPath p = Layered.RoundedRect(edge, Radius))
                {
                    using (var tint = new SolidBrush(GlassPanel.TileTint(LiveBlur.On, 40))) g.FillPath(tint, p);
                    // The menus' soft rim: the glass rim once at low strength, plus a faint dark hairline in light mode.
                    if (light || !GlassRim.On)
                        using (var pen = new Pen(light ? Color.FromArgb(20, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255))) g.DrawPath(pen, p);
                    if (GlassRim.On) GlassRim.Draw(g, edge, Radius, 1f, false, null, GlassRim.Soft);
                }
                float ch = box.Height / scale - ButtonSpace;
                Icon(g, new RectangleF(Pad, (ch - IconSize) / 2, IconSize, IconSize));
                float top = (ch - titleH - 1 - bodyH) / 2;
                using (var fg = new SolidBrush(ink))
                using (var dim = new SolidBrush(soft))
                using (var right = new StringFormat { Alignment = StringAlignment.Far })
                using (var one = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                using (var sf = Wrap())
                {
                    g.DrawStringAA(locHeading, title, fg, new RectangleF(TextX, top, textW - 34, titleH + 2), one);
                    string nowText = AppLanguage.Text("now");
                    g.DrawStringAA(nowText, Typography.FontFor(when, nowText), dim, new RectangleF(TextX, top + 1, textW, titleH + 2), right);
                    g.DrawStringAA(locText, body, fg, new RectangleF(TextX, top + titleH + 1, textW, bodyH + 1), sf);
                    DrawButtons(g, box.Height / scale - Pad - ButtonH, textW, ink, light);
                }
            }
            LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, box.Width - 1.5f, box.Height - 1.5f), Radius * scale));
            Push();
        }

        static StringFormat Wrap() { return new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit }; }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            open.Remove(this);
            if (vsync != null) { vsync.Dispose(); vsync = null; }
            Arrange();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                open.Remove(this);
                if (vsync != null) { vsync.Dispose(); vsync = null; }
                life.Dispose();
                if (picture != null) picture.Dispose();
                if (surface != null) surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
