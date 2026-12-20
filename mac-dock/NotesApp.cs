// The Notes app: a macOS Notes-style window over the same notes the widgets and the Island show (QuickNotes,
// quick-notes.json) and the desktop sticky notes, edited with the sticky note's own editor (StickyEditor).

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
        public static List<DeskItem> StickyNotes()
        {
            var list = new List<DeskItem>();
            if (file == null) return list;
            foreach (DeskItem i in file.Widgets)
                foreach (DeskItem c in i.Cards ?? new List<DeskItem> { i })
                    if (c.Type == "stickies") list.Add(c);
            return list;
        }
    }

    sealed partial class NotesApp : MacWindow, ITouchGestures
    {
        public const string Target = ShellIcons.AppsFolderPrefix + "macdock:notes";
        public static bool Enabled { get { return SetCfg.GetBool("notes-app", true); } }

        static NotesApp inst;
        public static void OpenWindow()
        {
            if (!Enabled) return;
            if (inst == null || inst.IsDisposed) inst = new NotesApp();
            if (!inst.Visible) inst.Show();
            if (inst.WindowState == FormWindowState.Minimized) inst.WindowState = FormWindowState.Normal;
            WinUtil.Focus(inst.Handle);
        }

        public static Bitmap AppIcon(int size)
        {
            var b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float m = size * 0.08f, w = size - 2 * m;
                var r = new RectangleF(m, m, w, w);
                using (GraphicsPath p = Layered.RoundedRect(r, w * 0.23f))
                {
                    g.FillPath(Brushes.White, p);
                    g.SetClip(p);
                    using (var top = new LinearGradientBrush(new RectangleF(m, m, w, w * 0.28f), Color.FromArgb(255, 222, 70), Color.FromArgb(250, 190, 20), 90f)) g.FillRectangle(top, m, m, w, w * 0.27f);
                }
                using (var pen = new Pen(Color.FromArgb(200, 200, 204), size * 0.022f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    for (int i = 0; i < 4; i++) g.DrawLine(pen, m + w * 0.14f, m + w * (0.43f + i * 0.14f), m + w * (i == 3 ? 0.6f : 0.86f), m + w * (0.43f + i * 0.14f));
            }
            return b;
        }

        // ---------- state ----------
        sealed class Entry { public string Key, Title, Preview; public bool Pinned; public DateTime When; }
        static string Group(Entry e)
        {
            if (e.Pinned) return "Pinned";
            double days = (DateTime.Today - e.When.ToLocalTime().Date).TotalDays;
            return days <= 0 ? "Today" : days <= 1 ? "Yesterday" : days <= 7 ? "Previous 7 Days" : days <= 30 ? "Previous 30 Days" : e.When.ToLocalTime().ToString("yyyy");
        }
        int contentHeight;
        static List<string> Tags()
        {
            return QuickNotes.All.SelectMany(n => System.Text.RegularExpressions.Regex.Matches(n.Text, @"(?<![\w#])#[\p{L}\p{Nd}_-]+").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value.ToLowerInvariant())).Distinct().OrderBy(t => t).ToList();
        }
        sealed class Hot { public Rectangle R; public string Id; public Action Click, Menu; }

        const string All = "all", Loose = "quick", Stickies = "sticky", Deleted = "deleted";
        string folder = All, selected, fresh, hover = "", signature = "";
        List<Entry> entries = new List<Entry>();
        readonly List<Hot> hots = new List<Hot>();
        Rubber rubber;
        StickyEditor editor;
        DeskItem page;
        int listScroll;
        SmoothScroll smooth;
        bool selecting;
        OverlayScrollbar listBar;
        readonly TextBox search = new TextBox { BorderStyle = BorderStyle.None };
        VsyncDriver glide;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 265 };

        int Side { get { return P(196); } }
        int ListW { get { return P(236); } }
        int Bar { get { return P(48); } }
        int RowH { get { return P(62); } }
        Rectangle ListArea { get { return new Rectangle(Side, Bar, ListW, Math.Max(0, ClientSize.Height - Bar)); } }
        Rectangle PageArea { get { return new Rectangle(Side + ListW, Bar, Math.Max(0, ClientSize.Width - Side - ListW), Math.Max(0, ClientSize.Height - Bar)); } }

        NotesApp() : base(Target)
        {
            Text = AppLanguage.Text("Notes");
            AutoScaleMode = AutoScaleMode.None;
            MinimumSize = new Size(P(852), P(460));
            Size = new Size(P(964), P(620));
            search.Font = Typography.Secondary();
            search.TextChanged += (s, e) => { listScroll = 0; Reload(); };
            Controls.Add(search);
            SearchCaret.Attach(search);
            Reskin();
            NoteItem now = QuickNotes.Current;
            Reload();
            Select(now != null ? "n:" + now.Id : entries.Count > 0 ? entries[0].Key : null);
            Arrange();
            listBar = Scroller(() => contentHeight + P(8), () => ListArea.Height, () => listScroll, v => listScroll = v);
            Place(listBar, ListArea);
            tick.Tick += (s, e) => { Watch(); Invalidate(PageArea); };
            tick.Start();
        }

        protected override void Reskin()
        {
            search.BackColor = Theme.Light ? Color.FromArgb(232, 232, 236) : Color.FromArgb(56, 56, 60);
            search.ForeColor = Ink;
        }

        protected override void Arrange()
        {
            Place(listBar, ListArea);
            search.SetBounds(Side + P(34), P(10) + (P(28) - search.Height) / 2, ListW - P(50), search.Height);
            if (editor != null)
            {
                Rectangle a = PageArea;
                float k = S * textZoom;
                editor.Area = new RectangleF((a.X + P(34)) / k, (a.Y + P(34)) / k, Math.Max(80, (a.Width - P(60)) / k), Math.Max(40, (a.Height - P(46)) / k));
                editor.TextPx = 15;
            }
        }

        // ---------- the notes ----------
        static string[] Lines(string text) { return (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray(); }

        static Entry Make(string key, string text, DateTime when, bool pinned)
        {
            string[] l = Lines(text);
            return new Entry { Key = key, Title = l.Length > 0 ? l[0] : "New Note", Preview = l.Length > 1 ? l[1] : "No additional text", When = when, Pinned = pinned };
        }

        static string StickyText_(DeskItem i) { string paper, text, format; DeskArt.StickyRead(i, out paper, out text, out format); return text; }

        string Signature()
        {
            return string.Join("|", QuickNotes.All.Select(n => n.Id + n.Modified.Ticks + n.Pinned + n.Folder).ToArray()) + "#" + string.Join("|", QuickNotes.Folders.ToArray()) + "#" + QuickNotes.Trash.Count
                + "#" + string.Join("|", DeskWidgets.StickyNotes().Select(i => i.Id + i.Data).ToArray());
        }

        void Reload()
        {
            string q = search.Text.Trim();
            var list = new List<Entry>();
            if (folder == Stickies)
            {
                foreach (DeskItem i in DeskWidgets.StickyNotes())
                {
                    string t = StickyText_(i);
                    if (q.Length == 0 || t.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) list.Add(Make("s:" + i.Id, t, DateTime.MinValue, false));
                }
            }
            else if (folder == Deleted)
            {
                foreach (NoteItem n in QuickNotes.Trash.OrderByDescending(x => x.Deleted))
                    if (q.Length == 0 || n.Text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) list.Add(Make("t:" + n.Id, n.Text, n.Deleted, false));
            }
            else
            {
                foreach (NoteItem n in QuickNotes.All)
                    if ((folder.StartsWith("#") && n.Text.IndexOf(folder, StringComparison.OrdinalIgnoreCase) >= 0 || folder == All || folder == Loose && n.Folder.Length == 0 || n.Folder == folder) && (q.Length == 0 || n.Text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0))
                        list.Add(Make("n:" + n.Id, n.Text, n.Modified, n.Pinned));
                list = list.OrderByDescending(e => e.Pinned).ThenByDescending(e => e.When).ToList();
            }
            entries = list;
            signature = Signature();
            ClampList();
            Invalidate();
        }

        // Notes changed on a widget or the Island while this window is open.
        void Watch()
        {
            try
            {
                if (Signature() == signature) return;
                Reload();
                string data = DataOf(selected);
                if (data == null) Select(entries.Count > 0 ? entries[0].Key : null);
                else if (page != null && selected.StartsWith("n:")) page.Data = data;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static NoteItem NoteOf(string key) { return key != null && key.StartsWith("n:") ? QuickNotes.Find(key.Substring(2)) : null; }

        static string DataOf(string key)
        {
            if (key == null) return null;
            if (key.StartsWith("t:")) { NoteItem gone = QuickNotes.Trash.Find(x => x.Id == key.Substring(2)); return gone == null ? null : gone.Text; }
            if (key.StartsWith("s:")) { DeskItem i = DeskWidgets.StickyNotes().Find(x => x.Id == key.Substring(2)); return i == null ? null : i.Data ?? ""; }
            NoteItem n = NoteOf(key);
            return n == null ? null : "0|" + n.Text.Replace("\r\n", "\n") + (n.Format.Length > 0 ? "\u0002" + n.Format : "");
        }

        void Select(string key)
        {
            if (fresh != null && "n:" + fresh != key)
            {
                NoteItem empty = QuickNotes.Find(fresh); fresh = null;
                if (empty != null && empty.Text.Trim().Length == 0) { QuickNotes.Remove(empty); Reload(); }
            }
            if (editor != null) { editor.Dispose(); editor = null; }
            selected = key; page = null;
            if (key != null && key.StartsWith("s:"))
            {
                page = DeskWidgets.StickyNotes().Find(x => x.Id == key.Substring(2));
                if (page != null) editor = new StickyEditor(page);
            }
            else if (NoteOf(key) != null)
            {
                string id = key.Substring(2);
                QuickNotes.Select(QuickNotes.Find(id)); // the widgets and the Island show the note in hand
                page = new DeskItem { Id = id, Type = "stickies", Data = DataOf(key) };
                editor = new StickyEditor(page);
                editor.Store = (text, format) =>
                {
                    NoteItem n = QuickNotes.Find(id);
                    if (n != null) { QuickNotes.WriteRich(n, text, format); Reload(); }
                };
            }
            Arrange(); Invalidate();
        }

        void NewNote()
        {
            Cross();
            if (folder == Stickies || folder == Deleted) folder = All;
            search.Text = "";
            NoteItem n = QuickNotes.Create();
            if (folder.StartsWith("#")) folder = All;
            if (folder != All && folder != Loose) QuickNotes.Move(n, folder);
            fresh = null;
            Reload(); Select("n:" + n.Id);
            fresh = n.Id; listScroll = 0;
            ActiveControl = null;
        }

        void Delete()
        {
            Cross();
            NoteItem n = NoteOf(selected);
            if (n == null) return;
            QuickNotes.Remove(n); // it can be recovered from Recently Deleted, so no question, as on the Mac
            Reload();
            Select(entries.Count > 0 ? entries[0].Key : null);
        }

        void NewFolder()
        {
            string name = MacSheet.Show(this, "New Folder", "", "Create", "New Folder");
            if (name == null || (name = name.Trim()).Length == 0 || name == All || name == Loose || name == Stickies || name == Deleted) return;
            QuickNotes.AddFolder(name); Pick(name);
        }

        void RenameFolder(string from)
        {
            string to = MacSheet.Show(this, "Rename Folder", "", "Rename", from);
            if (to == null || (to = to.Trim()).Length == 0 || to == All || to == Loose || to == Stickies || to == Deleted) return;
            QuickNotes.RenameFolder(from, to); Pick(to);
        }

        void Duplicate(string id)
        {
            NoteItem n = QuickNotes.Find(id);
            if (n == null) return;
            string text = n.Text, format = n.Format, into = n.Folder;
            NoteItem copy = QuickNotes.Create();
            QuickNotes.Move(copy, into);
            QuickNotes.WriteRich(copy, text.Replace("\r\n", "\n"), format);
            Reload(); Select("n:" + copy.Id);
        }

        void TrashMenu(string key)
        {
            string id = key.Substring(2);
            ShowMenu(new List<MenuEntry>
            {
                Row("Recover", () => { QuickNotes.Recover(id); Pick(All); Select("n:" + id); }),
                Row("Delete Immediately", () =>
                {
                    if (MacSheet.Show(this, "Delete this note forever?", "This cannot be undone.", "Delete", null, true) == null) return;
                    QuickNotes.Purge(id); Reload(); Select(entries.Count > 0 ? entries[0].Key : null);
                })
            }, Cursor.Position);
        }

        void Pick(string f)
        {
            folder = f; listScroll = 0; Reload();
            if (!entries.Any(e => e.Key == selected)) Select(entries.Count > 0 ? entries[0].Key : null);
        }

        void MoveMenu(Point at)
        {
            NoteItem n = NoteOf(selected);
            if (n == null) return;
            string id = n.Id;
            ShowMenu(new[] { "" }.Concat(QuickNotes.Folders).Select(to => Row(to.Length == 0 ? "Quick Notes" : to, n.Folder == to ? (Action)null : () =>
            {
                NoteItem x = QuickNotes.Find(id); if (x != null) { QuickNotes.Move(x, to); Reload(); }
            })).ToList(), PointToScreen(at));
        }

        void NoteMenu(string key)
        {
            Select(key);
            NoteItem n = NoteOf(key);
            if (n == null) return;
            Point at = PointToClient(Cursor.Position);
            ShowMenu(new List<MenuEntry>
            {
                Row(n.Pinned ? "Unpin Note" : "Pin Note", () => { QuickNotes.TogglePin(n.Id); Reload(); }),
                Row("Move to…", () => MoveMenu(at)),
                Row("Duplicate", () => Duplicate(n.Id)),
                Row("Copy Text", () => { if (n.Text.Length > 0) try { Clipboard.SetText(n.Text); } catch (Exception ex) { Program.Log(ex); } }),
                Row("Share…", () => ShareMenu(PointToScreen(at))),
                MenuEntry.Sep(),
                Row("Delete", Delete)
            }, Cursor.Position);
        }

        // ---------- input ----------
        void ClampList() { listScroll = Math.Max(0, Math.Min(listScroll, contentHeight - ListArea.Height + P(8))); }

        Hot At(Point p) { return hots.LastOrDefault(h => h.R.Contains(p)); }
        PointF Logical(Point p) { return new PointF(p.X / (S * textZoom), p.Y / (S * textZoom)); }

        float textZoom = 1; // the page only, for as long as the window lives
        ZoomFeel feel;
        ZoomFeel Feel { get { return feel ?? (feel = new ZoomFeel(this, 0.75f, 2.5f, () => textZoom, z => { textZoom = z; Arrange(); Invalidate(PageArea); })); } }
        public void SmartZoom() { if (editor != null) Feel.GlideTo(Math.Abs(textZoom - 1) < 0.04f ? 1.5f : 1); }
        public void Spin(double degrees) { }
        public void SpinEnd() { }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Hot h = At(e.Location);
            if (h != null)
            {
                ActiveControl = null;
                if (e.Button == MouseButtons.Left && h.Click != null) Arm(h.R, h.Click);
                else if (e.Button == MouseButtons.Right && h.Menu != null) h.Menu();
                return;
            }
            if (editor != null && e.Button == MouseButtons.Left && PageArea.Contains(e.Location))
            {
                ActiveControl = null;
                selecting = true;
                editor.Down(Logical(e.Location), e.Clicks, (ModifierKeys & Keys.Shift) != 0);
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (selecting && editor != null) { if (editor.Drag(Logical(e.Location))) Invalidate(PageArea); return; }
            Hot h = At(e.Location);
            string id = h == null ? "" : h.Id;
            Cursor = h == null && editor != null && PageArea.Contains(e.Location) ? Cursors.IBeam : Cursors.Default;
            if (id != hover) { hover = id; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); selecting = false; if (editor != null) editor.Up(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != "") { hover = ""; Invalidate(); } }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if ((ModifierKeys & Keys.Control) != 0 && editor != null && PageArea.Contains(e.Location))
            {
                if (SetCfg.GetBool("gesture-zoom", true)) Feel.Wheel(e.Delta);
                return;
            }
            if (ListArea.Contains(e.Location)) (smooth ?? (smooth = new SmoothScroll(this, () => listScroll, v => listScroll = (int)Math.Round(v), () => contentHeight - ListArea.Height + P(8), () => ListArea.Height, () => { listBar.Poke(); Invalidate(); }))).Wheel(e.Delta, S * 0.6f);
            else if (editor != null && PageArea.Contains(e.Location)) { editor.Wheel(e.Delta, this, () => Invalidate(PageArea)); }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == (Keys.Control | Keys.N)) { NewNote(); return true; }
            if (keys == (Keys.Control | Keys.F)) { search.Focus(); search.SelectAll(); return true; }
            if (keys == (Keys.Control | Keys.W)) { Close(); return true; }
            if (search.Focused) { if (keys == Keys.Escape) { search.Text = ""; ActiveControl = null; return true; } return base.ProcessCmdKey(ref msg, keys); }
            if (editor != null && editor.Key(keys)) { Invalidate(PageArea); return true; }
            return base.ProcessCmdKey(ref msg, keys);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (search.Focused || editor == null) return;
            editor.Type(e.KeyChar); e.Handled = true; Invalidate(PageArea);
        }

        // ---------- painting ----------
        static Color Wash(int light, int dark) { return Theme.Light ? Color.FromArgb(light, 0, 0, 0) : Color.FromArgb(dark, 255, 255, 255); }

        void Pill(Graphics g, Rectangle r, Color c) { using (GraphicsPath p = Round(r, P(8))) using (var b = new SolidBrush(c)) g.FillPath(b, p); }

        void Hit(string id, Rectangle r, Action click, Action menu = null) { hots.Add(new Hot { Id = id, R = r, Click = click, Menu = menu }); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Back);
            hots.Clear();
            int w = ClientSize.Width, h = ClientSize.Height;
            Color soft = Theme.Light ? Color.FromArgb(120, 120, 126) : Color.FromArgb(150, 150, 156);
            Color line = Wash(24, 28), chosen = Theme.Light ? Color.FromArgb(255, 221, 130) : Color.FromArgb(120, 94, 24);
            using (var pen = new Pen(line)) { g.DrawLine(pen, Side, 0, Side, h); g.DrawLine(pen, Side + ListW, 0, Side + ListW, h); }

            // folders
            int y = P(12);
            var folders = new List<string[]> { new[] { All, "All Notes" }, new[] { Loose, "Quick Notes" } };
            folders.AddRange(QuickNotes.Folders.Select(f => new[] { f, f }));
            folders.Add(new[] { Stickies, "Sticky Notes" });
            folders.Add(new[] { Deleted, "Recently Deleted" });
            foreach (string[] f in folders)
            {
                string key = f[0];
                var r = new Rectangle(P(8), y, Side - P(16), P(30));
                if (folder == key) Pill(g, r, Wash(24, 34));
                // a folder, drawn in the SF Symbols manner
                using (var pen = new Pen(Color.FromArgb(235, 165, 0), 1.5f * S) { LineJoin = LineJoin.Round })
                    g.DrawPolygon(pen, new[] { new PointF(r.X + P(9), r.Y + P(9)), new PointF(r.X + P(14), r.Y + P(9)), new PointF(r.X + P(16), r.Y + P(11)), new PointF(r.X + P(24), r.Y + P(11)), new PointF(r.X + P(24), r.Y + P(21)), new PointF(r.X + P(9), r.Y + P(21)) });
                Say(g, f[1], Typography.Body(), Ink, new Rectangle(r.X + P(32), r.Y, r.Width - P(36), r.Height));
                bool own = key != All && key != Loose && key != Stickies && key != Deleted;
                Hit("f" + key, r, () => Pick(key), !own ? (Action)null : () =>
                {
                    ShowMenu(new List<MenuEntry> { Row("Rename Folder…", () => RenameFolder(key)), Row("Delete Folder (keeps its notes)", () => { QuickNotes.RemoveFolder(key); Pick(All); }) }, Cursor.Position);
                });
                y += P(32);
            }
            List<string> tags = Tags();
            if (tags.Count > 0 && y + P(60) < h - P(44))
            {
                Say(g, "Tags", Typography.Label(), soft, new Rectangle(P(16), y + P(6), Side - P(32), P(22)));
                y += P(30);
                foreach (string name in tags)
                {
                    string tag = name;
                    if (y + P(28) > h - P(44)) break;
                    var r = new Rectangle(P(8), y, Side - P(16), P(28));
                    if (folder == tag) Pill(g, r, Wash(24, 34));
                    Say(g, tag, Typography.Secondary(), Ink, new Rectangle(r.X + P(10), r.Y, r.Width - P(14), r.Height));
                    Hit("g" + tag, r, () => Pick(tag));
                    y += P(30);
                }
            }
            var add = new Rectangle(P(8), h - P(40), Side - P(16), P(30));
            Say(g, "+  New Folder", Typography.Secondary(), soft, new Rectangle(add.X + P(10), add.Y, add.Width - P(10), add.Height));
            Hit("newfolder", add, NewFolder);

            // search field
            var find = new Rectangle(Side + P(10), P(10), ListW - P(20), P(28));
            Pill(g, find, search.BackColor);
            using (var pen = new Pen(soft, 1.5f * S)) { g.DrawEllipse(pen, find.X + P(9), find.Y + P(8), P(9), P(9)); g.DrawLine(pen, find.X + P(17), find.Y + P(16), find.X + P(21), find.Y + P(20)); }

            // list
            g.SetClip(ListArea);
            y = ListArea.Y + P(2) - listScroll + (rubber == null ? 0 : rubber.Offset);
            string group = null;
            int top = y;
            foreach (Entry n in entries)
            {
                if (folder != Stickies && folder != Deleted && Group(n) != group)
                {
                    group = Group(n);
                    Say(g, group, Typography.Heading(), Ink, new Rectangle(Side + P(16), y, ListW - P(32), P(28)));
                    y += P(30);
                }
                var r = new Rectangle(Side + P(8), y, ListW - P(16), RowH - P(4));
                string key = n.Key;
                if (r.Bottom > ListArea.Y && r.Y < h)
                {
                    if (selected == key) Pill(g, r, chosen);
                    Say(g, (n.Pinned ? "• " : "") + n.Title, Typography.Heading(), Ink, new Rectangle(r.X + P(10), r.Y + P(6), r.Width - P(20), P(24)));
                    string when = n.When == DateTime.MinValue ? "" : n.When.ToLocalTime().Date == DateTime.Today ? n.When.ToLocalTime().ToString("t") : n.When.ToLocalTime().ToString("d");
                    Say(g, (when.Length > 0 ? when + "  " : "") + n.Preview, Typography.Secondary(), selected == key ? Ink : soft, new Rectangle(r.X + P(10), r.Y + P(31), r.Width - P(20), P(22)));
                    Rectangle seen = Rectangle.Intersect(r, ListArea);
                    if (seen.Height > 0) Hit(key, seen, () => Select(key), () => { if (key.StartsWith("t:")) { Select(key); TrashMenu(key); } else NoteMenu(key); });
                }
                y += RowH;
            }
            contentHeight = y - top;
            if (entries.Count == 0) Say(g, "No Notes", Typography.Body(), soft, new Rectangle(Side, ListArea.Y + P(20), ListW, P(30)), TextFormatFlags.HorizontalCenter);
            g.ResetClip();

            Toolbar(g, soft, line);

            PaintPress(g);
            Hot over = hover == "" || selecting ? null : At(PointToClient(Cursor.Position));
            PaintHover(g, over == null ? null : over.Id, over == null ? Rectangle.Empty : over.R);
            listBar.Sync();

            // the page
            if (editor == null && selected != null && selected.StartsWith("t:"))
            {
                string bodyText = Typography.Safe(DataOf(selected) ?? "");
                var oldHint = g.TextRenderingHint;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                TextRenderer.DrawText(g, bodyText, Typography.FontFor(Typography.Body(), bodyText), Rectangle.Inflate(PageArea, -P(30), -P(30)), soft, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                g.TextRenderingHint = oldHint;
                return;
            }
            if (editor == null) { Say(g, "Select a note, or press Ctrl+N.", Typography.Body(), soft, PageArea, TextFormatFlags.HorizontalCenter); return; }
            NoteItem open = NoteOf(selected);
            if (open != null) Say(g, open.Modified.ToLocalTime().ToString("f"), Typography.Secondary(), soft, new Rectangle(PageArea.X, PageArea.Y + P(4), PageArea.Width, P(22)), TextFormatFlags.HorizontalCenter);
            GraphicsState state = g.Save();
            g.ScaleTransform(S * textZoom, S * textZoom);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; // unhinted, as the layout measures: grid fitting under a scale is uneven
            editor.DrawPage(g, Ink, ContainsFocus && !search.Focused);
            if (editor.Gliding) { if (glide == null) { glide = new VsyncDriver(this, () => { if (IsDisposed) return; if (editor != null && editor.Gliding) Invalidate(PageArea); else glide.Sleep(); }); Disposed += (s, a) => glide.Dispose(); } glide.Wake(); }
            g.Restore(state);
            PaintCross(g);
        }

        // Notes text in ClearType, as in Settings (the window is opaque inside; its see-through is whole-window).
        static new void Say(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags extra = TextFormatFlags.Default)
        {
            if (string.IsNullOrEmpty(s)) return;
            s = AppLanguage.Text(s);
            s = Typography.Safe(s);
            var old = g.TextRenderingHint;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit; // GDI takes its smoothing from this
            TextRenderer.DrawText(g, s, Typography.FontFor(f, s), r, c, extra | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.PreserveGraphicsClipping);
            g.TextRenderingHint = old;
        }

        void Toolbar(Graphics g, Color soft, Color line)
        {
            int x = Side + ListW + P(10);
            bool note = NoteOf(selected) != null;
            foreach (string name in new[] { "new", "head", "bold", "italic", "underline", "check", "bullet", "number", "pin", "move", "delete", "share" })
            {
                string id = name;
                bool enabled = id == "new" || (id == "pin" || id == "move" || id == "delete" ? note : editor != null);
                var r = new Rectangle(x, P(9), P(30), P(30));
                bool on = enabled && editor != null && id != "new" && (id == "pin" ? NoteOf(selected) != null && NoteOf(selected).Pinned : editor.IsOn(id));
                if (on) Pill(g, r, Wash(30, 44));
                Glyph(g, id, r, enabled ? Ink : Color.FromArgb(80, soft));
                if (enabled) Hit("t" + id, r, () =>
                {
                    if (id == "new") NewNote();
                    else if (id == "pin") { QuickNotes.TogglePin(selected.Substring(2)); Reload(); }
                    else if (id == "move") MoveMenu(new Point(r.X, r.Bottom));
                    else if (id == "delete") Delete();
                    else if (id == "share") ShareMenu(PointToScreen(new Point(r.X, r.Bottom)));
                    else { editor.Command(id); Invalidate(); }
                });
                x += P(id == "new" || id == "number" ? 40 : 31);
            }
        }

        void Glyph(Graphics g, string id, Rectangle r, Color c)
        {
            GraphicsState state = g.Save();
            g.TranslateTransform(r.X, r.Y); g.ScaleTransform(S, S); // a 30 x 30 box
            using (var pen = new Pen(c, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var b = new SolidBrush(c))
            {
                if (id == "head" || id == "bold" || id == "italic" || id == "underline")
                {
                    string s = id == "head" ? "Aa" : id == "bold" ? "B" : id == "italic" ? "I" : "U";
                    using (Font f = Typography.Pixel(15, id == "bold" ? FontStyle.Bold : id == "italic" ? FontStyle.Italic : FontStyle.Regular, s))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
                        g.DrawStringAA(s, f, b, new RectangleF(0, id == "underline" ? -1 : 0, 30, 30), sf);
                    if (id == "underline") g.DrawLine(pen, 10, 24, 20, 24);
                }
                else if (id == "new") { g.DrawLines(pen, new[] { new PointF(16, 8), new PointF(7, 8), new PointF(7, 23), new PointF(22, 23), new PointF(22, 15) }); g.DrawLine(pen, 14, 17, 23, 7); }
                else if (id == "check" || id == "bullet" || id == "number")
                    for (int i = 0; i < 3; i++)
                    {
                        float y = 9 + i * 6;
                        g.DrawLine(pen, 14, y, 23, y);
                        if (id == "bullet") g.FillEllipse(b, 7, y - 1.6f, 3.2f, 3.2f);
                        else if (id == "check") g.DrawEllipse(pen, 6, y - 2.2f, 4.4f, 4.4f);
                        else g.DrawLine(pen, 9, y - 2, 9, y + 2);
                    }
                else if (id == "pin") { g.DrawPolygon(pen, new[] { new PointF(11, 7), new PointF(19, 7), new PointF(18, 14), new PointF(21, 17), new PointF(9, 17), new PointF(12, 14) }); g.DrawLine(pen, 15, 17, 15, 24); }
                else if (id == "move") g.DrawPolygon(pen, new[] { new PointF(6, 9), new PointF(12, 9), new PointF(14, 11), new PointF(24, 11), new PointF(24, 22), new PointF(6, 22) });
                else if (id == "share") { g.DrawLines(pen, new[] { new PointF(11, 12), new PointF(8, 12), new PointF(8, 24), new PointF(22, 24), new PointF(22, 12), new PointF(19, 12) }); g.DrawLine(pen, 15, 5, 15, 17); g.DrawLines(pen, new[] { new PointF(11, 9), new PointF(15, 5), new PointF(19, 9) }); }
                else if (id == "delete") { g.DrawLine(pen, 7, 10, 23, 10); g.DrawLine(pen, 12, 7, 18, 7); g.DrawLines(pen, new[] { new PointF(9, 10), new PointF(10, 23), new PointF(20, 23), new PointF(21, 10) }); }
            }
            g.Restore(state);
        }

        protected override void OnLeaving() { Select(null); }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (editor != null) { editor.Dispose(); editor = null; }
            tick.Dispose();
            if (inst == this) inst = null;
            base.OnFormClosed(e);
        }
    }
}
