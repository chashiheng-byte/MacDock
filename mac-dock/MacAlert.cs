// A macOS-style alert: a rounded glass sheet with the app's icon, a bold title, secondary text and pill buttons.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MacAlert : Form
    {
        const int Wide = 340, Pad = 20, IconSize = 64, ButtonHeight = 32, Gap = 8, Radius = 24; // logical pixels

        readonly string title, message;
        readonly string[] buttons;
        readonly int primary, red; // the blue default button (Return) and a red-text button; -1 for none
        readonly Bitmap icon;
        readonly Rectangle[] rects;
        Surface surface;
        Bitmap backdrop;
        float scale = 1;
        int hover = -1, pressed = -1, focus = -1;
        DateTime shownAt = DateTime.MaxValue;
        RectangleF titleRect, messageRect, iconRect;

        public string Answer { get; private set; }

        // buttons: in reading order, the way out (Cancel, Close, OK) last; it answers Esc.
        public MacAlert(string title, string message, Bitmap icon, string[] buttons, int primary, int red)
        {
            this.title = AppLanguage.Text(Typography.Safe(title)); this.message = AppLanguage.Text(Typography.Safe(message));
            this.icon = icon; this.buttons = buttons; this.primary = primary; this.red = red;
            rects = new Rectangle[buttons.Length];
            Answer = buttons[buttons.Length - 1];
            Text = this.title; // for screen readers and the window list
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; KeyPreview = true;
            StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
            Screen screen = Screen.FromPoint(Cursor.Position);
            scale = Dpi.Of(screen);
            Size size = Arrange();
            var px = new Size((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale));
            Rectangle area = screen.WorkingArea;
            Bounds = new Rectangle(area.Left + (area.Width - px.Width) / 2, area.Top + Math.Max(0, (area.Height - px.Height) * 2 / 5), px.Width, px.Height);
            if (Environment.GetEnvironmentVariable("MACDOCK_ALERT_OFFSCREEN") == "1") Location = new Point(-30000, -30000); // tests never cover the screen
        }

        Font TitleFont { get { return Typography.FontFor(Typography.Text(10.5f, Weight.Semibold), title); } }
        Font BodyFont { get { return Typography.FontFor(Typography.Text(9f), message); } }

        static StringFormat Centered()
        {
            return new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };
        }

        // Places everything in logical pixels and returns the sheet's size.
        Size Arrange()
        {
            float width = Wide - 2 * Pad, titleHeight, messageHeight;
            using (var probe = new Bitmap(1, 1))
            {
                probe.SetResolution(96, 96);
                using (Graphics g = Graphics.FromImage(probe))
                using (StringFormat f = Centered())
                {
                    Typography.Prepare(g);
                    titleHeight = (float)Math.Ceiling(g.MeasureString(title, TitleFont, (int)width, f).Height);
                    messageHeight = (float)Math.Ceiling(g.MeasureString(message, BodyFont, (int)width, f).Height);
                }
            }
            float y = Pad;
            iconRect = new RectangleF((Wide - IconSize) / 2f, y, IconSize, IconSize); y += IconSize + 12;
            titleRect = new RectangleF(Pad, y, width, titleHeight); y += titleHeight + 8;
            messageRect = new RectangleF(Pad, y, width, messageHeight + 2); y += messageHeight + 18;
            int inner = Wide - 2 * 16;
            if (buttons.Length == 2)
            {
                // Side by side as on macOS: the way out on the left.
                int half = (inner - Gap) / 2;
                rects[1] = new Rectangle(16, (int)y, half, ButtonHeight);
                rects[0] = new Rectangle(16 + half + Gap, (int)y, inner - half - Gap, ButtonHeight);
                y += ButtonHeight;
            }
            else
            {
                for (int i = 0; i < buttons.Length; i++) { rects[i] = new Rectangle(16, (int)y, inner, ButtonHeight); y += ButtonHeight + Gap; }
                y -= Gap;
            }
            return new Size(Wide, (int)Math.Ceiling(y + 16));
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80; return cp; } // layered, tool window
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Capture0();
            Redraw();
        }

        // The blurred picture of what is behind the sheet (taken before it appears).
        void Capture0()
        {
            try
            {
                Rectangle cap = Rectangle.Intersect(Rectangle.Inflate(Bounds, 64, 64), SystemInformation.VirtualScreen);
                using (var shot = new Bitmap(cap.Width, cap.Height, PixelFormat.Format32bppPArgb))
                {
                    using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(cap.Location, Point.Empty, cap.Size);
                    using (Bitmap big = GlassPanel.BlurBitmap(shot, 20))
                    {
                        backdrop = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(backdrop))
                            g.DrawImage(big, new Rectangle(0, 0, Width, Height), new Rectangle(Left - cap.Left, Top - cap.Top, Width, Height), GraphicsUnit.Pixel);
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            if (surface == null) { surface = new Surface(Width, Height); surface.Bitmap.SetResolution(96, 96); }
            using (Graphics g = surface.Begin()) Paint0(g);
            surface.Present(Handle, Left, Top);
        }

        void Paint0(Graphics g)
        {
            bool light = Theme.Light;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            Typography.Prepare(g);
            var edge = new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f);
            float radius = Radius * scale;
            using (GraphicsPath path = Layered.RoundedRect(edge, radius))
            {
                if (backdrop != null) using (var tex = new TextureBrush(backdrop, WrapMode.Clamp)) g.FillPath(tex, path);
                Color tint = light ? Color.FromArgb(backdrop != null ? 218 : 255, 246, 246, 249) : Color.FromArgb(backdrop != null ? 214 : 255, 36, 37, 43);
                using (var b = new SolidBrush(tint)) g.FillPath(b, path);
                if (light) using (var pen = new Pen(Color.FromArgb(28, 0, 0, 0))) g.DrawPath(pen, path);
            }
            if (GlassRim.On) GlassRim.Draw(g, edge, radius, 1f, false, null, GlassRim.Soft);

            g.ScaleTransform(scale, scale);
            Color text = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(242, 242, 246);
            Color muted = light ? Color.FromArgb(190, 40, 40, 46) : Color.FromArgb(190, 235, 235, 245);
            if (icon != null) g.DrawImage(icon, iconRect);
            using (StringFormat f = Centered())
            {
                using (var b = new SolidBrush(text)) g.DrawStringAA(title, TitleFont, b, titleRect, f);
                using (var b = new SolidBrush(muted)) g.DrawStringAA(message, BodyFont, b, messageRect, f);
                f.LineAlignment = StringAlignment.Center;
                for (int i = 0; i < buttons.Length; i++)
                {
                    bool blue = i == primary;
                    int lift = i == pressed && i == hover ? 2 : i == hover ? 1 : 0;
                    Color fill = blue ? (lift == 2 ? Color.FromArgb(0, 104, 214) : lift == 1 ? Color.FromArgb(38, 146, 255) : Color.FromArgb(10, 132, 255))
                        : Color.FromArgb((light ? 18 : 30) + lift * 14, light ? Color.Black : Color.White);
                    Color label = blue ? Color.White : i == red ? (light ? Color.FromArgb(215, 0, 21) : Color.FromArgb(255, 105, 97)) : text;
                    using (GraphicsPath pill = Layered.RoundedRect(rects[i], ButtonHeight / 2f))
                    {
                        using (var b = new SolidBrush(fill)) g.FillPath(b, pill);
                        if (i == focus) using (var ring = new Pen(Color.FromArgb(150, 10, 132, 255), 3f)) g.DrawPath(ring, pill);
                    }
                    using (var b = new SolidBrush(label))
                        g.DrawStringAA(buttons[i], Typography.Text(9.5f, Weight.Medium), b, new RectangleF(rects[i].X, rects[i].Y + 1.5f, rects[i].Width, rects[i].Height), f);
                }
            }
        }

        int At(Point p)
        {
            var logical = new Point((int)(p.X / scale), (int)(p.Y / scale));
            return Array.FindIndex(rects, r => r.Contains(logical));
        }

        void Pick(int i) { Answer = buttons[i]; Close(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = At(e.Location);
            if (h != hover) { hover = h; Redraw(); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Redraw(); } }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { pressed = hover = At(e.Location); Redraw(); }
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = At(e.Location), was = pressed;
            pressed = -1;
            if (hit >= 0 && hit == was) Pick(hit); else Redraw();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            bool repeat = ((long)msg.LParam & 0x40000000) != 0;
            if (key == Keys.Escape) { Pick(buttons.Length - 1); return true; }
            if (key == Keys.Tab || key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down)
            {
                int step = key == Keys.Left || key == Keys.Up || (keyData & Keys.Shift) != 0 ? -1 : 1;
                focus = (focus < 0 ? (step > 0 ? 0 : buttons.Length - 1) : (focus + step + buttons.Length) % buttons.Length);
                Redraw();
                return true;
            }
            if (key == Keys.Return || key == Keys.Space)
            {
                // Never from a held or leftover key press: a fresh one, a moment after the sheet appeared.
                int target = focus >= 0 ? focus : key == Keys.Return ? primary : -1;
                if (!repeat && target >= 0 && (DateTime.UtcNow - shownAt).TotalMilliseconds > 500) Pick(target);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            shownAt = DateTime.UtcNow;
            WinUtil.Focus(Handle); Activate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (surface != null) { surface.Dispose(); surface = null; }
                if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            }
            base.Dispose(disposing);
        }

        // For off-screen checks: the sheet drawn over a plain backdrop, without showing a window.
        internal Bitmap Snapshot()
        {
            var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            bmp.SetResolution(96, 96);
            using (Graphics g = Graphics.FromImage(bmp)) Paint0(g);
            return bmp;
        }
    }
}
