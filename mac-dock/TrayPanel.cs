// Floating macOS-style glass grid panel for Windows background / notification-area tray icons.
// Clicking the top-bar chevron opens this panel directly underneath the menu bar instead of Windows' bottom flyout.
// Each tile lets the user launch/focus (left-click), open the app's native tray menu (right-click), or pin to the menu bar.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class GlassPanel
    {
        int trayHoverIndex = -1;
        bool trayHoverPin;
        int trayHeaderHover;   // 0 none, 1 refresh, 2 settings
        bool trayNativeHover;
        Rectangle trayRefreshRect, traySettingsRect, trayNativeRect;
        readonly List<Rectangle> trayCellRects = new List<Rectangle>();
        readonly List<Rectangle> trayPinRects = new List<Rectangle>();
        List<TrayItem> trayItems = new List<TrayItem>();

        public void TrayScanRefresh()
        {
            if (IsDisposed || closing) return;
            TrayIcons.Scan(() =>
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke(new Action(() => { if (!IsDisposed && !closing) SetRows(TrayRows()); }));
                }
                catch { }
            });
            SetRows(TrayRows());
        }

        public List<PanelRow> TrayRows()
        {
            trayItems = new List<TrayItem>(TrayIcons.Cached);
            bool scanning = TrayIcons.Scanning;
            int count = trayItems.Count;

            var list = new List<PanelRow>();

            // 1. Header row: title + badge on the left, Refresh & Settings circular icon buttons on the right.
            var headerRow = new PanelRow
            {
                Kind = RowKind.Custom,
                Tall = 34,
                Spin = scanning,
                Paint = (g, r, text, muted) => DrawTrayHeader(g, r, text, muted),
                PointerMove = p =>
                {
                    int next = trayRefreshRect.Contains(p) ? 1 : traySettingsRect.Contains(p) ? 2 : 0;
                    if (next == trayHeaderHover) return false;
                    trayHeaderHover = next;
                    return true;
                },
                PointerClick = (p, btn) =>
                {
                    if (btn != MouseButtons.Left) return false;
                    if (trayRefreshRect.Contains(p)) { TrayScanRefresh(); return false; }
                    if (traySettingsRect.Contains(p)) { BeginInvoke(new Action(() => SettingsForm.ShowSettings("tray"))); return true; }
                    return false;
                }
            };
            list.Add(headerRow);

            // 2. Icon grid row (4 or 5 columns depending on count).
            int cols = count > 12 ? 5 : 4;
            int gridRows = count == 0 ? 1 : (count + cols - 1) / cols;
            int gridTall = count == 0 ? 84 : gridRows * 68 + Math.Max(0, gridRows - 1) * 8 + 8;
            var gridRow = new PanelRow
            {
                Kind = RowKind.Custom,
                Tall = gridTall,
                Spin = scanning && count == 0,
                Paint = (g, r, text, muted) => DrawTrayGrid(g, r, text, muted),
                PointerMove = p =>
                {
                    int nextIdx = -1;
                    bool nextPin = false;
                    for (int i = 0; i < trayCellRects.Count && i < trayItems.Count; i++)
                    {
                        if (trayCellRects[i].Contains(p))
                        {
                            nextIdx = i;
                            nextPin = i < trayPinRects.Count && trayPinRects[i].Contains(p);
                            break;
                        }
                    }
                    if (nextIdx == trayHoverIndex && nextPin == trayHoverPin) return false;
                    trayHoverIndex = nextIdx;
                    trayHoverPin = nextPin;
                    return true;
                },
                PointerClick = (p, btn) =>
                {
                    for (int i = 0; i < trayCellRects.Count && i < trayItems.Count; i++)
                    {
                        if (!trayCellRects[i].Contains(p)) continue;
                        TrayItem ti = trayItems[i];
                        if (btn == MouseButtons.Left && i < trayPinRects.Count && trayPinRects[i].Contains(p))
                        {
                            TrayIcons.ToggleSelected(ti.Key);
                            return false; // keep open so the user can pin/unpin multiple icons
                        }
                        if (btn == MouseButtons.Right)
                        {
                            Point sp = Cursor.Position;
                            DockForm dock = DockForm.Instance;
                            if (dock != null && dock.IsHandleCreated)
                                dock.BeginInvoke(new Action(() => TrayIcons.ShowContextMenu(ti, sp)));
                            else
                                TrayIcons.ShowContextMenu(ti, sp);
                            return true;
                        }
                        if (btn == MouseButtons.Left)
                        {
                            TrayIcons.Click(ti, 0);
                            return true;
                        }
                    }
                    return false;
                }
            };
            list.Add(gridRow);

            list.Add(PanelRow.MenuLine());

            // 3. Footer row: dynamic hover hint on the left, "Native tray" fallback pill on the right.
            var footerRow = new PanelRow
            {
                Kind = RowKind.Custom,
                Tall = 28,
                Paint = (g, r, text, muted) => DrawTrayFooter(g, r, text, muted),
                PointerMove = p =>
                {
                    bool next = trayNativeRect.Contains(p);
                    if (next == trayNativeHover) return false;
                    trayNativeHover = next;
                    return true;
                },
                PointerClick = (p, btn) =>
                {
                    if (btn == MouseButtons.Left && trayNativeRect.Contains(p))
                    {
                        TrayIcons.OpenNativeOverflow();
                        return true;
                    }
                    return false;
                }
            };
            list.Add(footerRow);

            return list;
        }

        void DrawTrayHeader(Graphics g, PanelRow r, Color text, Color muted)
        {
            bool light = Theme.Light;
            Rectangle rc = r.Rect;
            float k = PanelRow.Scale;

            string title = AppLanguage.Text("Background Apps");
            var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            int titleW = TextWidth(g, title, semibold, rc.Width - Sx(96));
            using (var tb = new SolidBrush(text))
                g.DrawStringAA(title, semibold, tb, new Rectangle(rc.Left + Sx(4), rc.Top, titleW + Sx(6), rc.Height), left);

            // Subtle count pill next to the title.
            if (trayItems.Count > 0)
            {
                string cnt = trayItems.Count.ToString();
                int cw = Math.Max(Sx(20), TextWidth(g, cnt, small, Sx(36)) + Sx(10));
                int ch = Sx(18);
                var pill = new Rectangle(rc.Left + Sx(10) + titleW, rc.Top + (rc.Height - ch) / 2, cw, ch);
                FillRound(g, pill, ch / 2f, light ? Color.FromArgb(20, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255));
                var center = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using (var mb = new SolidBrush(muted))
                    g.DrawStringAA(cnt, small, mb, pill, center);
            }

            int btnSize = Sx(26);
            int by = rc.Top + (rc.Height - btnSize) / 2;
            traySettingsRect = new Rectangle(rc.Right - btnSize - Sx(2), by, btnSize, btnSize);
            trayRefreshRect = new Rectangle(traySettingsRect.Left - btnSize - Sx(4), by, btnSize, btnSize);

            Color hoverBg = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255);
            if (trayHeaderHover == 1) FillRound(g, trayRefreshRect, btnSize / 2f, hoverBg);
            if (trayHeaderHover == 2) FillRound(g, traySettingsRect, btnSize / 2f, hoverBg);

            // Refresh icon (or spinner while scanning).
            float rcx = trayRefreshRect.Left + trayRefreshRect.Width / 2f;
            float rcy = trayRefreshRect.Top + trayRefreshRect.Height / 2f;
            if (TrayIcons.Scanning)
            {
                DrawSpinner(g, rcx, rcy, muted);
            }
            else
            {
                using (var pen = new Pen(trayHeaderHover == 1 ? text : muted, 1.5f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    float rad = 5.2f * k;
                    g.DrawArc(pen, rcx - rad, rcy - rad, rad * 2, rad * 2, -55, 290);
                    g.DrawLines(pen, new[] {
                        new PointF(rcx + rad * 0.25f, rcy - rad * 1.15f),
                        new PointF(rcx + rad * 0.68f, rcy - rad * 0.72f),
                        new PointF(rcx + rad * 0.12f, rcy - rad * 0.45f)
                    });
                }
            }

            // Settings gear icon (minimal macOS style).
            float scx = traySettingsRect.Left + traySettingsRect.Width / 2f;
            float scy = traySettingsRect.Top + traySettingsRect.Height / 2f;
            using (var pen = new Pen(trayHeaderHover == 2 ? text : muted, 1.5f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float rIn = 2.6f * k, rOut = 5.2f * k, rTip = 6.4f * k;
                g.DrawEllipse(pen, scx - rIn, scy - rIn, rIn * 2, rIn * 2);
                for (int i = 0; i < 6; i++)
                {
                    double a = i * Math.PI / 3.0;
                    float ca = (float)Math.Cos(a), sa = (float)Math.Sin(a);
                    g.DrawLine(pen, scx + ca * rOut, scy + sa * rOut, scx + ca * rTip, scy + sa * rTip);
                }
            }
        }

        void DrawTrayGrid(Graphics g, PanelRow r, Color text, Color muted)
        {
            bool light = Theme.Light;
            Rectangle rc = r.Rect;
            float k = PanelRow.Scale;
            trayCellRects.Clear();
            trayPinRects.Clear();

            if (trayItems.Count == 0)
            {
                var center = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                if (TrayIcons.Scanning)
                {
                    DrawSpinner(g, rc.Left + rc.Width / 2f, rc.Top + Sx(28), muted);
                    using (var mb = new SolidBrush(muted))
                        g.DrawStringAA(AppLanguage.Text("Scanning tray icons..."), small, mb, new Rectangle(rc.Left, rc.Top + Sx(46), rc.Width, Sx(22)), center);
                }
                else
                {
                    using (var mb = new SolidBrush(muted))
                        g.DrawStringAA(AppLanguage.Text("No tray icons yet. Press refresh to scan."), small, mb, rc, center);
                }
                return;
            }

            int cols = trayItems.Count > 12 ? 5 : 4;
            int gapX = Sx(8), gapY = Sx(8);
            int padTop = Sx(4);
            int cellW = (rc.Width - gapX * (cols - 1)) / cols;
            int cellH = Sx(68);
            int iconSize = Sx(24);
            int pinSize = Sx(18);
            var pinned = TrayIcons.Selected();

            var labelFmt = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            for (int i = 0; i < trayItems.Count; i++)
            {
                TrayItem ti = trayItems[i];
                int col = i % cols, row = i / cols;
                int x = rc.Left + col * (cellW + gapX);
                int y = rc.Top + padTop + row * (cellH + gapY);
                var cell = new Rectangle(x, y, cellW, cellH);
                var pin = new Rectangle(cell.Right - pinSize - Sx(3), cell.Top + Sx(3), pinSize, pinSize);
                trayCellRects.Add(cell);
                trayPinRects.Add(pin);

                bool isHover = i == trayHoverIndex;
                bool isPinned = pinned.Contains(ti.Key);
                bool pinHot = isHover && trayHoverPin;

                // Rounded macOS tile card background.
                Color tileBg = isHover
                    ? (light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(46, 255, 255, 255))
                    : isPinned
                        ? (light ? Color.FromArgb(18, 10, 132, 255) : Color.FromArgb(32, 10, 132, 255))
                        : (light ? Color.FromArgb(13, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255));
                FillRound(g, cell, Sx(11), tileBg);

                if (isPinned)
                {
                    using (GraphicsPath borderPath = Layered.RoundedRect(new RectangleF(cell.X + 0.5f, cell.Y + 0.5f, cell.Width - 1f, cell.Height - 1f), Sx(11)))
                    using (var bp = new Pen(Color.FromArgb(isHover ? 140 : 88, 10, 132, 255), 1f))
                        g.DrawPath(bp, borderPath);
                }

                // App icon (transparent PNG / native executable icon) or fallback initial badge.
                int ix = cell.Left + (cell.Width - iconSize) / 2;
                int iy = cell.Top + Sx(13);
                if (ti.Icon != null)
                {
                    var prevInterp = g.InterpolationMode;
                    var prevOffset = g.PixelOffsetMode;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(ti.Icon, new Rectangle(ix, iy, iconSize, iconSize));
                    g.InterpolationMode = prevInterp;
                    g.PixelOffsetMode = prevOffset;
                }
                else
                {
                    var fallback = new Rectangle(ix, iy, iconSize, iconSize);
                    FillRound(g, fallback, Sx(6), light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255));
                    string ch = string.IsNullOrEmpty(ti.Title) ? "?" : ti.Title.Substring(0, 1).ToUpperInvariant();
                    using (var tb = new SolidBrush(text))
                        g.DrawStringAA(ch, small, tb, fallback, labelFmt);
                }

                // Short title underneath the icon.
                var textRect = new Rectangle(cell.Left + Sx(4), cell.Bottom - Sx(22), cell.Width - Sx(8), Sx(18));
                using (var lb = new SolidBrush(isHover ? text : muted))
                    g.DrawStringAA(ti.Title, small, lb, textRect, labelFmt);

                // Top-right Pin button: always visible when pinned, revealed on hover when unpinned.
                if (isPinned || isHover)
                {
                    Color pinBg = isPinned
                        ? (pinHot ? Color.FromArgb(255, 10, 132, 255) : Color.FromArgb(220, 10, 132, 255))
                        : (pinHot ? (light ? Color.FromArgb(44, 0, 0, 0) : Color.FromArgb(72, 255, 255, 255))
                                  : (light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255)));
                    FillRound(g, pin, pinSize / 2f, pinBg);
                    DrawPinGlyph(g, pin.Left + pin.Width / 2f, pin.Top + pin.Height / 2f, k, isPinned ? Color.White : (pinHot ? text : muted));
                }
            }
        }

        static void DrawPinGlyph(Graphics g, float cx, float cy, float k, Color c)
        {
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(35f);
            using (var pen = new Pen(c, 1.3f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var br = new SolidBrush(c))
            {
                g.DrawLine(pen, -2.2f * k, -3.2f * k, 2.2f * k, -3.2f * k);
                g.FillRectangle(br, -1.5f * k, -3.2f * k, 3.0f * k, 3.4f * k);
                g.DrawLine(pen, -2.6f * k, 0.3f * k, 2.6f * k, 0.3f * k);
                g.DrawLine(pen, 0f, 0.3f * k, 0f, 4.0f * k);
            }
            g.Restore(st);
        }

        void DrawTrayFooter(Graphics g, PanelRow r, Color text, Color muted)
        {
            bool light = Theme.Light;
            Rectangle rc = r.Rect;

            string nativeLabel = AppLanguage.Text("Native tray");
            int nw = TextWidth(g, nativeLabel, small, Sx(110)) + Sx(16);
            int nh = Sx(22);
            trayNativeRect = new Rectangle(rc.Right - nw, rc.Top + (rc.Height - nh) / 2, nw, nh);
            Color pillBg = trayNativeHover
                ? (light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(48, 255, 255, 255))
                : (light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255));
            FillRound(g, trayNativeRect, Sx(6), pillBg);

            var center = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using (var nb = new SolidBrush(trayNativeHover ? text : muted))
                g.DrawStringAA(nativeLabel, small, nb, trayNativeRect, center);

            // Left-hand contextual hint.
            string hint;
            if (trayHoverIndex >= 0 && trayHoverIndex < trayItems.Count)
            {
                TrayItem ti = trayItems[trayHoverIndex];
                if (trayHoverPin)
                    hint = AppLanguage.Text(TrayIcons.IsPinned(ti.Key) ? "Unpin from menu bar" : "Pin to menu bar");
                else
                    hint = ti.Title + " · " + AppLanguage.Text("Right-click for menu");
            }
            else
            {
                int pinnedCount = TrayIcons.Selected().Count;
                hint = pinnedCount > 0
                    ? AppLanguage.Format("{0} pinned to menu bar", pinnedCount)
                    : AppLanguage.Text("Click pin to keep in menu bar");
            }

            var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var hb = new SolidBrush(trayHoverIndex >= 0 ? text : muted))
                g.DrawStringAA(hint, small, hb, new Rectangle(rc.Left + Sx(4), rc.Top, Math.Max(0, trayNativeRect.Left - rc.Left - Sx(10)), rc.Height), left);
        }
    }
}
