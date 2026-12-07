// The shared base of MacDock's own panels (open / save / folder, print, open with): a borderless live-blurred glass
// sheet, drawn in logical pixels, with a short compositor-paced fade in and out.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MacDock
{
    class MacPanelBase : Form
    {
        const int Radius = 18;
        const double FadeMs = 140;

        protected readonly float s;
        readonly int wide, tall;
        Surface surface;
        VsyncDriver driver;
        System.Diagnostics.Stopwatch fadeClock;
        double alpha;
        bool leaving, accepted;
        Point grab;
        bool dragging;
        protected int hover, held; // hit ids, 0 none

        protected MacPanelBase(IWin32Window owner, int width, int height, string title)
        {
            wide = width; tall = height;
            var form = owner as Form;
            bool real = form != null && !form.IsDisposed && form.Visible && form.Width > 200 && form.Opacity > 0.05 && SystemInformation.VirtualScreen.IntersectsWith(form.Bounds);
            Screen screen = real ? Screen.FromControl(form) : Screen.FromPoint(Cursor.Position);
            s = Math.Min(Dpi.Of(screen), Math.Min(screen.WorkingArea.Width / (float)width, screen.WorkingArea.Height / (float)height));
            Text = AppLanguage.Text(title);
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; AutoScaleMode = AutoScaleMode.None; KeyPreview = true;
            TopMost = !real || form.TopMost;
            StartPosition = FormStartPosition.Manual;
            var size = new Size(P(width), P(height));
            Rectangle area = screen.WorkingArea, over = real ? form.Bounds : area;
            Bounds = new Rectangle(
                Math.Max(area.Left, Math.Min(area.Right - size.Width, over.Left + (over.Width - size.Width) / 2)),
                Math.Max(area.Top, Math.Min(area.Bottom - size.Height, over.Top + (over.Height - size.Height) / 2)), size.Width, size.Height);
        }

        protected int P(float v) { return (int)Math.Round(v * s); }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80; return cp; } // layered, tool window
        }

        protected static Color Blue { get { return Color.FromArgb(10, 132, 255); } }
        protected static Color Ink { get { return Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(242, 242, 246); } }
        protected static Color Soft { get { return Theme.Light ? Color.FromArgb(150, 40, 40, 46) : Color.FromArgb(150, 235, 235, 245); } }
        protected static Color Wash(int a) { return Color.FromArgb(a, Theme.Light ? Color.Black : Color.White); }

        // ---------- drawing ----------

        protected virtual void PaintContent(Graphics g) { }

        internal void Redraw()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (surface == null) { surface = new Surface(Width, Height); surface.Bitmap.SetResolution(96, 96); }
            using (Graphics g = surface.Begin()) Paint0(g);
            LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), Radius * s));
            surface.Present(Handle, Left, Top, (byte)Math.Round(255 * alpha));
        }

        void Paint0(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            Typography.Prepare(g);
            var edge = new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f);
            using (GraphicsPath path = Layered.RoundedRect(edge, Radius * s))
            {
                int a = LiveBlur.Here ? (Theme.Light ? 215 : 212) : 255; // no blur on this thread: solid
                using (var b = new SolidBrush(Theme.Light ? Color.FromArgb(a, 246, 246, 249) : Color.FromArgb(a, 36, 37, 43))) g.FillPath(b, path);
                if (Theme.Light) using (var pen = new Pen(Color.FromArgb(28, 0, 0, 0))) g.DrawPath(pen, path);
            }
            if (GlassRim.On) GlassRim.Draw(g, edge, Radius * s, 1f, false, null, GlassRim.Soft);
            g.ScaleTransform(s, s);
            PaintContent(g);
        }

        protected static void Say(Graphics g, string text, Font f, Color c, RectangleF r, StringAlignment align = StringAlignment.Center)
        {
            if (string.IsNullOrEmpty(text)) return;
            text = Typography.Safe(text);
            using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            using (var b = new SolidBrush(c))
            {
                format.FormatFlags |= StringFormatFlags.NoWrap;
                g.DrawStringAA(text, Typography.FontFor(f, text), b, r, format);
            }
        }

        protected static void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        // A macOS push button: blue for the default one.
        protected void Push(Graphics g, RectangleF r, string label, int id, bool primary, bool enabled = true)
        {
            bool hot = enabled && hover == id, down = hot && held == id;
            Color fill = primary ? (down ? Color.FromArgb(0, 104, 214) : hot ? Color.FromArgb(38, 146, 255) : Color.FromArgb(enabled ? 255 : 90, Blue))
                : Wash((Theme.Light ? 18 : 30) + (down ? 28 : hot ? 14 : 0));
            Fill(g, r, r.Height / 2, fill);
            Say(g, label, Typography.Text(9.5f, Weight.Medium), primary ? Color.FromArgb(enabled ? 255 : 150, Color.White) : enabled ? Ink : Soft, r);
        }

        // A one-line field; the focused one gets the blue ring and a caret.
        protected static void FieldBox(Graphics g, RectangleF r, string text, string placeholder, bool focused, bool selected)
        {
            Fill(g, r, 8, Wash(focused ? 30 : 18));
            if (focused)
                using (GraphicsPath p = Layered.RoundedRect(r, 8))
                using (var ring = new Pen(Color.FromArgb(170, Blue), 2f)) g.DrawPath(ring, p);
            var inner = new RectangleF(r.X + 9, r.Y, r.Width - 18, r.Height);
            Font f = Typography.Text(9.5f);
            string safe = Typography.Safe(text ?? "");
            float w = safe.Length == 0 ? 0 : g.MeasureString(safe, Typography.FontFor(f, safe), PointF.Empty, StringFormat.GenericTypographic).Width;
            while (w > inner.Width && safe.Length > 1) // keep the end being typed in view
            {
                safe = safe.Substring(1);
                w = g.MeasureString(safe, Typography.FontFor(f, safe), PointF.Empty, StringFormat.GenericTypographic).Width;
            }
            if (safe.Length == 0) Say(g, placeholder, f, Soft, inner, StringAlignment.Near);
            else
            {
                if (selected) Fill(g, new RectangleF(inner.X - 1, r.Y + 6, w + 2, r.Height - 12), 2, Color.FromArgb(90, Blue));
                Say(g, safe, f, Ink, new RectangleF(inner.X, inner.Y, inner.Width + 4, inner.Height), StringAlignment.Near);
            }
            if (focused && !selected)
                using (var pen = new Pen(Blue, 1.2f)) g.DrawLine(pen, inner.X + w + 1, r.Y + 7, inner.X + w + 1, r.Bottom - 7);
        }

        // ---------- open / close ----------

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            WinUtil.Focus(Handle); Activate();
            Redraw();
            driver = new VsyncDriver(this, Step);
            fadeClock = System.Diagnostics.Stopwatch.StartNew();
            driver.Wake();
        }

        void Step()
        {
            if (IsDisposed || fadeClock == null) return;
            double t = Motion.Scale <= 0 ? 1 : Math.Min(1, fadeClock.Elapsed.TotalMilliseconds / (leaving ? FadeMs * 0.8 : FadeMs));
            alpha = Math.Max(0, Math.Min(1, leaving ? 1 - Tokens.EaseOut(t) : Tokens.EaseOut(t)));
            surface.Present(Handle, Left, Top, (byte)Math.Round(255 * alpha));
            if (t < 1) return;
            driver.Sleep();
            fadeClock = null;
            if (!leaving) return;
            DialogResult = accepted ? DialogResult.OK : DialogResult.Cancel;
            if (!Modal) Close(); // shown without a modal loop (the emoji picker)
        }

        protected void Leave0(bool ok)
        {
            if (leaving || driver == null) return;
            accepted = ok; leaving = true;
            fadeClock = System.Diagnostics.Stopwatch.StartNew();
            driver.Wake();
        }

        protected bool Leaving { get { return leaving; } }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!leaving && e.CloseReason == CloseReason.UserClosing && driver != null) { e.Cancel = true; Leave0(false); return; }
            base.OnFormClosing(e);
        }

        // ---------- mouse ----------

        protected virtual int At(PointF p) { return 0; }
        protected virtual void Clicked(int id) { }
        protected virtual void Pressed(int id, PointF p, MouseEventArgs e) { }
        protected virtual void Dragged(int id, PointF p) { }

        protected PointF Logical(Point p) { return new PointF(p.X / s, p.Y / s); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (leaving) return;
            PointF p = Logical(e.Location);
            held = hover = At(p);
            if (held == 0 && e.Button == MouseButtons.Left) { dragging = true; grab = e.Location; }
            Pressed(held, p, e);
            Redraw();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (leaving) return;
            if (dragging) { Location = new Point(Left + e.X - grab.X, Top + e.Y - grab.Y); return; }
            if (held != 0 && e.Button == MouseButtons.Left) Dragged(held, Logical(e.Location));
            int h = At(Logical(e.Location));
            if (h != hover) { hover = h; Redraw(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != 0 && !leaving) { hover = 0; Redraw(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int was = held;
            held = 0; dragging = false;
            if (leaving || e.Button != MouseButtons.Left) return;
            if (was != 0 && At(Logical(e.Location)) == was) Clicked(was);
            if (!IsDisposed) Redraw();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (driver != null) { driver.Dispose(); driver = null; }
                if (surface != null) { surface.Dispose(); surface = null; }
            }
            base.Dispose(disposing);
        }
    }
}
