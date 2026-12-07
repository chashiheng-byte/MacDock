// Island quick toggles: Wi-Fi, Bluetooth, Night Light and volume in a strip under the hovered island's header.
// Uses the same calls as Control Center. Setting (dock.txt): island-toggles.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading.Tasks;

namespace MacDock
{
    sealed partial class IslandForm
    {
        static bool TogglesOn { get { return SetCfg.GetBool("island-toggles", true); } }
        static int ToggleH { get { return TogglesOn ? (int)(34 * Ds) + IslandTheme.CardInset : 0; } }

        // null: not read yet, or Windows exposes no such switch. Order: Wi-Fi, Bluetooth, Night Light.
        readonly bool?[] togState = new bool?[3];
        readonly Spring[] togAnim = { new Spring(0), new Spring(0), new Spring(0) };
        volatile bool togReading;
        DateTime togRead = DateTime.MinValue, togHold = DateTime.MinValue;
        Rectangle togSlider;
        bool togDrag;
        float togVolume;
        bool togMuted;
        int togAudioTick = Environment.TickCount - 10000;

        void TogglesRefresh()
        {
            if (togReading || (DateTime.Now - togRead).TotalSeconds < 3 || DateTime.Now < togHold) return;
            togReading = true;
            Task.Run(() =>
            {
                var s = new bool?[3];
                try { s[0] = DeviceFeed.RadioOn("WiFi"); s[1] = DeviceFeed.RadioOn("Bluetooth"); s[2] = NightLight.IsOn(); } catch { }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (DateTime.Now >= togHold) Array.Copy(s, togState, 3);
                        togRead = DateTime.Now; togReading = false; Wake();
                    });
                }
                catch { togReading = false; }
            });
        }

        void ToggleFlip(int i)
        {
            if (togState[i] == null) return;
            bool want = !togState[i].Value;
            togState[i] = want;
            togHold = DateTime.Now.AddSeconds(4); // don't overwrite the new state before Windows catches up
            Task.Run(() =>
            {
                try
                {
                    if (i == 2) NightLight.Set(want);
                    else DeviceFeed.SetRadio(i == 0 ? "WiFi" : "Bluetooth", want);
                }
                catch (Exception e) { Program.Log(e); }
                togRead = DateTime.MinValue;
            });
            Wake();
        }

        bool StepToggles(double dt)
        {
            bool busy = false;
            for (int i = 0; i < 3; i++)
            {
                double to = togState[i] == true ? 1 : 0;
                if (togAnim[i].IsSettled(to, 0.004)) togAnim[i].Snap(to);
                else { togAnim[i].Step(to, 20, 0.8, dt); busy = true; }
            }
            return busy;
        }

        bool ToggleMouseDown(MouseEventArgs e)
        {
            if (!TogglesOn || !togSlider.Contains(e.Location)) return false;
            togDrag = true;
            ToggleSlide(e.X);
            Wake();
            return true;
        }

        bool ToggleMouseMove(MouseEventArgs e)
        {
            if (!togDrag) return false;
            if (e.Button != MouseButtons.Left) { togDrag = false; return false; }
            return true; // Step() follows the pointer once per frame
        }

        bool ToggleMouseUp()
        {
            if (!togDrag) return false;
            togDrag = false;
            Wake();
            return true;
        }

        void ToggleSlide(int x)
        {
            if (togSlider.IsEmpty) return;
            float h = togSlider.Height;
            float v = Math.Max(0, Math.Min(1, (x - togSlider.Left - h / 2f) / Math.Max(1, togSlider.Width - h)));
            lastHover = DateTime.Now;
            if (v == togVolume && !togMuted) return;
            Audio.SetLatest(v);
            togVolume = v;
            togMuted = false;
            dragDirty = true;
        }

        void DrawToggles(Graphics g, RectangleF pill, float y, int alpha)
        {
            TogglesRefresh();
            panelLayout = pill; togY = y; togBand = new RectangleF(pill.Left, pill.Top + y, pill.Width, ToggleH);
            float d = 34 * Ds, gap = 8 * Ds, x = pill.Left + IslandTheme.CardInset, top = pill.Top + y;
            string[] glyph = { "wifi", "bluetooth", "warm" };
            for (int i = 0; i < 3; i++)
            {
                var r = new RectangleF(x + i * (d + gap), top, d, d);
                float k = (float)Math.Max(0, Math.Min(1, togAnim[i].Value));
                bool unavailable = togState[i] == null;
                Color off = Color.FromArgb(unavailable ? 18 : 28, 255, 255, 255), on = CcGlyphs.Accent(glyph[i]);
                Color fill = Color.FromArgb((int)(off.A + (245 - off.A) * k), (int)(255 + (on.R - 255) * k), (int)(255 + (on.G - 255) * k), (int)(255 + (on.B - 255) * k));
                using (var b = new SolidBrush(A(fill, alpha))) g.FillEllipse(b, r);
                using (var rimBrush = new LinearGradientBrush(r, A(Color.FromArgb((int)(unavailable ? 24 : 44 + 30 * k), 255, 255, 255), alpha), A(Color.FromArgb(12, 255, 255, 255), alpha), LinearGradientMode.Vertical))
                using (var rim = new Pen(rimBrush, 1f))
                    g.DrawEllipse(rim, RectangleF.Inflate(r, -0.5f, -0.5f));
                // the glyph pops a little while the state changes
                float pop = 1f + 0.14f * (float)Math.Sin(Math.PI * k);
                int iconAlpha = unavailable ? alpha * 115 / 255 : alpha * (int)(218 + 37 * k) / 255;
                IslandSharp.Cc(g, glyph[i], r.X + d / 2f, r.Y + d / 2f, 0.76f * Ds * pop, A(Color.White, iconAlpha));
                int index = i;
                hits.Add(new Hit { Rect = Rectangle.Round(r), Click = () => ToggleFlip(index) });
            }

            if (!togDrag && !Audio.Writing && unchecked(Environment.TickCount - togAudioTick) >= 200)
            {
                togAudioTick = Environment.TickCount;
                try { togVolume = Audio.Volume; togMuted = Audio.Muted; } catch { }
            }
            float sx = x + 3 * (d + gap) + 4 * Ds;
            var s = new RectangleF(sx, top, pill.Right - IslandTheme.CardInset - sx, d);
            // Unified glass capsule housing the speaker toggle and compact volume slider.
            using (var cap = Continuous(s, d / 2f))
            using (var capFill = new SolidBrush(A(Color.FromArgb(22, 255, 255, 255), alpha)))
            using (var rimBrush = new LinearGradientBrush(s, A(Color.FromArgb(40, 255, 255, 255), alpha), A(Color.FromArgb(12, 255, 255, 255), alpha), LinearGradientMode.Vertical))
            using (var capRim = new Pen(rimBrush, 1f))
            {
                g.FillPath(capFill, cap);
                g.DrawPath(capRim, cap);
            }
            var mute = new Rectangle((int)s.X, (int)s.Y, (int)d, (int)d);
            hits.Add(new Hit { Rect = mute, Click = () => { try { bool m = !Audio.Muted; Audio.Muted = m; togMuted = m; togAudioTick = Environment.TickCount; dragDirty = true; Wake(); } catch { } } });
            togSlider = new Rectangle((int)(s.X + d - 2 * Ds), (int)s.Y, (int)(s.Width - d + 2 * Ds), (int)d);
            float level = togMuted ? 0 : Math.Max(0, Math.Min(1, togVolume));
            float trackPadL = 8 * Ds, trackPadR = 13 * Ds;
            var line = new RectangleF(togSlider.Left + trackPadL, s.Y + d / 2f - 2.5f * Ds, Math.Max(20f, togSlider.Width - trackPadL - trackPadR), 5f * Ds);
            Color rest = A(Color.FromArgb(44, 255, 255, 255), alpha), white = A(Color.White, alpha);
            using (var path = Layered.RoundedRect(line, line.Height / 2f))
            using (var b = new SolidBrush(rest)) g.FillPath(b, path);
            if (level > 0)
                using (var path = Layered.RoundedRect(new RectangleF(line.X, line.Y, Math.Max(line.Height, line.Width * level), line.Height), line.Height / 2f))
                using (var b = new SolidBrush(white)) g.FillPath(b, path);
            if (alpha >= 128) SliderKnob.Draw(g, line, level, togDrag, Ds, white, rest, "toggles", () => { dragDirty = true; Wake(); }, 0.66f);
            string speaker = togMuted || togVolume <= 0.001f ? "mute" : togVolume < 0.34f ? "speakerwave1" : togVolume < 0.67f ? "speakerwave2" : "speakerwave";
            IslandSharp.Cc(g, speaker, s.X + d / 2f + 1f * Ds, s.Y + d / 2f, 0.74f * Ds, A(Color.White, alpha * 238 / 255));
        }
    }
}
