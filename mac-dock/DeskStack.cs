// Widget stacks: drag a widget onto another of the same size and they share the slot. Scroll (wheel or two fingers)
// to page through them iOS style, dots on the right show while it moves, Smart Stack picks one for the time of day. Motion
// uses the Island stack's page spring (IslandTheme.cs). Settings (dock.txt): desktop-widget-stacks, -smartstack.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    static partial class DeskWidgets
    {
        public static bool StacksOn { get { return SetCfg.GetBool("desktop-widget-stacks", true); } }
        public static bool SmartOn { get { return SetCfg.GetBool("desktop-widget-smartstack", true); } }

        static DeskItem Copy(DeskItem c) { return new DeskItem { Id = c.Id, Type = c.Type, Size = c.Size, Screen = c.Screen, Monitor = c.Monitor, X = c.X, Y = c.Y, Data = c.Data }; }

        // The widget under a dropped one that it may join: same size, and the centres close together.
        public static DeskWindow Under(DeskWindow w)
        {
            var c = new Point(w.Left + w.Width / 2, w.Top + w.Height / 2);
            return windows.Find(o => o != w && o.Item.Size == w.Item.Size && Rectangle.Inflate(o.Bounds, -o.Width / 4, -o.Height / 4).Contains(c));
        }

        public static bool TryStack(DeskWindow dropped)
        {
            try { return Merge(dropped); }
            catch (Exception e) { Program.Log("Widget stack: " + e); return false; }
        }

        static bool Merge(DeskWindow dropped)
        {
            if (!StacksOn) return false;
            DeskWindow host = Under(dropped);
            if (host == null) return false;
            Stack(host, dropped);
            return true;
        }

        static void Stack(DeskWindow host, DeskWindow dropped)
        {
            DeskItem h = host.Item, d = dropped.Item;
            // how the two look now: they slide into each other, the one underneath stepping back
            var under = new FlyCard { Picture = new Bitmap(host.Picture), From = host.Bounds, To = host.Bounds, ToScale = DeskFly.Depth, ToOpacity = 0 };
            var over = new FlyCard { Picture = new Bitmap(dropped.Picture), From = dropped.Bounds, To = host.Bounds, MidScale = DeskFly.Depth };
            if (h.Cards == null)
            {
                h.Cards = new List<DeskItem> { Copy(h) };
                h.Id = Guid.NewGuid().ToString("N").Substring(0, 8); h.Type = "stack"; h.Data = null;
            }
            h.Front = h.Cards.Count; // the widget just dropped comes to the front
            h.Cards.AddRange(d.Cards ?? new List<DeskItem> { Copy(d) });
            file.Widgets.Remove(d); windows.Remove(dropped);
            Save();
            Action change = () => { DeskGlide.Hold(dropped, true); DeskGlide.Hold(host, true); host.Refresh(true); dropped.Close(); };
            if (!DeskFly.Run(host, new List<FlyCard> { under, over }, DeskArt.Radius * host.Zoom, host.Handle, change, new Control[] { host }))
            { dropped.Close(); host.Refresh(true); }
            Program.Log("Widget stack " + h.Id + ": " + string.Join(", ", h.Cards.Select(c => c.Type).ToArray()));
        }

        // Takes the front card out of a stack onto its own slot.
        public static void Unstack(DeskWindow w, bool all)
        {
            DeskItem h = w.Item;
            if (h.Cards == null || h.Cards.Count == 0) return;
            if (h.Cards.Count == 1)
            {
                DeskItem only = h.Cards[0];
                h.Id = only.Id; h.Type = only.Type; h.Data = only.Data; h.Cards = null; h.Front = 0; h.Smart = false;
                Save();
                w.Refresh(true);
                return;
            }
            h.Front = Math.Max(0, Math.Min(h.Cards.Count - 1, h.Front));
            Bitmap before = new Bitmap(w.Picture); // the card on top as it is now
            try
            {
                DeskItem topCard = h.Face();
                string front = topCard.Id;
                var arrived = new List<DeskWindow>();
                var leaving = all ? h.Cards.Skip(1).ToList() : new List<DeskItem> { topCard };
                foreach (DeskItem c in leaving) h.Cards.Remove(c);
                if (h.Cards.Count == 0 && leaving.Count > 0)
                {
                    DeskItem keep = leaving[0];
                    leaving.RemoveAt(0);
                    h.Cards.Add(keep);
                }
                h.Front = 0;
                if (h.Cards.Count == 1)
                {
                    DeskItem last = h.Cards[0];
                    h.Id = last.Id; h.Type = last.Type; h.Data = last.Data; h.Cards = null; h.Smart = false;
                }
                foreach (DeskItem c in leaving)
                {
                    c.Size = h.Size; c.Screen = h.Screen; c.Monitor = h.Monitor;
                    file.Widgets.Add(c);
                    FirstFree(c, ScreenOf(c));
                    arrived.Add(OpenHeld(c)); // drawn at its new place, not yet shown
                }
                Save();
                // the cards come out from behind the stack, each to its slot, while the one that stays steps forward
                var cards = new List<FlyCard> { new FlyCard { Picture = w.Preview(h.Face()), From = w.Bounds, To = w.Bounds, FromScale = all ? 1 : DeskFly.Depth } };
                foreach (DeskWindow n in arrived)
                {
                    bool top = n.Item.Id == front;
                    cards.Add(new FlyCard { Picture = new Bitmap(top ? before : n.Picture), From = w.Bounds, To = n.Bounds, FromScale = top ? 1 : DeskFly.Depth, MidScale = DeskFly.Depth });
                }
                var show = new List<Control> { w }; show.AddRange(arrived.ToArray());
                Action change = () => { DeskGlide.Hold(w, true); w.Refresh(true); };
                if (!DeskFly.Run(w, cards, DeskArt.Radius * w.Zoom, w.Handle, change, show))
                { w.Refresh(true); foreach (Control c in show) DeskGlide.Hold(c, false); }
            }
            finally { before.Dispose(); }
        }
    }

    sealed partial class DeskWindow
    {
        int band = -1;
        // Paging like an iOS stack: "pos" is a card number that follows the fingers, stretches like rubber past the
        // first and last card, and springs onto a whole card. The leaving one shrinks and fades; the dots show while
        // it moves. Smart Stack changes by a crossfade instead.
        bool paging; Spring slide; double aim, from, dots; int input, notch; Bitmap[] pages;
        Bitmap under; double cross;
        readonly System.Diagnostics.Stopwatch frameWatch = new System.Diagnostics.Stopwatch();
        int frameCount; double gapSum, gapMax, drawSum, drawMax;

        int Card(double at)
        {
            if (Item.Cards == null || Item.Cards.Count == 0) return 0;
            return Math.Max(0, Math.Min(Item.Cards.Count - 1, (int)Math.Round(at)));
        }

        // Past an end the cards move less and less far.
        double Rubber(double at)
        {
            if (Item.Cards == null || Item.Cards.Count == 0) return 0;
            double last = Item.Cards.Count - 1, over = at < 0 ? -at : at > last ? at - last : 0;
            if (over <= 0) return at;
            double give = 0.4 * (1 - 1 / (over * 1.4 + 1));
            return at < 0 ? -give : last + give;
        }

        void BeginPaging()
        {
            EndFade();
            if (paging || Item.Cards == null || Item.Cards.Count == 0) return;
            DeskExpand.Shut();
            pages = new Bitmap[Item.Cards.Count];
            Item.Front = Card(Item.Front);
            aim = from = Item.Front; slide = new Spring(from); paging = true; settling = false;
            frameCount = 0; gapSum = gapMax = drawSum = drawMax = 0; frameWatch.Reset();
            SwipeStart();
            clock.Reset(); frames.Start();
        }

        // One widget per wheel notch or per two-finger swipe, however many small messages the swipe sends (and its
        // momentum after the fingers lift). The card follows the fingers until the swipe is far enough, then goes.
        const int GapMs = 180, NotchMs = 220, Travel = 60;
        int swipeSum; bool swipeDone;

        void Scroll(int delta)
        {
            if (Item.Cards == null || Item.Cards.Count == 0 || vanishing || surface == null || delta == 0) return;
            int now = Environment.TickCount;
            bool newGesture = unchecked(now - input) > GapMs;
            double last = Item.Cards.Count - 1;
            if (Math.Abs(delta) >= 120)
            {
                if (unchecked(now - notch) < NotchMs) return;
                notch = now;
                BeginPaging();
                input = now; swipeDone = true;
                Step1(Math.Sign(delta), last);
                return;
            }
            if (newGesture) { swipeSum = 0; swipeDone = false; }
            if (swipeDone) { input = now; return; } // the rest of this swipe
            if (!paging && Math.Abs(swipeSum + delta) < 12) { swipeSum += delta; input = now; return; } // a resting finger
            BeginPaging();
            if (newGesture) from = Card(aim);
            input = now;
            swipeSum += delta;
            if (Math.Abs(swipeSum) >= Travel) { swipeDone = true; aim = from; Step1(Math.Sign(swipeSum), last); }
            else aim = from + swipeSum / (double)Travel * 0.12;
        }

        void Step1(int way, double last)
        {
            double to = Card(aim) + way;
            aim = to < 0 ? -0.45 : to > last ? last + 0.45 : to; // at an end: a bounce
            from = Card(aim);
        }

        // From the menu and the test hook.
        public void Turn(int to, int direction)
        {
            if (Item.Cards == null || Item.Cards.Count == 0 || surface == null) return;
            int n = Item.Cards.Count;
            Item.Front = Card(Item.Front);
            to = ((to % n) + n) % n;
            if (to == Item.Front) return;
            BeginPaging();
            aim = from = to; input = Environment.TickCount;
            if (Motion.Reduced) EndPaging();
        }

        void CrossTo(int to)
        {
            if (Item.Cards == null || Item.Cards.Count == 0 || surface == null || paging) return;
            to = Card(to);
            Item.Front = Card(Item.Front);
            if (to == Item.Front) return;
            DeskExpand.Shut();
            EndFade();
            under = new Bitmap(surface.Bitmap);
            Item.Front = to;
            Render();
            if (Motion.Reduced) { EndFade(); Push(); return; }
            cross = 0; clock.Reset(); frames.Start();
        }

        void EndFade() { if (under == null) return; under.Dispose(); under = null; frames.Stop(); }

        void EndPaging()
        {
            if (under != null) { EndFade(); Push(); }
            if (!paging) return;
            Item.Front = Card(aim); paging = false; dots = 0; frames.Stop();
            if (pages != null) foreach (Bitmap p in pages) if (p != null) p.Dispose();
            pages = null;
            if (frameCount > 1)
                Program.Log(string.Format("Widget stack frames: {0}, interval avg {1:0.0} ms max {2:0.0} ms, draw avg {3:0.0} ms max {4:0.0} ms", frameCount, gapSum / (frameCount - 1), gapMax, drawSum / frameCount, drawMax));
            if (veiled) Veil(false); else { Render(); Push(); }
            ResumeHover();
            SwipeEnd();
            DeskWidgets.Save();
        }

        // A widget drawn at this tile's size, without showing it.
        public Bitmap Preview(DeskItem c) { return Preview(c, Width, Height); }

        // Drawn straight at the size it will be shown at: text and shapes stay sharp at any size.
        public Bitmap Preview(DeskItem c, int wide, int high)
        {
            var b = new Bitmap(wide, high, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            c.Size = Item.Size; c.Screen = Item.Screen; c.Monitor = Item.Monitor;
            using (Graphics g = Graphics.FromImage(b))
            {
                Size z = DeskWidgets.Logical(Item.Size);
                g.ScaleTransform(wide / (float)z.Width, high / (float)z.Height);
                try { DeskArt.Draw(g, c, new RectangleF(PointF.Empty, z), new List<KeyValuePair<RectangleF, Action>>()); }
                catch (Exception e) { Program.Log("Widget " + c.Type + ": " + e.Message); }
            }
            return b;
        }

        Bitmap Page(int k)
        {
            if (Item.Cards == null || pages == null || k < 0 || k >= Item.Cards.Count || k >= pages.Length) return null;
            if (pages[k] != null) return pages[k];
            var b = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            DeskItem c = Item.Cards[k]; c.Size = Item.Size; c.Screen = Item.Screen; c.Monitor = Item.Monitor;
            using (Graphics g = Graphics.FromImage(b))
            {
                g.ScaleTransform(scale, scale);
                try { DeskArt.Draw(g, c, new RectangleF(PointF.Empty, DeskWidgets.Logical(Item.Size)), new List<KeyValuePair<RectangleF, Action>>()); }
                catch (Exception e) { Program.Log("Widget " + c.Type + ": " + e.Message); }
            }
            return pages[k] = b;
        }

        static void Faded(Graphics g, Bitmap b, Rectangle to, float alpha)
        {
            using (var fade = new System.Drawing.Imaging.ImageAttributes())
            {
                fade.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = Math.Max(0, Math.Min(1, alpha)) });
                g.DrawImage(b, to, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, fade);
            }
        }

        bool PageFrame(double dt)
        {
            if (under != null)
            {
                cross += dt / 0.45;
                if (cross >= 1) { EndFade(); Push(); return true; }
                if (moving == null) moving = new Surface(surface.Width, surface.Height);
                float t = (float)Tokens.EaseOut(cross);
                using (Graphics g = moving.Begin())
                {
                    // added, not painted over: two glass pictures at t and 1 - t keep the same density
                    Faded(g, under, new Rectangle(0, 0, Width, Height), 1 - t);
                    Faded(g, surface.Bitmap, new Rectangle(0, 0, Width, Height), t);
                }
                moving.Present(Handle, Left, Top);
                return true;
            }
            if (!paging) return false;
            if (Item.Cards == null || Item.Cards.Count == 0 || pages == null || pages.Length != Item.Cards.Count) { EndPaging(); return true; }
            double gap = frameWatch.IsRunning ? frameWatch.Elapsed.TotalMilliseconds : 0;
            if (frameCount > 0) { gapSum += gap; gapMax = Math.Max(gapMax, gap); }
            frameWatch.Restart();
            int idle = unchecked(Environment.TickCount - input);
            double last = Item.Cards.Count - 1;
            if (idle > 140)
            {
                double whole = Math.Abs(aim - Math.Round(aim)) < 0.0001 ? aim : from;
                aim = Math.Max(0, Math.Min(last, whole));
            }
            double target = Rubber(aim);
            slide.Step(target, IslandTheme.PageSpring, 0.86, dt);
            double pos = slide.Value;
            bool still = idle > 140 && Math.Abs(pos - target) < 0.002 && Math.Abs(slide.Velocity) < 0.02;
            dots = idle < 900 ? Math.Min(1, dots + dt / 0.12) : dots - dt / 0.3;
            if (still && dots <= 0) { EndPaging(); return true; }
            if (swipe != null)
            {
                SwipeMove(pos);
                frameCount++;
                if (idle > 140) Item.Front = Card(aim);
                return true;
            }
            if (moving == null) moving = new Surface(surface.Width, surface.Height);
            using (Graphics g = moving.Begin())
            using (GraphicsPath clip = Layered.RoundedRect(new RectangleF(0, 0, Width, Height), DeskArt.Radius * scale))
            {
                g.SetClip(clip);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                int low = (int)Math.Floor(pos);
                for (int at = low; at <= low + 1; at++)
                {
                    float d = (float)(at - pos), away = Math.Min(1, Math.Abs(d)), k = 1 - 0.14f * away;
                    if (away >= 0.999f || at < 0 || at > last) continue;
                    var to = new Rectangle((int)Math.Round(Width * (1 - k) / 2), (int)Math.Round(Height / 2f + d * Height * 0.96f - Height * k / 2), (int)Math.Round(Width * k), (int)Math.Round(Height * k));
                    Bitmap page = Page(at);
                    if (page != null) Faded(g, page, to, 1 - 0.55f * away);
                }
                g.ResetClip();
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Dots(g, DeskWidgets.Logical(Item.Size), pos);
            }
            LightUnderPointer(moving);
            moving.Present(Handle, Left, Top);
            double cost = frameWatch.Elapsed.TotalMilliseconds;
            frameCount++; drawSum += cost; drawMax = Math.Max(drawMax, cost);
            if (idle > 140) Item.Front = Card(aim);
            return true;
        }

        // Down the right edge; the active one slides into place by brightness and size.
        void Dots(Graphics g, SizeF size, double pos)
        {
            if (Item.Cards == null || Item.Cards.Count == 0 || dots <= 0) return;
            int n = Item.Cards.Count;
            float y = size.Height / 2 - (n - 1) * 4.5f;
            using (var back = new SolidBrush(Color.FromArgb((int)(110 * Math.Min(1, dots)), 0, 0, 0)))
            using (GraphicsPath p = Layered.RoundedRect(new RectangleF(size.Width - 11, y - 7, 9, (n - 1) * 9 + 14), 4.5f)) g.FillPath(back, p);
            for (int k = 0; k < n; k++)
            {
                float on = (float)Math.Max(0, 1 - Math.Abs(k - pos)), r = 2.2f + 0.6f * on;
                using (var b = new SolidBrush(Color.FromArgb((int)((95 + 145 * on) * Math.Min(1, dots)), 255, 255, 255)))
                    g.FillEllipse(b, size.Width - 6.5f - r, y + k * 9 - r, r * 2, r * 2);
            }
        }

        // Smart Stack: once per part of the day it moves to the first widget that suits it; scrolling afterwards stays.
        public void SmartTurn()
        {
            if (Item.Cards == null || Item.Cards.Count == 0 || !(Item.Smart || Item.Suggest) || !DeskWidgets.SmartOn) { band = -1; return; }
            int hour = DateTime.Now.Hour, now = hour >= 5 && hour < 11 ? 0 : hour >= 11 && hour < 17 ? 1 : hour >= 17 && hour < 22 ? 2 : 3;
            if (pressed || DeskEditMode.On || DeskExpand.Area != Rectangle.Empty || DeskStackEdit.Area != Rectangle.Empty) return;
            if (now == band)
            {
                // Smart Rotate moves on every ten minutes
                if (Item.Smart && unchecked(Environment.TickCount - rotated) > 600000) { rotated = Environment.TickCount; CrossTo((Math.Max(0, Item.Front) + 1) % Item.Cards.Count); DeskWidgets.Save(); }
                return;
            }
            band = now; rotated = Environment.TickCount;
            int k = -1;
            if (Item.Suggest) // what is opened most at this time of day
            {
                int most = 0;
                for (int i = 0; i < Item.Cards.Count; i++) { int n = DeskWidgets.Uses(Item.Cards[i].Type); if (n > most) { most = n; k = i; } }
            }
            string[][] suits =
            {
                new[] { "weather", "agenda", "calendar", "reminders", "gold" },
                new[] { "agenda", "reminders", "screentime", "system", "stocks", "notes" },
                new[] { "applemusic", "music", "photos", "activity", "cricket" },
                new[] { "clock", "digital", "battery", "worldclock" },
            };
            if (k < 0) foreach (string type in suits[now]) { k = Item.Cards.FindIndex(c => c.Type == type); if (k >= 0) break; }
            if (k >= 0 && k != Item.Front) { CrossTo(k); DeskWidgets.Save(); }
        }


        void StackMenu(List<MenuEntry> list)
        {
            if (Item.Cards == null || Item.Cards.Count == 0) return;
            list.Add(MenuEntry.Item("Edit Stack...", null, () => DeskStackEdit.Open(this)));
            list.Add(MenuEntry.Item("Next Widget", null, () => Turn(Item.Front + 1, 1)));
            MenuEntry smart = MenuEntry.Item("Smart Stack", null, () => { Item.Smart = !Item.Smart; DeskWidgets.Save(); SmartAgain(); });
            smart.Checked = Item.Smart;
            list.Add(smart);
            list.Add(MenuEntry.Item("Take This Widget Out", null, () => DeskWidgets.Unstack(this, false)));
            list.Add(MenuEntry.Item("Unstack All", null, () => DeskWidgets.Unstack(this, true)));
            list.Add(MenuEntry.Sep());
        }
    }
}
