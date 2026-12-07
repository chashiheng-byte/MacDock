// The "Applications panel" Launchpad style (macOS 27 Spotlight app browser): a centred glass panel with a title header,
// category chips, a grid split into category sections (or a list) and a "..." view menu. "Classic" keeps the old layout.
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
        public static bool PanelStyle { get { return StyleName == "panel"; } }
        static bool ListSetting { get { return SetCfg.Get("launchpad-view") == "list"; } }

        readonly bool panelStyle = PanelStyle; // fixed for this window; a changed setting rebuilds the hidden spare

        // Reference screenshots are 1600 x 1041: every panel measure is in those units.
        float S { get { return Math.Max(1f, Math.Min(Height / 1041f, Width / 1000f)); } }
        int Px(float v) { return (int)Math.Round(v * S); }

        bool ListView { get { return panelStyle && (search.Length > 0 || ListSetting); } }
        bool Sectioned { get { return panelStyle && search.Length == 0 && openFolder == null && category == "All"; } }
        bool LightPanel { get { return false; } } // unified Dock-style translucent frosted glass in both light and dark themes
        Color PanelText { get { return Color.FromArgb(250, 246, 248, 255); } }
        Color PanelMuted { get { return Color.FromArgb(175, 224, 228, 240); } }
        int PanelRadius { get { return panelStyle ? Px(28) : 28; } }

        Font nameFont, chipFont, headFont;
        static Font PixelFont(float px, Weight weight)
        {
            float dpi;
            using (var b = new Bitmap(1, 1)) dpi = b.VerticalResolution;
            return Typography.Text(px * 72f / Math.Max(72f, dpi), weight);
        }
        Font NameFont { get { return !panelStyle ? titleFont : nameFont ?? (nameFont = PixelFont(13.2f * S, Weight.Regular)); } }
        Font ChipFont { get { return !panelStyle ? titleFont : chipFont ?? (chipFont = PixelFont(13.5f * S, Weight.Medium)); } }
        Font HeadFont { get { return headFont ?? (headFont = PixelFont(16.5f * S, Weight.Regular)); } }

        Rectangle HeaderRect { get { Rectangle pn = PanelRect; return new Rectangle(pn.Left, pn.Top, pn.Width, Px(68)); } }
        Rectangle SearchBoxRect { get { Rectangle h = HeaderRect; int padX = Px(22), bh = Px(40); return new Rectangle(h.Left + padX, h.Top + (h.Height - bh) / 2 + Px(2), SortRect.Left - h.Left - padX - Px(12), bh); } }

        // ---------- sections and layout ----------

        readonly List<int> dividers = new List<int>(); // grid-space y of the lines between sections

        static int CategoryIndex(Tile t)
        {
            int i = Array.IndexOf(PanelCategories, AppCategories.Of(t.Target, t.Name));
            return i < 0 ? PanelCategories.Length : i;
        }

        // Rows break at every section: pinned apps, folders, then one section per category.
        int SectionOf(Tile t) { return t.PinRow ? 0 : !Sectioned ? 1 : t.Folder != null ? 1 : 2 + CategoryIndex(t); }

        void ArrangeSections()
        {
            if (!Sectioned) return;
            tiles = tiles.OrderBy(t => SectionOf(t)).ToList(); // stable: the sort order holds inside each section
        }

        void LayoutPanelTiles()
        {
            Rectangle area = ContentArea;
            bool list = ListView;
            int width = list ? PanelRect.Width - Px(36) : PanelRect.Width - Px(44);
            int left = list ? PanelRect.Left + Px(18) : PanelRect.Left + Px(22);
            columns = list ? 1 : 7;
            int cw = width / columns, ch = Px(list ? 48 : 112), icon = Px(list ? 32 : 66), gap = Px(20);
            dividers.Clear();
            pinBand = Rectangle.Empty;
            int y = area.Top, col = 0, section = int.MinValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                Tile t = tiles[i];
                int s = SectionOf(t);
                if (s != section)
                {
                    if (section != int.MinValue)
                    {
                        if (col > 0) y += ch;
                        col = 0;
                        dividers.Add(y + gap / 2);
                        y += gap;
                    }
                    section = s;
                }
                t.Rect = new Rectangle(left + col * cw, y, cw, ch);
                if (list)
                {
                    t.IconRect = new Rectangle(t.Rect.Left + Px(12), t.Rect.Top + (ch - icon) / 2, icon, icon);
                    t.AddRect = new Rectangle(t.Rect.Right - Px(12) - 26, t.Rect.Top + (ch - 26) / 2, 26, 26);
                }
                else
                {
                    t.IconRect = new Rectangle(t.Rect.Left + (cw - icon) / 2, t.Rect.Top + Px(12), icon, icon);
                    t.AddRect = new Rectangle(t.IconRect.Right - 12, t.IconRect.Top - 8, 26, 26);
                }
                if (t.PinRow) pinBand = pinBand.IsEmpty ? t.Rect : Rectangle.Union(pinBand, t.Rect);
                if (++col >= columns) { col = 0; y += ch; }
            }
            if (col > 0) y += ch;
            if (!pinBand.IsEmpty) pinBand = new Rectangle(left, pinBand.Top, width, pinBand.Height);
            maxScroll = Math.Max(0, y - area.Top - area.Height + Px(12));
            scrollGoal = Math.Max(0, Math.Min(maxScroll, scrollGoal));
        }

        // Up / down in the panel: the nearest tile in the next row, since sections leave rows part-filled.
        int Below(int from, int dir)
        {
            Rectangle r = tiles[from].Rect;
            int best = from; long score = long.MaxValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                int dy = (tiles[i].Rect.Top - r.Top) * dir;
                if (dy <= 0) continue;
                long v = dy * 100000L + Math.Abs(tiles[i].Rect.Left - r.Left);
                if (v < score) { score = v; best = i; }
            }
            return best;
        }

        // ---------- drawing ----------

        void PaintPanelTile(Graphics g, Tile t, Rectangle cell, Rectangle icon, StringFormat format, Brush white)
        {
            string shown = Typography.Safe(t.Label);
            if (t.Edit != null) // a field behind the name being typed
                using (var field = Layered.RoundedRect(ListView ? new Rectangle(icon.Right + Px(12), cell.Top + Px(8), Px(300), cell.Height - Px(16)) : new Rectangle(cell.Left + Px(2), icon.Bottom + Px(3), cell.Width - Px(4), Px(24)), Px(6)))
                using (var fill = new SolidBrush(renameAll ? Color.FromArgb(230, 10, 110, 230) : Color.FromArgb(170, 0, 0, 0)))
                    g.FillPath(fill, field);
            Font font = Typography.FontFor(NameFont, shown);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            if (!ListView)
            {
                format.Alignment = StringAlignment.Center; format.LineAlignment = StringAlignment.Near;
                g.DrawStringAA(shown, font, white, new Rectangle(cell.Left + Px(4), icon.Bottom + Px(6), cell.Width - Px(8), Px(22)), format);
                return;
            }
            format.Alignment = StringAlignment.Near; format.LineAlignment = StringAlignment.Center;
            int x = icon.Right + Px(18), side = Px(230);
            g.DrawStringAA(shown, font, white, new Rectangle(x, cell.Top, cell.Right - x - side, cell.Height), format);
            string kind = t.Folder != null ? "Folder" : t.IsFile ? "File" : AppCategories.Of(t.Target, t.Name);
            using (var dim = new SolidBrush(PanelMuted))
            {
                format.Alignment = StringAlignment.Far;
                g.DrawStringAA(kind, Typography.FontFor(NameFont, kind), dim, new Rectangle(cell.Right - side, cell.Top, side - Px(48), cell.Height), format);
            }
        }

        void FillPanelGlass(Graphics g, Rectangle pn)
        {
            using (GraphicsPath p = Layered.RoundedRect(pn, PanelRadius))
            {
                if (deskBlur != null) using (var blurred = new TextureBrush(deskBlur, WrapMode.Clamp)) g.FillPath(blurred, p);
                // Same liquid frosted glass recipe as the Dock pill (MacDock.cs DrawDock).
                Color baseFill = deskBlur != null || LiveBlur.On
                    ? PanelTint
                    : Color.FromArgb(228, 34, 40, 52);
                using (var tint = new SolidBrush(baseFill)) g.FillPath(tint, p);
                using (var sheen = new LinearGradientBrush(pn, Color.FromArgb(38, 255, 255, 255), Color.FromArgb(8, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillPath(sheen, p);
            }
        }

        // Same frosted glass rim as the Dock pill.
        void DrawRim(Graphics g)
        {
            Rectangle pn = PanelRect;
            int radius = panelStyle ? PanelRadius : 28;
            if (GlassRim.Around(g, pn, radius, 1f, panelStyle ? S : 1f)) return;
            var rf = new RectangleF(pn.Left + 0.5f, pn.Top + 0.5f, pn.Width - 1f, pn.Height - 1f);
            using (GraphicsPath rp = Layered.RoundedRect(rf, radius))
            using (var rimBrush = new LinearGradientBrush(pn, Color.FromArgb(96, 255, 255, 255), Color.FromArgb(28, 255, 255, 255), LinearGradientMode.Vertical))
            using (var rim = new Pen(rimBrush, 1f))
                g.DrawPath(rim, rp);
        }

        // Refined Spotlight-style frosted search pill + circular "..." action button.
        void DrawPanelHeader(Graphics g)
        {
            Rectangle h = HeaderRect;
            Rectangle box = SearchBoxRect;
            float s = S, cy = box.Top + box.Height / 2f;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool empty = search.Length == 0;

            // Search capsule plate.
            using (GraphicsPath bp = Layered.RoundedRect(box, box.Height / 2f))
            {
                Color pillBg = LightPanel
                    ? (empty ? Color.FromArgb(158, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255))
                    : (empty ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(38, 255, 255, 255));
                Color pillRim = LightPanel
                    ? (empty ? Color.FromArgb(28, 20, 26, 40) : Color.FromArgb(145, 10, 132, 255))
                    : (empty ? Color.FromArgb(42, 255, 255, 255) : Color.FromArgb(150, 10, 132, 255));
                using (var fill = new SolidBrush(pillBg)) g.FillPath(fill, bp);
                using (var rim = new Pen(pillRim, empty ? 1f : 1.35f)) g.DrawPath(rim, bp);
            }

            // Magnifier icon inside the left side of the search pill.
            float gx = box.Left + 21f * s;
            Color glyphColor = !empty
                ? Color.FromArgb(255, 10, 132, 255)
                : (LightPanel ? Color.FromArgb(150, 56, 62, 78) : Color.FromArgb(180, 230, 236, 250));
            using (var pen = new Pen(glyphColor, 1.9f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                float r = 6.2f * s;
                g.DrawEllipse(pen, gx - r, cy - r - 0.8f * s, r * 2f, r * 2f);
                g.DrawLine(pen, gx + r * 0.72f, cy + r * 0.72f - 0.8f * s, gx + r * 1.45f, cy + r * 1.45f - 0.8f * s);
            }

            int tx = box.Left + Px(40), right = box.Right - Px(14);
            string shown = empty ? AppLanguage.Text("Search Applications...") : Typography.Safe(search);
            Font font = Typography.FontFor(HeadFont, shown);
            var line = new RectangleF(tx, box.Top, Math.Max(20, right - tx), box.Height);
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
            using (var ink = new SolidBrush(empty ? PanelMuted : PanelText))
            {
                fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                g.DrawStringAA(shown, font, ink, line, fmt);
                float typed = empty ? 0 : Math.Min(line.Width, g.MeasureString(shown, font, 2000, fmt).Width);
                caretBox = box; caretCx = tx + typed + (empty ? 0 : 1.5f);
                caretRect = Rectangle.Intersect(new Rectangle((int)caretCx - 6, box.Top + Px(8), 12, box.Height - Px(16)), new Rectangle(0, 0, surface.Width, surface.Height));
                Tile top = !empty && tiles.Count > 0 ? tiles[Math.Max(0, Math.Min(tiles.Count - 1, selected))] : null;
                if (top != null)
                {
                    string name = Typography.Safe(top.Shown);
                    bool prefix = name.StartsWith(shown, StringComparison.CurrentCultureIgnoreCase);
                    string rest = (prefix ? name.Substring(shown.Length) : " – " + name) + " — " + AppLanguage.Text("Open");
                    Font rf = Typography.FontFor(HeadFont, rest);
                    float x = tx + typed + 4 * s, w = Math.Min(right - Px(34) - x, g.MeasureString(rest, rf, 2000, fmt).Width);
                    if (w > 24 * s)
                    {
                        using (GraphicsPath p = Layered.RoundedRect(new RectangleF(x, cy - 12 * s, w + 10 * s, 24 * s), 7 * s))
                        using (var plate = new SolidBrush(LightPanel ? Color.FromArgb(20, 10, 132, 255) : Color.FromArgb(46, 255, 255, 255)))
                            g.FillPath(plate, p);
                        fmt.Trimming = StringTrimming.EllipsisCharacter;
                        using (var dim = new SolidBrush(PanelMuted))
                            g.DrawStringAA(rest, rf, dim, new RectangleF(x + 5 * s, box.Top, w + 2, box.Height), fmt);
                    }
                    if (top.Icon == null) CachedIcon(top);
                    if (top.Icon != null) g.DrawImage(IconGlass.Of(top.Icon), box.Right - Px(32), (int)(cy - 12 * s), Px(24), Px(24));
                }
            }

            // Circular frosted "..." button on the right of the search pill.
            Rectangle dots = SortRect;
            using (var btnFill = new SolidBrush(LightPanel ? Color.FromArgb(18, 20, 26, 40) : Color.FromArgb(28, 255, 255, 255)))
            using (var btnRim = new Pen(LightPanel ? Color.FromArgb(24, 20, 26, 40) : Color.FromArgb(40, 255, 255, 255), 1f))
            {
                g.FillEllipse(btnFill, dots);
                g.DrawEllipse(btnRim, dots);
            }
            float d = 3.8f * s, mx = dots.Left + dots.Width / 2f, my = dots.Top + dots.Height / 2f;
            using (var b = new SolidBrush(LightPanel ? Color.FromArgb(190, 44, 50, 66) : Color.FromArgb(220, 255, 255, 255)))
                for (int i = -1; i <= 1; i++) g.FillEllipse(b, mx + i * 6.5f * s - d / 2, my - d / 2, d, d);

            try { if (caretPatch != null) caretPatch.Dispose(); caretPatch = caretRect.Width > 0 && caretRect.Height > 0 ? surface.Bitmap.Clone(caretRect, System.Drawing.Imaging.PixelFormat.Format32bppPArgb) : null; } catch { caretPatch = null; }
            DrawCaretMark(g, caretBox, caretCx);
            g.SmoothingMode = old;
        }

        static void CachedIcon(Tile t)
        {
            if (t.Target != null) lock (tileIconCache) tileIconCache.TryGetValue(t.Target, out t.Icon);
        }

        // ---------- the "..." menu ----------

        void ShowViewMenu()
        {
            if (tileMenu != null) tileMenu.Close();
            bool list = ListSetting;
            string mode = LaunchpadOrder.Mode;
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item("View content as", null, null),
                new MenuEntry { Text = "Grid", Action = () => SetView("grid"), Checked = !list },
                new MenuEntry { Text = "List", Action = () => SetView("list"), Checked = list },
                MenuEntry.Sep(),
                MenuEntry.Item("Sort by", null, null),
                new MenuEntry { Text = "Name A–Z", Action = () => SetSort("name-asc"), Checked = mode == "name-asc" },
                new MenuEntry { Text = "Name Z–A", Action = () => SetSort("name-desc"), Checked = mode == "name-desc" },
                new MenuEntry { Text = "Newest first", Action = () => SetSort("date-new"), Checked = mode == "date-new" },
                new MenuEntry { Text = "Oldest first", Action = () => SetSort("date-old"), Checked = mode == "date-old" },
                new MenuEntry { Text = "Custom order", Action = () => SetSort("custom"), Checked = mode == "custom" }
            };
            Rectangle r = SortRect;
            MenuPopup menu = null;
            menu = new MenuPopup(entries, PointToScreen(new Point(r.Right - Px(130), r.Bottom + 4)), 0, () =>
            {
                if (tileMenu == menu) tileMenu = null;
                try { BeginInvoke(new Action(() => { if (!closing && !IsDisposed && tileMenu == null) { WinUtil.Focus(Handle); Activate(); } })); }
                catch { }
            });
            tileMenu = menu;
            menu.Show();
        }

        void SetView(string view)
        {
            SetCfg.Set("launchpad-view", view, false);
            selected = -1; hover = -1;
            scroll = new Spring(0); scrollGoal = 0;
            LayoutAll();
            lastStaticKey = int.MinValue; dirty = true;
            Kick();
        }

        void SetAppCategory(Tile t, string next)
        {
            AppCategories.Set(t.Target, next);
            selected = -1; hover = -1;
            ApplyFilter(); LayoutAll();
            lastStaticKey = int.MinValue; dirty = true;
            Kick();
        }

        // Open: a short rise on the ease-out curve, no overshoot. Close: drops away a few pixels.
        int SpringRise()
        {
            if (!panelStyle || prog >= 1 || Motion.Reduced) return 0;
            if (closing) return (int)Math.Round((1 - prog) * Px(8));
            double left = (1 - prog) * (1 - prog) * (1 - prog);
            return (int)Math.Round(left * Px(18));
        }
    }

    // Which category each app belongs to: the user's choice (launchpad-categories.txt, next to the exe), otherwise a
    // built-in guess from the app's name.
    static class AppCategories
    {
        static readonly Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> guessed = new Dictionary<string, string>(StringComparer.Ordinal);
        static bool loaded;

        static string FilePath { get { return AppPaths.Setting("launchpad-categories.txt"); } }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!System.IO.File.Exists(FilePath)) return;
                foreach (string line in System.IO.File.ReadAllLines(FilePath))
                {
                    int tab = line.IndexOf('\t');
                    if (tab > 0 && tab < line.Length - 1) map[line.Substring(tab + 1)] = line.Substring(0, tab);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static string Of(string target, string name)
        {
            Load();
            string c;
            if (target != null && map.TryGetValue(target, out c)) return c;
            string key = name ?? "";
            if (!guessed.TryGetValue(key, out c)) guessed[key] = c = MissionControl.Categorize(key);
            return c;
        }

        // null goes back to the built-in guess.
        public static void Set(string target, string category)
        {
            Load();
            if (target == null) return;
            if (category == null) map.Remove(target); else map[target] = category;
            try { System.IO.File.WriteAllLines(FilePath, map.Select(kv => kv.Value + "\t" + kv.Key).ToArray()); }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
