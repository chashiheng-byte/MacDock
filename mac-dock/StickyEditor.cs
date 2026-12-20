// The expanded sticky note: rich-text editing with a formatting bar, macOS-style shortcuts and note colours.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace MacDock
{
    sealed class StickyEditor : IDisposable
    {
        public const int Limit = 20000;
        public RectangleF Area = new RectangleF(30, 26, 462, 416);              // the text, in the view's 520 x 560 units
        public float TextPx = Px;
        public Action<string, string> Store;        // the Notes app saves to its own note: (text, format)

        public const float Px = 18;

        public static bool NoSave;                  // the picture test hook
        public readonly DeskItem Item;
        RichText doc;
        string seen;                                // the widget's Data as the document has it
        RichLayout layout;
        int caret, anchor, typing = -1;             // typing: the style chosen for the next characters
        float scroll;
        PageScroll smooth;
        bool disposed;
        int popover;                                // 0 none, 1 text colour, 2 highlight, 3 more note colours
        bool dragging, follow = true;
        int revision, blinkFrom = Environment.TickCount;
        readonly List<Tuple<RichText, int, int>> undo = new List<Tuple<RichText, int, int>>(), redo = new List<Tuple<RichText, int, int>>();
        int lastEdit;
        bool lastTyped;

        sealed class PageScroll : IDisposable
        {
            readonly Control owner;
            readonly Func<float> get, max, view;
            readonly Action<float> set;
            readonly Action redraw;
            readonly KineticScroll kin;
            readonly FrameClock clock = new FrameClock();
            readonly EventHandler onDisposed;
            VsyncDriver drive;
            float last;
            bool disposed;

            public bool Active { get { return !disposed && drive != null && drive.Active; } }

            public PageScroll(Control owner, Func<float> get, Action<float> set, Func<float> max, Func<float> view, Action redraw)
            {
                this.owner = owner; this.get = get; this.set = set; this.max = max; this.view = view; this.redraw = redraw;
                kin = new KineticScroll(() => max(), () => view());
                onDisposed = (s, e) => Dispose();
                owner.Disposed += onDisposed;
            }

            public void Wheel(int delta, float unit)
            {
                if (disposed || owner.IsDisposed || max() <= 0 || delta == 0) return;
                if (Motion.Reduced) { set(Math.Max(0, Math.Min(max(), get() - delta * unit))); redraw(); return; }
                if (drive == null) drive = new VsyncDriver(owner, Step);
                if (!drive.Active || Math.Abs(get() - last) > 0.5f) { kin.Jump(get()); last = get(); }
                kin.Wheel(delta, unit);
                if (!drive.Active) { clock.Reset(); drive.Wake(); }
            }

            void Step()
            {
                if (disposed || drive == null || owner.IsDisposed) return;
                double dt = drive.Frame(clock.Next());
                if (Math.Abs(get() - last) > 0.5f) { drive.Sleep(); return; }
                bool more = kin.Step(dt);
                set((float)kin.Value);
                last = get();
                redraw();
                owner.Update();
                PopAnim.Touch();
                if (!more && drive != null) drive.Sleep();
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try { owner.Disposed -= onDisposed; } catch { }
                if (drive != null) { drive.Dispose(); drive = null; }
            }
        }

        public StickyEditor(DeskItem item) { Item = item; Sync(); caret = anchor = doc.Text.Length; }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (smooth != null) { smooth.Dispose(); smooth = null; }
        }

        bool CaretOn { get { return (Environment.TickCount - blinkFrom) / 530 % 2 == 0; } }
        public string State { get { return revision + "," + caret + "," + anchor + "," + typing + "," + scroll + "," + popover + CaretOn; } }

        // Takes a note changed elsewhere.
        void Sync()
        {
            if (doc != null && seen == Item.Data) return;
            string paper, text, format;
            DeskArt.StickyRead(Item, out paper, out text, out format);
            doc = RichText.Load(text, format); seen = Item.Data; layout = null;
            caret = Math.Min(caret, doc.Text.Length); anchor = Math.Min(anchor, doc.Text.Length);
        }

        string Paper { get { string paper, text, format; DeskArt.StickyRead(Item, out paper, out text, out format); return paper; } }
        void Save(string paper)
        {
            DeskArt.StickyStore(Item, paper, doc.Text, doc.Format(), Store == null && !NoSave);
            seen = Item.Data;
            if (Store != null) Store(doc.Text, doc.Format());
        }

        RichLayout Lay { get { return layout ?? (layout = new RichLayout(doc, TextPx, Area.Width - 4)); } }

        void Moved() { follow = true; blinkFrom = Environment.TickCount; }

        void Remember(bool typed)
        {
            bool merge = typed && lastTyped && unchecked(Environment.TickCount - lastEdit) < 900;
            lastTyped = typed; lastEdit = Environment.TickCount; redo.Clear();
            if (merge) return;
            undo.Add(Tuple.Create(doc.Clone(), caret, anchor));
            if (undo.Count > 100) undo.RemoveAt(0);
        }

        void Changed() { layout = null; revision++; Save(Paper); Moved(); }

        void Step(List<Tuple<RichText, int, int>> from, List<Tuple<RichText, int, int>> to)
        {
            if (from.Count == 0) return;
            to.Add(Tuple.Create(doc.Clone(), caret, anchor));
            var s = from[from.Count - 1]; from.RemoveAt(from.Count - 1);
            doc = s.Item1; caret = s.Item2; anchor = s.Item3; lastTyped = false; typing = -1;
            Changed();
        }

        int From { get { return Math.Min(caret, anchor); } }
        int To { get { return Math.Max(caret, anchor); } }

        // The style new text takes: the chosen one, else that of the text just before the caret on its line.
        int NextStyle
        {
            get
            {
                if (typing >= 0) return typing;
                if (From != To) return doc.Styles[From];
                if (caret > doc.LineStart(caret)) return doc.Styles[caret - 1];
                return caret < doc.LineEnd(caret) ? doc.Styles[caret] : 0;
            }
        }

        void Insert(string add, bool typed)
        {
            int room = Limit - doc.Text.Length + (To - From);
            if (add.Length > room) add = add.Substring(0, Math.Max(0, room));
            if (add.Length == 0 && From == To) return;
            Remember(typed);
            int style = NextStyle, from = From;
            doc.Replace(from, To, add, style);
            caret = anchor = from + add.Length;
            typing = add.EndsWith("\n") ? style : -1;
            Changed();
        }

        public void Type(char c)
        {
            Sync();
            if (c == ' ' && From == To && caret - doc.LineStart(caret) <= 3)
            {
                // "- ", "* ", "1. " and "[] " at the start of a line begin a list, as in Notes
                int start = doc.LineStart(caret), line = doc.ParaOf(caret);
                string head = doc.Text.Substring(start, caret - start);
                int list = head == "-" || head == "*" ? RichText.Bullet : head == "1." ? RichText.Number : head == "[]" ? RichText.Box : 0;
                if (list > 0 && RichText.List(doc.Paras[line]) == 0)
                {
                    Remember(false);
                    doc.Replace(start, caret, "", 0); caret = anchor = start;
                    doc.Paras[line] = RichText.WithList(doc.Paras[line], list);
                    Changed(); return;
                }
            }
            if (!char.IsControl(c)) Insert(c.ToString(), true);
        }

        void Erase(int dir, bool word)
        {
            if (From != To) { Insert("", false); return; }
            int line = doc.ParaOf(caret);
            if (dir < 0 && caret == doc.LineStart(caret) && RichText.List(doc.Paras[line]) > 0)
            {
                Remember(false); doc.Paras[line] = RichText.WithList(doc.Paras[line], 0); Changed(); return;
            }
            int to = word ? Word(caret, dir) : Next(caret, dir);
            if (to == caret) return;
            anchor = to; Insert("", false);
        }

        int Next(int at, int dir)
        {
            int to = at + dir;
            if (to > 0 && to < doc.Text.Length && char.IsLowSurrogate(doc.Text[to])) to += dir;
            return Math.Max(0, Math.Min(doc.Text.Length, to));
        }

        int Word(int at, int dir)
        {
            string t = doc.Text;
            if (dir < 0) { while (at > 0 && !char.IsLetterOrDigit(t[at - 1])) at--; while (at > 0 && char.IsLetterOrDigit(t[at - 1])) at--; }
            else { while (at < t.Length && char.IsLetterOrDigit(t[at])) at++; while (at < t.Length && !char.IsLetterOrDigit(t[at])) at++; }
            return at;
        }

        void Return()
        {
            int line = doc.ParaOf(caret);
            if (From == To && RichText.List(doc.Paras[line]) > 0 && doc.LineStart(caret) == doc.LineEnd(caret))
            {
                Remember(false); doc.Paras[line] = RichText.WithList(doc.Paras[line], 0); Changed(); return; // an empty item ends the list
            }
            bool atStart = From == To && caret == doc.LineStart(caret) && caret < doc.LineEnd(caret);
            int was = doc.Paras[line];
            int parasBefore = doc.Paras.Count;
            Insert("\n", false);
            // Return in front of a heading pushes it down with its style (only when a new paragraph was actually inserted)
            if (atStart && doc.Paras.Count > parasBefore && line + 1 < doc.Paras.Count)
            {
                doc.Paras[line + 1] = was;
                doc.Paras[line] = RichText.WithHeading(doc.Paras[line], 0);
                layout = null;
                Save(Paper);
            }
        }

        // ---------- formatting ----------

        void Style(Func<int, int> change)
        {
            if (From == To) { typing = change(NextStyle); Moved(); return; }
            Remember(false);
            for (int i = From; i < To; i++) doc.Styles[i] = change(doc.Styles[i]);
            Changed();
        }

        bool Has(int flag)
        {
            if (From == To) return (NextStyle & flag) != 0;
            for (int i = From; i < To; i++) if (doc.Text[i] != '\n' && (doc.Styles[i] & flag) == 0) return false;
            return true;
        }

        void Toggle(int flag) { bool on = Has(flag); Style(s => on ? s & ~flag : s | flag); }

        void Paragraphs(Func<int, int> change)
        {
            Remember(false);
            int last = doc.ParaOf(To > From && doc.Text[To - 1] == '\n' ? To - 1 : To);
            for (int i = doc.ParaOf(From); i <= last; i++) doc.Paras[i] = change(doc.Paras[i]);
            Changed();
        }

        int Here { get { return doc.Paras[doc.ParaOf(From)]; } }
        void ToggleList(int list)
        {
            int now = RichText.List(Here);
            bool on = now == list || list == RichText.Box && now == RichText.Ticked;
            Paragraphs(p => RichText.WithList(p, on ? 0 : list));
        }
        void CycleHeading() { int h = RichText.Heading(Here), to = h == 0 ? 1 : h == 1 ? 2 : 0; Paragraphs(p => RichText.WithHeading(p, to)); }
        void SetAlign(int a) { Paragraphs(p => RichText.WithAlign(p, a)); }
        void Bigger(int by) { int n = RichText.Size(NextStyle) + by; Style(s => RichText.WithSize(s, n)); }

        // ---------- input ----------

        // True when the key was an editing key.
        public bool Key(Keys key)
        {
            Sync();
            Keys k = key & Keys.KeyCode;
            bool shift = (key & Keys.Shift) != 0, ctrl = (key & Keys.Control) != 0 && (key & Keys.Alt) == 0; // AltGr types characters
            if (k == Keys.Escape) { if (popover == 0) return false; popover = 0; return true; }
            if (ctrl)
                switch (k)
                {
                    case Keys.B: Toggle(RichText.Bold); return true;
                    case Keys.I: Toggle(RichText.Italic); return true;
                    case Keys.U: Toggle(RichText.Underline); return true;
                    case Keys.X: if (shift) Toggle(RichText.Strike); else if (From != To) { Copy(); Insert("", false); } return true;
                    case Keys.C: Copy(); return true;
                    case Keys.V:
                        try { if (Clipboard.ContainsText()) Insert(Clipboard.GetText().Replace("\r", "").Replace('\t', ' ').Replace("\u0002", ""), false); }
                        catch (Exception e) { Program.Log("Sticky paste: " + e.Message); }
                        return true;
                    case Keys.A: anchor = 0; caret = doc.Text.Length; typing = -1; Moved(); return true;
                    case Keys.Z: if (shift) Step(redo, undo); else Step(undo, redo); return true;
                    case Keys.Y: Step(redo, undo); return true;
                    case Keys.L: SetAlign(0); return true;
                    case Keys.E: SetAlign(1); return true;
                    case Keys.R: SetAlign(2); return true;
                    case Keys.D7: if (!shift) return false; ToggleList(RichText.Bullet); return true;
                    case Keys.D9: if (!shift) return false; ToggleList(RichText.Number); return true;
                    case Keys.D8: if (!shift) return false; ToggleList(RichText.Box); return true;
                    case Keys.Oemplus: case Keys.Add: Bigger(1); return true;
                    case Keys.OemMinus: case Keys.Subtract: Bigger(-1); return true;
                }
            switch (k)
            {
                case Keys.Return: Return(); return true;
                case Keys.Back: Erase(-1, ctrl); return true;
                case Keys.Delete: Erase(1, ctrl); return true;
                case Keys.Left: Go(!shift && From != To ? From : ctrl ? Word(caret, -1) : Next(caret, -1), shift); return true;
                case Keys.Right: Go(!shift && From != To ? To : ctrl ? Word(caret, 1) : Next(caret, 1), shift); return true;
                case Keys.Home: Go(ctrl ? 0 : Lay.Rows[Lay.RowOf(caret)].From, shift); return true;
                case Keys.End: Go(ctrl ? doc.Text.Length : Lay.At(Lay.RowOf(caret), float.MaxValue / 2), shift); return true;
                case Keys.Up:
                case Keys.Down:
                    int row = Lay.RowOf(caret), to = row + (k == Keys.Up ? -1 : 1);
                    Go(to < 0 ? 0 : to >= Lay.Rows.Count ? doc.Text.Length : Lay.At(to, Lay.XOf(Lay.Rows[row], caret)), shift);
                    return true;
            }
            return false;
        }

        void Go(int to, bool extend) { caret = to; if (!extend) anchor = to; typing = -1; lastTyped = false; Moved(); }

        void Copy()
        {
            try { if (doc.Text.Length > 0) Clipboard.SetText((From == To ? doc.Text : doc.Text.Substring(From, To - From)).Replace("\n", "\r\n")); }
            catch (Exception e) { Program.Log("Sticky copy: " + e.Message); }
        }

        // What Share sends: the selected text with its formatting, or else the whole note.
        public RichText Shared(out bool part)
        {
            Sync();
            part = From != To;
            if (!part) return doc.Clone();
            string text = doc.Text.Substring(From, To - From);
            return new RichText { Text = text, Styles = doc.Styles.GetRange(From, To - From), Paras = doc.Paras.GetRange(doc.ParaOf(From), text.Split('\n').Length) };
        }

        int PositionAt(PointF p)
        {
            float y = p.Y - Area.Top + scroll;
            int row = 0;
            while (row < Lay.Rows.Count - 1 && Lay.Rows[row].Y + Lay.Rows[row].H <= y) row++;
            return Lay.At(row, p.X - Area.Left);
        }

        // A press in the text: places the caret, starts a selection, or ticks a box. True when handled.
        public bool Down(PointF p, int clicks, bool shift)
        {
            Sync();
            if (popover != 0 && p.Y < 446) { if (!PopoverArea.Contains(p)) popover = 0; return true; }
            if (!RectangleF.Inflate(Area, 20, 6).Contains(p)) return false;
            var origin = new PointF(Area.Left, Area.Top - scroll);
            foreach (RichLayout.Row r in Lay.Rows)
            {
                int list = RichText.List(doc.Paras[r.Para]);
                if (!r.First || list < RichText.Box || !RectangleF.Inflate(Lay.CheckBox(r, origin), 6, 6).Contains(p)) continue;
                Remember(false); doc.Paras[r.Para] = RichText.WithList(doc.Paras[r.Para], list == RichText.Box ? RichText.Ticked : RichText.Box);
                Changed(); follow = false; return true;
            }
            int at = PositionAt(p);
            if (clicks >= 2)
            {
                int a = at, b = at;
                while (a > 0 && char.IsLetterOrDigit(doc.Text[a - 1])) a--;
                while (b < doc.Text.Length && char.IsLetterOrDigit(doc.Text[b])) b++;
                anchor = a; caret = b; typing = -1; Moved();
            }
            else { Go(at, shift); dragging = true; }
            return true;
        }

        public bool Drag(PointF p)
        {
            if (!dragging) return false;
            int at = PositionAt(p);
            if (at == caret) return false;
            caret = at; Moved(); return true;
        }

        public bool Up() { bool was = dragging; dragging = false; return was; }

        public void Wheel(int delta, System.Windows.Forms.Control owner, Action redraw)
        {
            if (disposed || owner == null || owner.IsDisposed) return;
            follow = false;
            (smooth ?? (smooth = new PageScroll(owner, () => scroll, v => scroll = v, () => Lay.Height - Area.Height, () => Area.Height, redraw))).Wheel(delta, 3 * TextPx / 120f);
        }

        // ---------- the Notes app: the same editing, its own toolbar and paper ----------

        public void Command(string name)
        {
            Sync();
            if (name == "head") CycleHeading();
            else if (name == "bold") Toggle(RichText.Bold);
            else if (name == "italic") Toggle(RichText.Italic);
            else if (name == "underline") Toggle(RichText.Underline);
            else if (name == "bullet") ToggleList(RichText.Bullet);
            else if (name == "number") ToggleList(RichText.Number);
            else if (name == "check") ToggleList(RichText.Box);
        }

        public bool IsOn(string name)
        {
            Sync();
            int list = RichText.List(Here);
            return name == "head" ? RichText.Heading(Here) > 0 : name == "bold" ? Has(RichText.Bold) : name == "italic" ? Has(RichText.Italic) : name == "underline" ? Has(RichText.Underline)
                : name == "bullet" ? list == RichText.Bullet : name == "number" ? list == RichText.Number : name == "check" && list >= RichText.Box;
        }

        // the caret slides along its line to where typing or an arrow key put it
        public bool Gliding;
        float glideX = float.NaN; int glideRow = -1;
        readonly System.Diagnostics.Stopwatch glideClock = System.Diagnostics.Stopwatch.StartNew();
        void GlideCaret(Graphics g, RichLayout lay, Color ink, bool focused)
        {
            Gliding = false;
            if (!focused) { glideRow = -1; return; }
            int r = lay.RowOf(caret);
            RichLayout.Row row = lay.Rows[r];
            float to = lay.XOf(row, caret);
            double dt = glideClock.Elapsed.TotalSeconds; glideClock.Restart();
            if (r != glideRow || Motion.Reduced) glideX = to;
            else glideX += (to - glideX) * (float)(1 - Math.Exp(-Math.Min(dt, 0.016) / 0.03));
            glideRow = r;
            if (Math.Abs(to - glideX) < 0.5f) glideX = to; else Gliding = true;
            if (!CaretOn && !Gliding) return;
            float x = Area.Left + glideX, top = Area.Top - scroll + row.Y;
            var state = g.Save();
            g.SetClip(RectangleF.Inflate(Area, 28, 2));
            using (var pen = new Pen(ink, 1.6f)) g.DrawLine(pen, x, top + 2, x, top + row.H - 2);
            g.Restore(state);
        }

        public void DrawPage(Graphics g, Color ink, bool focused)
        {
            Sync();
            RichLayout lay = Lay;
            if (follow)
            {
                follow = false;
                RichLayout.Row row = lay.Rows[lay.RowOf(caret)];
                if (row.Y < scroll) scroll = row.Y; else if (row.Y + row.H > scroll + Area.Height) scroll = row.Y + row.H - Area.Height;
            }
            if (smooth == null || !smooth.Active) scroll = Math.Max(0, Math.Min(Math.Max(0, lay.Height - Area.Height), scroll));
            lay.Draw(g, new PointF(Area.Left, Area.Top - scroll), RectangleF.Inflate(Area, 28, 2), ink, From, To, -1);
            GlideCaret(g, lay, ink, focused);
        }

        // ---------- drawing ----------

        public static Color InkFor(Color paper)
        {
            return paper.R * 0.3 + paper.G * 0.59 + paper.B * 0.11 > 135 ? Color.FromArgb(40, 34, 10) : Color.FromArgb(245, 245, 247);
        }

        RectangleF PopoverArea { get { return popover == 3 ? new RectangleF(45, 244, 430, 202) : new RectangleF(70, 394, 380, 52); } }

        public void Draw(Graphics g, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            Sync();
            Color paper = DeskArt.PaperColor(Paper), ink = InkFor(paper);
            using (GraphicsPath p = Layered.RoundedRect(r, DeskArt.PanelRadius))
            using (var b = new SolidBrush(paper)) g.FillPath(b, p);
            RichLayout lay = Lay;
            if (follow)
            {
                follow = false;
                RichLayout.Row row = lay.Rows[lay.RowOf(caret)];
                if (row.Y < scroll) scroll = row.Y; else if (row.Y + row.H > scroll + Area.Height) scroll = row.Y + row.H - Area.Height;
            }
            if (smooth == null || !smooth.Active) scroll = Math.Max(0, Math.Min(Math.Max(0, lay.Height - Area.Height), scroll));
            var origin = new PointF(Area.Left, Area.Top - scroll);
            if (doc.Text.Length == 0 && RichText.List(doc.Paras[0]) == 0) Text(g, "Type to write", 18, FontStyle.Regular, Color.FromArgb(110, ink), new RectangleF(Area.Left + 3, Area.Top, 200, 26), StringAlignment.Near);
            lay.Draw(g, origin, RectangleF.Inflate(Area, 28, 2), ink, From, To, CaretOn ? caret : -1);

            Bar(g, ink, hits);
            Swatches(g, ink, hits);
            if (popover != 0) Popover(g, hits);
        }

        static void Text(Graphics g, string s, float px, FontStyle face, Color c, RectangleF r, StringAlignment align)
        {
            using (Font f = Typography.Pixel(px, face, s))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
                g.DrawStringAA(s, f, b, r, sf);
        }

        static void Round(Graphics g, RectangleF r, float radius, Color c)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        static void Disc(Graphics g, Color c, float x, float y, float rad) { using (var b = new SolidBrush(c)) g.FillEllipse(b, x - rad, y - rad, rad * 2, rad * 2); }

        static void Hit(List<KeyValuePair<RectangleF, Action>> hits, RectangleF r, Action a) { hits.Add(new KeyValuePair<RectangleF, Action>(r, a)); }

        void Bar(Graphics g, Color ink, List<KeyValuePair<RectangleF, Action>> hits)
        {
            var bar = new RectangleF(16, 454, 488, 42);
            Round(g, bar, 21, Color.FromArgb(24, ink));
            int here = Here, list = RichText.List(here), next = NextStyle;
            string[] names = { "head", "smaller", "bigger", "bold", "italic", "underline", "strike", "bullet", "number", "check", "align", "colour", "mark" };
            bool[] on = { RichText.Heading(here) > 0, false, false, Has(RichText.Bold), Has(RichText.Italic), Has(RichText.Underline), Has(RichText.Strike),
                list == RichText.Bullet, list == RichText.Number, list >= RichText.Box, RichText.Align(here) > 0, popover == 1, popover == 2 };
            Action[] act = { CycleHeading, () => Bigger(-1), () => Bigger(1), () => Toggle(RichText.Bold), () => Toggle(RichText.Italic), () => Toggle(RichText.Underline), () => Toggle(RichText.Strike),
                () => ToggleList(RichText.Bullet), () => ToggleList(RichText.Number), () => ToggleList(RichText.Box), () => SetAlign((RichText.Align(Here) + 1) % 3),
                () => popover = popover == 1 ? 0 : 1, () => popover = popover == 2 ? 0 : 2 };
            float x = bar.Left + 7;
            for (int i = 0; i < names.Length; i++)
            {
                var cell = new RectangleF(x, bar.Top + 4, 34, 34);
                if (on[i]) Round(g, cell, 17, Color.FromArgb(46, ink));
                float cx = cell.Left + 17, cy = cell.Top + 17;
                using (var pen = new Pen(ink, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    switch (names[i])
                    {
                        case "head": Text(g, "Aa", 16, FontStyle.Bold, ink, cell, StringAlignment.Center); break;
                        case "smaller": Text(g, "A−", 13, FontStyle.Regular, ink, cell, StringAlignment.Center); break;
                        case "bigger": Text(g, "A+", 17, FontStyle.Regular, ink, cell, StringAlignment.Center); break;
                        case "bold": Text(g, "B", 17, FontStyle.Bold, ink, cell, StringAlignment.Center); break;
                        case "italic": Text(g, "I", 17, FontStyle.Italic, ink, cell, StringAlignment.Center); break;
                        case "underline": Text(g, "U", 16, FontStyle.Regular, ink, new RectangleF(cell.X, cell.Y - 2, cell.Width, cell.Height), StringAlignment.Center); g.DrawLine(pen, cx - 6, cy + 9, cx + 6, cy + 9); break;
                        case "strike": Text(g, "S", 17, FontStyle.Regular, ink, cell, StringAlignment.Center); g.DrawLine(pen, cx - 7, cy, cx + 7, cy); break;
                        case "bullet":
                        case "number":
                        case "check":
                            for (int n = 0; n < 3; n++)
                            {
                                float ly = cy - 6 + n * 6;
                                g.DrawLine(pen, cx - 2, ly, cx + 8, ly);
                                if (names[i] == "bullet") Disc(g, ink, cx - 7, ly, 1.6f);
                                else if (names[i] == "number") Text(g, (n + 1).ToString(CultureInfo.InvariantCulture), 7, FontStyle.Bold, ink, new RectangleF(cx - 11, ly - 5, 8, 10), StringAlignment.Center);
                                else g.DrawLines(pen, new[] { new PointF(cx - 9, ly), new PointF(cx - 7.5f, ly + 1.5f), new PointF(cx - 5, ly - 2) });
                            }
                            break;
                        case "align":
                            float[] wide = { 16, 10, 16, 10 };
                            for (int n = 0; n < 4; n++)
                            {
                                int a = RichText.Align(here);
                                float lx = a == 0 ? cx - 8 : a == 1 ? cx - wide[n] / 2 : cx + 8 - wide[n];
                                g.DrawLine(pen, lx, cy - 7 + n * 4.7f, lx + wide[n], cy - 7 + n * 4.7f);
                            }
                            break;
                        case "colour":
                            Text(g, "A", 16, FontStyle.Bold, ink, new RectangleF(cell.X, cell.Y - 3, cell.Width, cell.Height), StringAlignment.Center);
                            int c = RichText.Colour(next);
                            Round(g, new RectangleF(cx - 8, cy + 7, 16, 4), 2, c > 0 && c < RichLayout.Inks.Length ? RichLayout.Inks[c] : ink);
                            break;
                        case "mark": // highlighter
                            g.DrawPolygon(pen, new[] { new PointF(cx - 5, cy + 1), new PointF(cx + 3, cy - 8), new PointF(cx + 8, cy - 3), new PointF(cx, cy + 6), new PointF(cx - 5, cy + 6) });
                            int m = RichText.Mark(next);
                            Round(g, new RectangleF(cx - 8, cy + 8, 16, 4), 2, m > 0 && m < RichLayout.Marks.Length ? RichLayout.Marks[m] : Color.FromArgb(70, ink));
                            break;
                    }
                Action run = act[i]; int mine = names[i] == "colour" ? 1 : names[i] == "mark" ? 2 : 0;
                Hit(hits, cell, () => { Sync(); if (mine == 0) popover = 0; run(); });
                x += 36.6f;
            }
        }

        void Swatches(Graphics g, Color ink, List<KeyValuePair<RectangleF, Action>> hits)
        {
            string paper = Paper;
            for (int k = 0; k <= DeskArt.Papers.Length; k++)
            {
                float cx = 38 + k * 37, cy = 528;
                bool custom = k == DeskArt.Papers.Length, on = custom ? paper.StartsWith("#") : paper == k.ToString(CultureInfo.InvariantCulture);
                Disc(g, Color.FromArgb(on ? 130 : 60, ink), cx, cy, on ? 16 : 13);
                if (!custom) Disc(g, DeskArt.Papers[k], cx, cy, 12);
                else // the colour wheel
                    for (int n = 0; n < 12; n++)
                        using (var b = new SolidBrush(Hue(n * 30, 0.8f, 0.6f))) g.FillPie(b, cx - 12, cy - 12, 24, 24, n * 30, 31);
                string choose = k.ToString(CultureInfo.InvariantCulture);
                Hit(hits, new RectangleF(cx - 18, cy - 18, 36, 36), custom ? (Action)(() => popover = popover == 3 ? 0 : 3) : () => { popover = 0; revision++; Save(choose); });
            }
        }

        static Color Hue(float h, float s, float l)
        {
            float c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
            float[] v = h < 60 ? new[] { c, x, 0 } : h < 120 ? new[] { x, c, 0 } : h < 180 ? new[] { 0, c, x } : h < 240 ? new[] { 0, x, c } : h < 300 ? new[] { x, 0, c } : new[] { c, 0, x };
            return Color.FromArgb((int)((v[0] + m) * 255), (int)((v[1] + m) * 255), (int)((v[2] + m) * 255));
        }

        void Popover(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            RectangleF box = PopoverArea;
            Round(g, new RectangleF(box.X - 1, box.Y - 1, box.Width + 2, box.Height + 2), 19, Color.FromArgb(60, 0, 0, 0));
            Round(g, box, 18, Color.FromArgb(250, 44, 44, 48));
            Hit(hits, box, () => { });
            if (popover == 3)
            {
                float[] light = { 0.88f, 0.76f, 0.62f, 0.42f, 0.24f };
                for (int row = 0; row < light.Length; row++)
                    for (int col = 0; col < 12; col++)
                    {
                        // the last column runs from white to black
                        Color c = col == 11 ? Hue(0, 0, new[] { 1f, 0.85f, 0.6f, 0.35f, 0.12f }[row]) : Hue(col * 360f / 11, 0.75f, light[row]);
                        float cx = box.Left + 22 + col * 35.1f, cy = box.Top + 25 + row * 38;
                        Disc(g, c, cx, cy, 14);
                        string value = "#" + (c.ToArgb() & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
                        Hit(hits, new RectangleF(cx - 17, cy - 18, 34, 36), () => { popover = 0; revision++; Save(value); });
                    }
                return;
            }
            Color[] set = popover == 1 ? RichLayout.Inks : RichLayout.Marks;
            bool text = popover == 1;
            float step = box.Width / set.Length;
            for (int i = 0; i < set.Length; i++)
            {
                float cx = box.Left + step * (i + 0.5f), cy = box.Top + box.Height / 2;
                if (i == 0) // automatic, or no highlight
                {
                    using (var pen = new Pen(Color.White, 1.6f)) { g.DrawEllipse(pen, cx - 12, cy - 12, 24, 24); if (!text) g.DrawLine(pen, cx - 8, cy + 8, cx + 8, cy - 8); }
                    if (text) Text(g, "A", 13, FontStyle.Bold, Color.White, new RectangleF(cx - 14, cy - 13, 28, 26), StringAlignment.Center);
                }
                else Disc(g, Color.FromArgb(255, set[i]), cx, cy, 13);
                int n = i;
                Hit(hits, new RectangleF(cx - step / 2, box.Top, step, box.Height), () => { Sync(); popover = 0; Style(s => text ? RichText.WithColour(s, n) : RichText.WithMark(s, n)); });
            }
        }
    }

    static partial class DeskArt
    {
        public static StickyEditor Sticky;          // the open view's editor
    }

    // The expanded view hands its keys and pointer to the note's editor.
    sealed partial class DeskExpand
    {
        StickyEditor Note { get { return item.Type == "stickies" ? DeskArt.Sticky : null; } }
        PointF Local(MouseEventArgs e) { return new PointF(e.X / scale, e.Y / scale); }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (Note != null && !closing && Note.Key(keys)) { Again(); return true; }
            return base.ProcessCmdKey(ref msg, keys);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && !closing && settled && Note == null) Fx.Down(Local(e));
            if (Note != null && !closing && settled && e.Button == MouseButtons.Left && Note.Down(Local(e), e.Clicks, (ModifierKeys & Keys.Shift) != 0)) Again();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!closing && settled) Fx.Move(Local(e));
            if (Note != null && !closing && e.Button == MouseButtons.Left && Note.Drag(Local(e))) Again();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Note != null && !closing && settled) { Note.Wheel(e.Delta, this, Again); }
        }
    }

    // "--sticky-shot <folder> --test-profile <folder>": pictures of a sample note, then exits. Saves nothing.
    static class StickyShot
    {
        public static int Run(string dir)
        {
            try
            {
                Typography.Configure(AppPaths.Config);
                Directory.CreateDirectory(dir);
                StickyEditor.NoSave = true;
                var item = new DeskItem { Id = "shot", Type = "stickies", Size = 2, Data = "0|An old plain note" };
                var e = new StickyEditor(item);
                string before = item.Data;
                e.Key(Keys.Control | Keys.A); e.Key(Keys.Delete);
                Action<string> type = s => { foreach (char c in s) if (c == '\n') e.Key(Keys.Return); else e.Type(c); };
                e.Key(Keys.Control | Keys.B); type("Next goal"); e.Key(Keys.Control | Keys.B); type("\nReach ");
                e.Key(Keys.Control | Keys.I); type("4000"); e.Key(Keys.Control | Keys.I); type(" watch ");
                e.Key(Keys.Control | Keys.U); type("hours"); e.Key(Keys.Control | Keys.U); type(" soon, with a long line that wraps to show the layout\n- bullet one\nbullet two\n\n1. first\nsecond\n\n[] open item\ndone item");
                e.Key(Keys.Control | Keys.Shift | Keys.Left); e.Key(Keys.Control | Keys.Shift | Keys.X);
                e.Key(Keys.Control | Keys.Home);
                e.Key(Keys.Control | Keys.E);
                var plain = new DeskItem { Id = "p", Type = "stickies", Data = "2|Plain note\nsecond line" };
                var kept = new StickyEditor(plain);
                string paper, text, format;
                DeskArt.StickyRead(item, out paper, out text, out format);
                bool round = RichText.Load(text, format).Format() == format;
                File.WriteAllText(Path.Combine(dir, "result.txt"), "old " + before + "; round trip " + round + "; plain untouched " + (plain.Data == "2|Plain note\nsecond line") + "\r\n" + item.Data);
                foreach (var shot in new[] { Tuple.Create(e, "rich", "0"), Tuple.Create(e, "dark", "#1F3D66"), Tuple.Create(kept, "plain", "2") })
                {
                    DeskArt.StickyRead(shot.Item1.Item, out paper, out text, out format);
                    DeskArt.StickyStore(shot.Item1.Item, shot.Item3, text, format, false);
                    DeskArt.Sticky = shot.Item1;
                    using (var bmp = new Bitmap(520, 560))
                    {
                        using (Graphics g = Graphics.FromImage(bmp)) DeskArt.Detail(g, shot.Item1.Item, new RectangleF(0, 0, 520, 560), new List<KeyValuePair<RectangleF, Action>>());
                        bmp.Save(Path.Combine(dir, shot.Item2 + ".png"));
                    }
                }
                using (var bmp = new Bitmap(344, 344))
                {
                    using (Graphics g = Graphics.FromImage(bmp)) DeskArt.Draw(g, item, new RectangleF(0, 0, 344, 344), new List<KeyValuePair<RectangleF, Action>>());
                    bmp.Save(Path.Combine(dir, "tile.png"));
                }
                return 0;
            }
            catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString()); return 1; }
        }
    }
}
