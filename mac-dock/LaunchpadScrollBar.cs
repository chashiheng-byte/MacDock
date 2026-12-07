// The Launchpad grid's macOS-style overlay scroll bar (Applications panel and Classic; Full screen has page dots):
// hidden at rest, shown while scrolling or under the pointer, widens on hover, draggable, a click on the track pages.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class MissionControl
    {
        const double BarHold = 0.9; // seconds the thumb stays after the last scroll
        double barAlpha, barGrow, barUsed = -10, barLastValue;
        bool barOver, barDragging;
        int barGrabY;
        double barGrabValue;

        bool HasBar { get { return !fullStyle && page == Page.Apps && maxScroll > 1; } }

        Rectangle BarTrack { get { Rectangle c = PanelClip; int w = Math.Max(14, Px(18)); return new Rectangle(c.Right - w - 1, c.Top + Px(6), w, c.Height - Px(28)); } }

        // The thumb for a scroll position; past an end it shortens, as on macOS.
        void BarThumb(double value, out int top, out int length)
        {
            Rectangle t = BarTrack;
            double view = PanelClip.Height, over = Math.Max(0, Math.Max(-value, value - maxScroll));
            int full = Math.Min(t.Height, Math.Max(Px(36), (int)(t.Height * view / (view + maxScroll))));
            length = Math.Max(Math.Min(full, Px(18)), full - (int)over);
            top = t.Top + (int)Math.Round((t.Height - length) * Math.Max(0, Math.Min(1, value / maxScroll)));
        }

        void DrawScrollThumb(Graphics g, int offset)
        {
            if (!HasBar || barAlpha < 0.01) return;
            Rectangle t = BarTrack;
            int top, length;
            BarThumb(offset, out top, out length);
            float w = (float)(Math.Max(5, Px(7)) + Math.Max(3, Px(4)) * barGrow), x = t.Right - Math.Max(3, Px(4)) - w;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (barGrow > 0.01) // the track shows under the pointer
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(x - 2, t.Top - 2, w + 4, t.Height + 4), (w + 4) / 2f))
                using (var b = new SolidBrush(LightPanel
                    ? Color.FromArgb((int)(20 * barAlpha * barGrow), 20, 26, 40)
                    : Color.FromArgb((int)(34 * barAlpha * barGrow), 255, 255, 255)))
                    g.FillPath(b, p);
            using (GraphicsPath p = Layered.RoundedRect(new RectangleF(x, top, w, length), w / 2f))
            using (var b = new SolidBrush(LightPanel
                ? Color.FromArgb((int)((82 + 48 * barGrow) * barAlpha), 40, 46, 62)
                : Color.FromArgb((int)((105 + 45 * barGrow) * barAlpha), 255, 255, 255)))
                g.FillPath(b, p);
            g.SmoothingMode = old;
        }

        // One frame of showing, widening or fading. True while the tick has to keep running.
        bool StepBar(double dt)
        {
            double now = IslandTime.Now;
            if (scroll.Value != barLastValue) { barLastValue = scroll.Value; if (HasBar) barUsed = now; }
            if (!HasBar) { barOver = barDragging = false; barAlpha = barGrow = 0; return false; }
            bool hot = barOver || barDragging, show = hot || now - barUsed < BarHold;
            double a = Ease(barAlpha, show ? 1 : 0, dt * (show ? 24 : 8)), g = Ease(barGrow, hot ? 1 : 0, dt * 18);
            bool changed = a != barAlpha || g != barGrow;
            barAlpha = a; barGrow = g;
            if (changed) dirty = true;
            return changed || (show && !hot);
        }

        static double Ease(double from, double to, double rate)
        {
            double v = from + (to - from) * (1 - Math.Exp(-Math.Min(1, rate)));
            return Math.Abs(to - v) < 0.01 ? to : v;
        }

        bool BarPress(Point p)
        {
            if (!HasBar || !BarTrack.Contains(p)) return false;
            int top, length;
            BarThumb(scroll.Value, out top, out length);
            edgeSpent = 0;
            if (p.Y >= top && p.Y < top + length)
            {
                barDragging = true; barGrabY = p.Y; barGrabValue = ClampScroll(scroll.Value);
                BarScrollTo(barGrabValue); // stops a glide or fling under the pointer
            }
            else
            {
                double step = Math.Max(1, ContentArea.Height - Px(40)); // one page, keeping a sliver of the last one
                Glide(ClampScroll(scrollGoal + (p.Y < top ? -step : step)), 16);
            }
            barUsed = IslandTime.Now;
            Kick();
            return true;
        }

        void BarScrollTo(double value)
        {
            scrollMode = Scrolls.Glide;
            scroll.Snap(value);
            scrollGoal = goalSet = value;
            dirty = true;
        }

        // True when the pointer belongs to the scroll bar, so tiles under it don't react.
        bool BarMove(Point p, MouseButtons buttons)
        {
            if (barDragging)
            {
                if ((buttons & MouseButtons.Left) == 0 || !HasBar) { barDragging = false; Kick(); return false; }
                int top, length;
                BarThumb(barGrabValue, out top, out length);
                int room = BarTrack.Height - length;
                if (room > 0) BarScrollTo(ClampScroll(barGrabValue + (p.Y - barGrabY) * maxScroll / room));
                Kick();
                return true;
            }
            bool over = buttons == MouseButtons.None && HasBar && BarTrack.Contains(p);
            if (over != barOver)
            {
                barOver = over;
                if (!over) barUsed = IslandTime.Now; // lingers a moment, then fades
                Kick();
            }
            if (!over) return false;
            if (hover >= 0 || hoverAction) { hover = -1; hoverAction = false; dirty = true; Kick(); }
            return true;
        }

        bool BarRelease()
        {
            if (!barDragging) return false;
            barDragging = false; barUsed = IslandTime.Now; Kick();
            return true;
        }

        void BarLeave()
        {
            if (!barOver) return;
            barOver = false; barUsed = IslandTime.Now; Kick();
        }
    }
}
