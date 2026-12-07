// The macOS-style hover and press motion of a Launchpad tile: the icon grows a few percent on a spring without
// overshoot, and dips while the button is down; a soft plate marks only the keyboard selection. The name grows with
// the icon, as pixels of the grid cache. Nothing is laid out again.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class MissionControl
    {
        sealed class Lift
        {
            public Spring Hover = new Spring(0), Press = new Spring(0);
            public bool Chosen; // picked with the keyboard: only then is there a plate
            public Bitmap Art;  // the icon drawn once at its grown size; every frame of the motion resamples this
        }

        const float HoverGrow = 0.035f, PressShrink = 0.11f; // growth per side, and the dip, as shares of the icon
        readonly Dictionary<Tile, Lift> lifts = new Dictionary<Tile, Lift>();
        Tile pressedTile;
        float paintScale = 1;                                 // PaintTile scales the icon by this
        Lift paintLift;                                       // the tile PaintTile is drawing, while it is scaled
        int cacheShift;                                       // grid cache row = screen row + this
        bool lifting;                                         // something moved on the last step

        // The "Hover animation" switch; Windows' "Animation effects" off also keeps the plain highlight.
        public static bool HoverSetting { get { return SetCfg.GetBool("launchpad-hover", true); } }
        bool HoverMotion { get { return page == Page.Apps && !Motion.Reduced && HoverSetting; } }

        // One refresh of every lifting or settling tile. True while any of them is still moving.
        bool StepHover(double dt)
        {
            if (!HoverMotion) { if (lifts.Count > 0) { foreach (Lift gone in lifts.Values) DropArt(gone); lifts.Clear(); dirty = true; } return false; }
            if (panning || dragSource != null) pressedTile = null;
            Tile over = hover >= 0 && hover < tiles.Count ? tiles[hover] : null;
            Tile chosen = selected >= 0 && selected < tiles.Count ? tiles[selected] : null;
            if (dragSource != null || closing) over = chosen = null;
            if (over != null && !lifts.ContainsKey(over)) lifts[over] = new Lift();
            if (chosen != null && !lifts.ContainsKey(chosen)) lifts[chosen] = new Lift();
            if (lifts.Count == 0) return lifting = false;

            // The first step after resting would carry the whole idle gap and jump: it counts as one short frame.
            double step = Math.Min(dt, lifting ? 0.034 : 0.008);
            bool moving = false;
            foreach (KeyValuePair<Tile, Lift> pair in lifts.ToList())
            {
                Tile t = pair.Key;
                Lift l = pair.Value;
                if (!tiles.Contains(t)) { DropArt(l); lifts.Remove(t); continue; }
                double up = t == over || t == chosen ? 1 : 0, down = t == pressedTile ? 1 : 0;
                if (l.Chosen != (t == chosen)) { l.Chosen = t == chosen; dirty = true; }
                bool a = StepSpring(ref l.Hover, up, 20, 1.0, step), b = StepSpring(ref l.Press, down, 40, 0.9, step);
                if (a || b) { moving = true; dirty = true; }
                else if (up == 0 && down == 0) { DropArt(l); lifts.Remove(t); dirty = true; } // back in the cached grid
            }
            return lifting = moving;
        }

        static bool StepSpring(ref Spring s, double goal, double omega, double damping, double dt)
        {
            if (s.Value == goal && s.Velocity == 0) return false;
            s.Step(goal, omega, damping, dt);
            if (s.IsSettled(goal, 0.01)) s.Snap(goal); // at rest the icon lands on whole pixels
            return true;
        }

        static void DropArt(Lift l) { if (l.Art != null) { l.Art.Dispose(); l.Art = null; } }

        // Where the name sits inside a tile (under the icon in the grid, beside it in List view).
        Rectangle LabelRect(Rectangle cell, Rectangle icon)
        {
            if (ListView) { int x = icon.Right + 3; return Rectangle.FromLTRB(x, cell.Top, Math.Max(x + 1, cell.Right - Px(230)), cell.Bottom); }
            int top = icon.Bottom + 3;
            return Rectangle.FromLTRB(cell.Left, top, cell.Right, Math.Min(cell.Bottom, top + (panelStyle ? Px(28) : 32)));
        }

        // GDI+'s high quality filters snap a scaled image to whole pixels, so an icon drawn straight from its source
        // shakes by a pixel as it grows. It is drawn once at the grown size instead, and that copy is moved with plain
        // bicubic, which keeps sub-pixel positions. The name is never drawn again: its pixels come out of the grid
        // cache and grow with the icon, so at scale 1 it is exactly the resting name and nothing re-lays out or jumps.
        void DrawScaledTile(Graphics g, Tile t, Rectangle cell, Rectangle icon)
        {
            const int pad = 3; // room for the rim, and a clear edge for the filter
            float full = 1 + 2f * (float)Math.Max(1, Math.Round(icon.Width * HoverGrow)) / icon.Width;
            Rectangle box = Rectangle.Inflate(icon, pad, pad);
            if (paintLift.Art == null)
            {
                paintLift.Art = new Bitmap((int)Math.Ceiling(box.Width * full), (int)Math.Ceiling(box.Height * full), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                Lift lift = paintLift;
                float scale = paintScale;
                bool only = iconOnly;
                paintLift = null; paintScale = 1; iconOnly = true; // PaintTile draws just the icon, plain
                using (Graphics a = Graphics.FromImage(lift.Art))
                using (StringFormat format = Typography.Format(StringAlignment.Center))
                using (var white = new SolidBrush(Color.White))
                {
                    a.SmoothingMode = SmoothingMode.AntiAlias;
                    a.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    a.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    a.ScaleTransform(full, full); a.TranslateTransform(-box.Left, -box.Top);
                    PaintTile(a, t, cell, icon, format, white, white);
                }
                paintLift = lift; paintScale = scale; iconOnly = only;
            }
            bool named = iconOnly; // the name comes from the cache
            Rectangle label = named ? LabelRect(cell, icon) : Rectangle.Empty;
            // Grown about the middle of what grows.
            float cx = icon.Left + icon.Width / 2f;
            float cy = named && !ListView ? (box.Top + label.Bottom) / 2f : icon.Top + icon.Height / 2f;
            bool rest = Math.Abs(paintScale - 1) < 0.0005f;
            float s = paintScale / full;
            var to = new RectangleF(cx + (box.Left - cx) * paintScale, cy + (box.Top - cy) * paintScale, paintLift.Art.Width * s, paintLift.Art.Height * s);
            if (Math.Abs(s - 1) < 0.0005f) to = new RectangleF((float)Math.Round(to.X), (float)Math.Round(to.Y), paintLift.Art.Width, paintLift.Art.Height); // fully grown: 1:1, sharp
            GraphicsState state = g.Save();
            g.InterpolationMode = InterpolationMode.Bicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(paintLift.Art, to);
            if (named && gridCache != null && label.Width > 0 && label.Height > 0)
            {
                Rectangle src = new Rectangle(label.X, label.Y + cacheShift, label.Width, label.Height);
                if (src.Top >= 0 && src.Bottom <= gridCache.Height && src.Left >= 0 && src.Right <= gridCache.Width)
                {
                    var at = new RectangleF(cx + (label.Left - cx) * paintScale, cy + (label.Top - cy) * paintScale, label.Width * paintScale, label.Height * paintScale);
                    if (rest) at = new RectangleF((float)Math.Round(at.X), (float)Math.Round(at.Y), label.Width, label.Height);
                    g.SetClip(Rectangle.Inflate(cell, 0, 0), CombineMode.Intersect);
                    g.DrawImage(gridCache, at, src, GraphicsUnit.Pixel);
                }
            }
            g.Restore(state);
        }
        float LiftScale(Lift l, Rectangle icon)
        {
            if (icon.Width <= 0) return 1;
            double grow = 2.0 * Math.Max(1, Math.Round(icon.Width * HoverGrow)) / icon.Width;
            return (float)(1 + l.Hover.Value * grow - l.Press.Value * PressShrink);
        }

        // The soft plate behind a hovered or keyboard-selected icon (the whole row in List view).
        void DrawLiftPlate(Graphics g, Lift l, Rectangle cell, Rectangle icon)
        {
            double a = Math.Max(0, Math.Min(1, l.Hover.Value));
            if (a <= 0.004) return;
            if (ListView)
            {
                using (GraphicsPath p = Layered.RoundedRect(Rectangle.Inflate(cell, 0, -2), panelStyle ? Px(12) : 16))
                using (var fill = new SolidBrush(LightPanel
                    ? Color.FromArgb((int)((l.Chosen ? 26 : 16) * a), 10, 132, 255)
                    : Color.FromArgb((int)((l.Chosen ? 34 : 20) * a), 255, 255, 255)))
                    g.FillPath(fill, p);
                return;
            }
            if (panelStyle)
            {
                Rectangle card = Rectangle.Inflate(cell, -Px(4), -Px(2));
                using (GraphicsPath p = Layered.RoundedRect(card, Px(16)))
                {
                    Color fillC = LightPanel
                        ? Color.FromArgb((int)((l.Chosen ? 30 : 18) * a), 10, 132, 255)
                        : Color.FromArgb((int)((l.Chosen ? 34 : 20) * a), 255, 255, 255);
                    using (var fill = new SolidBrush(fillC)) g.FillPath(fill, p);
                    if (l.Chosen)
                    {
                        using (var rim = new Pen(Color.FromArgb((int)(110 * a), 10, 132, 255), 1.2f))
                            g.DrawPath(rim, p);
                    }
                }
                return;
            }
            if (!l.Chosen) return;
            int pad = Math.Max(4, icon.Width / 11);
            for (int ring = 3; ring >= 0; ring--)
            {
                Rectangle r = Rectangle.Inflate(icon, pad + ring * 2, pad + ring * 2);
                r.Intersect(Rectangle.Inflate(cell, -1, -1));
                using (GraphicsPath p = Layered.RoundedRect(r, r.Width * 0.24f))
                using (var fill = new SolidBrush(Color.FromArgb((int)((ring == 0 ? 30 : 7) * a), 255, 255, 255)))
                    g.FillPath(fill, p);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            BarLeave();
            if (hover < 0 || tileMenu != null) return;
            hover = -1; hoverAction = false; dirty = true; Kick();
        }
    }
}
