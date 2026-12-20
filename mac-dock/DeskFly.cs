// Widgets coming together into a stack and leaving it, as the Island's cards move: the Island's page spring and its
// depth (a card one place back is drawn smaller). The cards fly on the compositor, each on its own glass; the real
// windows are drawn beforehand and handed over by show and hide only (DeskGlide.Hold).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Windows.UI.Composition;

namespace MacDock
{
    sealed class FlyCard
    {
        public Bitmap Picture;       // owned: disposed once uploaded
        public Rectangle From, To;
        public float FromScale = 1, MidScale = 1, ToScale = 1, FromOpacity = 1, ToOpacity = 1;
    }

    static class DeskFly
    {
        const double Seconds = 0.55, DepthDamping = 0.86;
        const float Back = 0.92f;    // one place back in the stack (the Island's depth)
        public const float Depth = Back;
        const int Pad = 60;

        // "takeOver" runs as the cards appear (hide or change the windows they stand for); "arrive" are revealed at the end.
        // False when there is no graphics card to do it: the caller then just changes the windows.
        public static bool Run(Control owner, List<FlyCard> cards, float radius, IntPtr above, Action takeOver, IList<Control> arrive)
        {
            FanGpu gpu = null;
            try
            {
                if (Motion.Reduced || cards == null || cards.Count == 0) return false;
                gpu = FanGpu.Take();
                if (gpu == null) return false;
                Play(gpu, cards, radius, above);
            }
            catch (Exception e) { FanGpu.Fail(e); if (gpu != null) gpu.Release(); return false; }
            finally
            {
                if (cards != null)
                    foreach (FlyCard c in cards)
                        if (c != null && c.Picture != null) { c.Picture.Dispose(); c.Picture = null; }
            }
            FanGpu g = gpu;
            Later(DeskGlide.Lead, () => { DeskGlide.Settle(); g.Seen(true); takeOver(); });
            Later(DeskGlide.Lead * 4 + (int)(Seconds * 1000), () =>
            {
                DeskGlide.Settle();
                foreach (Control w in arrive) DeskGlide.Hold(w, false);
                g.Seen(false);
                Later(50, g.Release);
            });
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Play(FanGpu gpu, List<FlyCard> cards, float radius, IntPtr above)
        {
            Rectangle all = cards[0].From;
            foreach (FlyCard k in cards) all = Rectangle.Union(all, Rectangle.Union(k.From, k.To));
            all.Inflate(Pad, Pad);
            Compositor c = gpu.Compositor;
            // the Island's page spring, sampled once for every card
            const int Samples = 90;
            var way = new float[Samples + 1];
            var spring = new Spring(0);
            for (int s = 1; s <= Samples; s++) { spring.Step(1, IslandTheme.PageSpring * 0.75, DepthDamping, Seconds / Samples); way[s] = (float)spring.Value; }
            way[Samples] = 1;
            var linear = c.CreateLinearEasingFunction();
            foreach (FlyCard k in cards) // first is lowest
            {
                ContainerVisual holder = c.CreateContainerVisual();
                holder.Size = new Vector2(k.From.Width, k.From.Height);
                holder.CenterPoint = new Vector3(k.From.Width / 2f, k.From.Height / 2f, 0);
                CompositionRoundedRectangleGeometry shape = c.CreateRoundedRectangleGeometry();
                shape.Size = holder.Size; shape.CornerRadius = new Vector2(radius, radius);
                holder.Clip = c.CreateGeometricClip(shape);
                if (LiveBlur.On) { SpriteVisual blur = c.CreateSpriteVisual(); blur.Size = holder.Size; blur.Brush = gpu.Backdrop(); holder.Children.InsertAtTop(blur); }
                SpriteVisual face = c.CreateSpriteVisual(); face.Size = holder.Size; face.Brush = gpu.Upload(k.Picture); holder.Children.InsertAtTop(face);
                var at = c.CreateVector3KeyFrameAnimation();
                var size = c.CreateVector3KeyFrameAnimation();
                var fade = c.CreateScalarKeyFrameAnimation();
                for (int s = 0; s <= Samples; s++)
                {
                    float t = s / (float)Samples, p = way[s], q = Math.Max(0, Math.Min(1, p));
                    var o = new Vector3(k.From.X + (k.To.X - k.From.X) * p - all.X, k.From.Y + (k.To.Y - k.From.Y) * p - all.Y, 0);
                    // from, dipping through the middle scale half way, to
                    float u = (float)Math.Sin(Math.PI * q), z = k.FromScale + (k.ToScale - k.FromScale) * p + (k.MidScale - (k.FromScale + k.ToScale) / 2) * u;
                    float seen = k.FromOpacity + (k.ToOpacity - k.FromOpacity) * q;
                    if (s == 0) { holder.Offset = o; holder.Scale = new Vector3(z, z, 1); holder.Opacity = seen; }
                    at.InsertKeyFrame(t, o, linear); size.InsertKeyFrame(t, new Vector3(z, z, 1), linear); fade.InsertKeyFrame(t, seen, linear);
                }
                at.Duration = size.Duration = fade.Duration = TimeSpan.FromSeconds(Seconds);
                at.DelayTime = size.DelayTime = fade.DelayTime = TimeSpan.FromMilliseconds(DeskGlide.Lead * 2); // the swap timer may run a tick late: nothing moves unseen
                gpu.Root.Children.InsertAtTop(holder);
                holder.StartAnimation("Offset", at); holder.StartAnimation("Scale", size); holder.StartAnimation("Opacity", fade);
            }
            gpu.Show(all, false); // drawn, not seen
        }

        static void Later(int ms, Action work)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (o, e) => { t.Dispose(); try { work(); } catch (Exception ex) { Program.Log("Widget stack motion: " + ex); } };
            t.Start();
        }
    }
}
