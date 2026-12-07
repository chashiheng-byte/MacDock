// Weather drawing, as in the iOS Weather app: sky gradients, vector condition symbols, the dock tile, the island card
// and the long expanded page shared by the island and the dock popover.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace MacDock
{
    static class WxArt
    {
        static Color A(Color c, int alpha) { return Color.FromArgb(Math.Max(0, Math.Min(255, c.A * alpha / 255)), c); }
        static Color Rgb(int v) { return Color.FromArgb(255, Color.FromArgb(v)); }

        // ---------- sky ----------

        public static void Sky(WxData d, out Color top, out Color bottom)
        {
            int code = d == null ? 0 : d.Code;
            bool day = d == null || d.Day;
            bool clear = code <= 2;
            if (d != null && clear && d.Rise != null && d.Rise.Length > 0)
            {
                DateTime now = DateTime.UtcNow.AddSeconds(d.Offset);
                for (int i = 0; i < Math.Min(2, d.Rise.Length); i++)
                    if (Math.Abs((now - WeatherFeed.At(d.Rise[i])).TotalMinutes) < 40 || Math.Abs((now - WeatherFeed.At(d.Set[i])).TotalMinutes) < 40)
                    { top = Rgb(0x35467F); bottom = Rgb(0xC9744F); return; }
            }
            int t, b;
            if (code >= 95) { t = 0x22233A; b = 0x4B4A68; }
            else if ((code >= 71 && code <= 77) || code == 85 || code == 86) { t = day ? 0x59718F : 0x262F45; b = day ? 0x8DA2BA : 0x4A566E; }
            else if (code >= 51) { t = day ? 0x35485E : 0x161E2E; b = day ? 0x607589 : 0x35445A; }
            else if (code >= 45) { t = day ? 0x56646F : 0x20262E; b = day ? 0x85939C : 0x444E58; }
            else if (code == 3) { t = day ? 0x4C6179 : 0x1B2232; b = day ? 0x7F93A7 : 0x3A455A; }
            else { t = day ? 0x2569C4 : 0x080D26; b = day ? 0x62A6E4 : 0x2A3A68; }
            top = Rgb(t); bottom = Rgb(b);
        }

        public static void FillSky(Graphics g, GraphicsPath path, RectangleF r, WxData d, int a)
        {
            Color top, bottom;
            if (d == null) { top = Rgb(0x33465F); bottom = Rgb(0x4E6480); } else Sky(d, out top, out bottom);
            using (var b = new LinearGradientBrush(RectangleF.Inflate(r, 1, 1), A(top, a), A(bottom, a), 90f)) g.FillPath(b, path);
        }

        // ---------- symbols (about 24 units wide, centred) ----------

        static void CloudShape(Graphics g, float x, float y, float k, Color top, Color bottom)
        {
            using (var p = new GraphicsPath(FillMode.Winding))
            {
                p.AddEllipse(x - 11 * k, y - 2 * k, 10 * k, 10 * k);
                p.AddEllipse(x - 7 * k, y - 8 * k, 13 * k, 13 * k);
                p.AddEllipse(x + 1 * k, y - 4 * k, 10.5f * k, 12 * k);
                p.AddRectangle(new RectangleF(x - 6 * k, y + 2 * k, 12.5f * k, 6 * k));
                using (var b = new LinearGradientBrush(new RectangleF(x - 12 * k, y - 9 * k, 25 * k, 18 * k), top, bottom, 90f)) g.FillPath(b, p);
            }
        }

        static void Sun(Graphics g, float x, float y, float k, int a)
        {
            using (var b = new SolidBrush(A(Rgb(0xFFD60A), a))) g.FillEllipse(b, x - 5 * k, y - 5 * k, 10 * k, 10 * k);
            using (var p = new Pen(A(Rgb(0xFFD60A), a), 2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 0; i < 8; i++)
                {
                    double t = i * Math.PI / 4;
                    float cx = (float)Math.Cos(t), cy = (float)Math.Sin(t);
                    g.DrawLine(p, x + cx * 8 * k, y + cy * 8 * k, x + cx * 10.4f * k, y + cy * 10.4f * k);
                }
        }

        static void Moon(Graphics g, float x, float y, float k, int a, bool stars)
        {
            using (var b = new SolidBrush(A(Rgb(0xF2F0E6), a)))
            {
                using (var p = new GraphicsPath())
                {
                    // a disc with a second disc bitten out of its upper right
                    p.AddArc(x - 9 * k, y - 9 * k, 18 * k, 18 * k, 7, 270);
                    p.AddBezier(x + 1.1f * k, y - 8.93f * k, x - 3.5f * k, y - 1.5f * k, x + 1.5f * k, y + 4 * k, x + 8.93f * k, y + 1.1f * k);
                    p.CloseFigure();
                    g.FillPath(b, p);
                }
                if (!stars) return;
                Star(g, b, x + 6 * k, y - 6 * k, 3 * k);
                Star(g, b, x + 10 * k, y - 1 * k, 1.8f * k);
            }
        }

        static void Star(Graphics g, Brush b, float x, float y, float r)
        {
            float q = r * 0.22f;
            g.FillPolygon(b, new[] { new PointF(x, y - r), new PointF(x + q, y - q), new PointF(x + r, y), new PointF(x + q, y + q), new PointF(x, y + r), new PointF(x - q, y + q), new PointF(x - r, y), new PointF(x - q, y - q) });
        }

        public static void Icon(Graphics g, int code, bool day, float cx, float cy, float scale, int a)
        {
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(scale, scale);
            Color white = A(Color.White, a), shade = A(Rgb(0xDCE3EC), a), dark = A(Rgb(0xAEB9C8), a), blue = A(Rgb(0x64D2FF), a);
            if (code == 0) { if (day) Sun(g, 0, 0, 1, a); else Moon(g, -1, 0, 1, a, true); }
            else if (code <= 2)
            {
                if (day) Sun(g, -3, -3.5f, 0.78f, a); else Moon(g, -3, -3.5f, 0.75f, a, false);
                CloudShape(g, 2, 3, 0.85f, white, shade);
            }
            else if (code == 3) { CloudShape(g, 4, -3, 0.7f, dark, dark); CloudShape(g, -1, 1.5f, 1, white, shade); }
            else if (code <= 48)
            {
                CloudShape(g, 0, -4, 0.9f, white, shade);
                using (var p = new Pen(shade, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { g.DrawLine(p, -9, 6.5f, 7, 6.5f); g.DrawLine(p, -6, 10.5f, 9, 10.5f); }
            }
            else
            {
                bool snow = (code >= 71 && code <= 77) || code == 85 || code == 86, thunder = code >= 95, drizzle = code <= 57;
                CloudShape(g, 0, -4, 0.9f, thunder ? shade : white, thunder ? dark : shade);
                if (thunder)
                {
                    using (var b = new SolidBrush(A(Rgb(0xFFD60A), a)))
                        g.FillPolygon(b, new[] { new PointF(0.5f, 0), new PointF(-4, 7), new PointF(-0.5f, 7), new PointF(-2.5f, 13), new PointF(5, 4.5f), new PointF(1.2f, 4.5f), new PointF(3.5f, 0) });
                    using (var p = new Pen(blue, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { g.DrawLine(p, -6, 6, -8, 10); g.DrawLine(p, 8, 6, 6, 10); }
                }
                else if (snow)
                    using (var p = new Pen(white, 1.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        for (int i = -1; i <= 1; i++)
                        {
                            float x = i * 6.5f, y = i == 0 ? 10 : 7.5f;
                            for (int s = 0; s < 3; s++)
                            {
                                double t = s * Math.PI / 3 + Math.PI / 2;
                                float dx = (float)Math.Cos(t) * 2.2f, dy = (float)Math.Sin(t) * 2.2f;
                                g.DrawLine(p, x - dx, y - dy, x + dx, y + dy);
                            }
                        }
                else
                    using (var p = new Pen(blue, drizzle ? 1.6f : 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        for (int i = -1; i <= 1; i++) g.DrawLine(p, i * 6 + 1, 6.5f, i * 6 - 1, drizzle ? 8.5f : 11);
            }
            g.Restore(state);
        }

        // ---------- text ----------

        public static void Text(Graphics g, string t, float px, bool bold, Color c, float x, float y, float w, float h, StringAlignment align = StringAlignment.Near)
        {
            t = Typography.Safe(t ?? "");
            using (var f = Typography.Pixel(px, bold ? FontStyle.Bold : FontStyle.Regular, t))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(t, f, b, new RectangleF(x, y, w, h), sf);
        }

        // Hour label ("10 PM", "12 AM", "22") centred in its column: the number a little larger than the AM/PM suffix, and
        // shrunk about the centre if the pair is still wider than the column, so it never truncates or touches its neighbour.
        public static void HourLabel(Graphics g, string t, float px, bool bold, Color c, float x, float y, float w, float h)
        {
            t = Typography.Safe(t ?? "");
            int sp = t.IndexOf(' ');
            string num = sp > 0 ? t.Substring(0, sp) : t, suf = sp > 0 ? t.Substring(sp + 1) : "";
            if (suf.Length == 0) { Text(g, num, px, bold, c, x, y, w, h, StringAlignment.Center); return; }
            float sufPx = px * 0.8f;
            var style = bold ? FontStyle.Bold : FontStyle.Regular;
            using (var fn = Typography.Pixel(px, style, num))
            using (var fs = Typography.Pixel(sufPx, style, suf))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces; // added to the typographic flags, not replacing them
                var state = g.Save();
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; // unhinted: measured and drawn widths match, so every AM/PM gap is the same
                float gap = px * 0.28f;
                float wn = g.MeasureString(num, fn, PointF.Empty, sf).Width;
                float ws = g.MeasureString(suf, fs, PointF.Empty, sf).Width;
                float total = wn + gap + ws, avail = Math.Max(1, w - 2);
                float cx = x + w / 2, cy = y + h / 2;
                if (total > avail) { float k = avail / total; g.TranslateTransform(cx, cy); g.ScaleTransform(k, k); g.TranslateTransform(-cx, -cy); }
                float left = cx - total / 2;
                g.DrawStringAA(num, fn, b, new RectangleF(left, y, wn + 2, h), sf);
                g.DrawStringAA(suf, fs, b, new RectangleF(left + wn + gap, y + px * 0.04f, ws + 2, h), sf);
                g.Restore(state);
            }
        }

        static void Panel(Graphics g, RectangleF r, float s, int a)
        {
            using (var p = IslandForm.Continuous(r, 14 * s))
            using (var b = new SolidBrush(Color.FromArgb(46 * a / 255, 0, 0, 0))) g.FillPath(b, p);
        }

        static Color Dim(int a) { return A(Color.FromArgb(190, 255, 255, 255), a); }
        static string Degrees(double c) { return WeatherFeed.Deg(c) + "°"; }

        // ---------- dock tile ----------

        public static void Tile(Graphics g, int s, GraphicsPath face)
        {
            WxData d = WeatherFeed.NetOn ? WeatherFeed.Data : null;
            FillSky(g, face, new RectangleF(2, 2, s - 4, s - 4), d, 255);
            if (d == null || d.DMax.Length == 0)
            {
                Icon(g, 2, true, s * 0.5f, s * 0.42f, s / 48f, 255);
                Text(g, WeatherFeed.NetOn ? "--" : "Off", s * 0.17f, true, Color.White, 0, s * 0.66f, s, s * 0.22f, StringAlignment.Center);
                return;
            }
            Text(g, Degrees(d.Temp), s * 0.29f, false, Color.White, s * 0.1f, s * 0.08f, s * 0.58f, s * 0.38f);
            Icon(g, d.Code, d.Day, s * 0.75f, s * 0.27f, s / 76f, 255);
            Text(g, Condition(d.Code), s * 0.12f, true, Color.White, s * 0.1f, s * 0.49f, s * 0.84f, s * 0.18f);
            Text(g, "H:" + Degrees(d.DMax[0]) + " L:" + Degrees(d.DMin[0]), s * 0.13f, false, Color.White, s * 0.1f, s * 0.68f, s * 0.84f, s * 0.19f);
        }

        public static string Condition(int c) { return IslandForm.WidgetCondition(c); }

        // ---------- island card ----------

        public static void Card(Graphics g, RectangleF r, float s, float radius, int a)
        {
            WxData d = WeatherFeed.NetOn ? WeatherFeed.Data : null;
            using (var p = IslandForm.Continuous(r, radius)) FillSky(g, p, r, d, a);
            Color white = A(Color.White, a);
            if (d == null || d.DMax.Length == 0)
            {
                Icon(g, 2, true, r.Left + 36 * s, r.Top + r.Height / 2, 1.4f * s, a);
                Text(g, "Weather", 14 * s, true, white, r.Left + 66 * s, r.Top + r.Height / 2 - 21 * s, r.Width - 80 * s, 20 * s);
                Text(g, WeatherFeed.Status, 12 * s, false, Dim(a), r.Left + 66 * s, r.Top + r.Height / 2 + s, r.Width - 80 * s, 20 * s);
                return;
            }
            float x = r.Left + 16 * s, mid = r.Top + r.Height / 2, left = r.Width * 0.33f;
            Text(g, d.Place, 12.5f * s, true, white, x, mid - 40 * s, left, 17 * s);
            Text(g, Degrees(d.Temp), 34 * s, false, white, x - s, mid - 23 * s, left, 40 * s);
            Text(g, Condition(d.Code), 10.5f * s, true, white, x, mid + 17 * s, left, 14 * s);
            Text(g, "H:" + Degrees(d.DMax[0]) + "  L:" + Degrees(d.DMin[0]), 10.5f * s, false, Dim(a), x, mid + 30 * s, left, 14 * s);
            // five equal columns between the left block and the card's right padding (same as the left padding)
            float from = x + left + 6 * s, w = r.Right - 16 * s - from;
            int first = FirstHour(d), n = Math.Min(5, d.HTime.Length - first);
            for (int i = 0; i < n; i++)
            {
                int k = first + i;
                float cx = from + w * i / 5, cw = w / 5;
                HourLabel(g, i == 0 ? "Now" : WeatherFeed.Hour(WeatherFeed.At(d.HTime[k])), 10.5f * s, true, Dim(a), cx, mid - 39 * s, cw, 15 * s);   // level with the city name
                Icon(g, i == 0 ? d.Code : d.HCode[k], i == 0 ? d.Day : d.HDay[k] > 0, cx + cw / 2, mid - 3 * s, 0.95f * s, a);
                Text(g, Degrees(i == 0 ? d.Temp : d.HTemp[k]), 13 * s, true, white, cx, mid + 15 * s, cw, 18 * s, StringAlignment.Center);   // level with the condition
            }
        }

        // The entry for the hour it is now at the place (the cache can be a few hours old).
        static int FirstHour(WxData d)
        {
            DateTime now = DateTime.UtcNow.AddSeconds(d.Offset);
            int i = 0;
            while (i + 1 < d.HTime.Length && WeatherFeed.At(d.HTime[i + 1]) <= now) i++;
            return i;
        }

        // ---------- expanded page ----------

        // Draws from (left, top) downwards and returns the height used. "refresh" gets the footer's rectangle.
        public static float Page(Graphics g, WxData d, float left, float top, float w, float s, int a, bool clocks, out RectangleF refresh)
        {
            Color white = A(Color.White, a), dim = Dim(a);
            float y = top;
            Text(g, d.Place, 20 * s, false, white, left, y, w, 28 * s, StringAlignment.Center); y += 26 * s;
            Text(g, Degrees(d.Temp), 62 * s, false, white, left + 8 * s, y, w, 70 * s, StringAlignment.Center); y += 70 * s;
            Icon(g, d.Code, d.Day, left + 40 * s, y - 40 * s, 2.2f * s, a);
            Text(g, Condition(d.Code), 15 * s, true, white, left, y, w, 20 * s, StringAlignment.Center); y += 21 * s;
            if (d.DMax.Length > 0) Text(g, AppLanguage.Format("H:{0}  L:{1}  ·  Feels like {2}", Degrees(d.DMax[0]), Degrees(d.DMin[0]), Degrees(d.Feels)), 13 * s, false, white, left, y, w, 18 * s, StringAlignment.Center);
            y += 28 * s;

            // the next 24 hours, in two rows of twelve
            int first = FirstHour(d), n = Math.Min(24, d.HTime.Length - first);
            if (n > 0)
            {
                int perRow = 8, rows = (n + perRow - 1) / perRow;
                var box = new RectangleF(left, y, w, 28 * s + rows * 82 * s);
                Panel(g, box, s, a);
                Text(g, "HOURLY FORECAST", 10 * s, true, dim, left + 12 * s, y + 6 * s, w - 24 * s, 16 * s);
                float cw = (w - 12 * s) / perRow;
                for (int i = 0; i < n; i++)
                {
                    int k = first + i;
                    float cx = left + 6 * s + (i % perRow) * cw, cy = y + 26 * s + (i / perRow) * 82 * s;
                    HourLabel(g, i == 0 ? "Now" : WeatherFeed.Hour(WeatherFeed.At(d.HTime[k])), 11 * s, true, white, cx, cy, cw, 16 * s);
                    int rain = d.HRain[k];
                    Icon(g, i == 0 ? d.Code : d.HCode[k], i == 0 ? d.Day : d.HDay[k] > 0, cx + cw / 2, cy + (rain >= 20 ? 30 : 34) * s, 0.95f * s, a);
                    if (rain >= 20) Text(g, rain + "%", 9.5f * s, true, A(Rgb(0x8FE0FF), a), cx, cy + 43 * s, cw, 13 * s, StringAlignment.Center);
                    Text(g, Degrees(i == 0 ? d.Temp : d.HTemp[k]), 14 * s, true, white, cx, cy + 57 * s, cw, 18 * s, StringAlignment.Center);
                }
                y = box.Bottom + 10 * s;
            }

            // seven days with range bars over the week's span
            int days = Math.Min(7, d.DTime.Length);
            if (days > 0)
            {
                double low = double.MaxValue, high = double.MinValue;
                for (int i = 0; i < days; i++) { low = Math.Min(low, d.DMin[i]); high = Math.Max(high, d.DMax[i]); }
                double span = Math.Max(1, high - low);
                var box = new RectangleF(left, y, w, 32 * s + days * 32 * s);
                Panel(g, box, s, a);
                Text(g, AppLanguage.Format("{0}-DAY FORECAST", days), 10 * s, true, dim, left + 12 * s, y + 6 * s, w - 24 * s, 16 * s);
                float ry = y + 28 * s;
                for (int i = 0; i < days; i++, ry += 32 * s)
                {
                    using (var line = new Pen(A(Color.FromArgb(36, 255, 255, 255), a), 1f)) g.DrawLine(line, left + 12 * s, ry, left + w - 12 * s, ry);
                    DateTime day = WeatherFeed.At(d.DTime[i]);
                    Text(g, i == 0 ? "Today" : AppLanguage.WeekdayShort(day.DayOfWeek), 14 * s, true, white, left + 12 * s, ry, 52 * s, 32 * s);
                    int rain = d.DRain[i];
                    Icon(g, d.DCode[i], true, left + 80 * s, ry + (rain >= 20 ? 12 : 16) * s, (rain >= 20 ? 0.8f : 0.95f) * s, a);
                    if (rain >= 20) Text(g, rain + "%", 9.5f * s, true, A(Rgb(0x8FE0FF), a), left + 60 * s, ry + 20 * s, 40 * s, 12 * s, StringAlignment.Center);
                    Text(g, Degrees(d.DMin[i]), 14 * s, false, dim, left + 100 * s, ry, 40 * s, 32 * s, StringAlignment.Far);
                    Text(g, Degrees(d.DMax[i]), 14 * s, true, white, left + w - 52 * s, ry, 40 * s, 32 * s, StringAlignment.Far);
                    float bx = left + 150 * s, bw = w - 150 * s - 60 * s, by = ry + 14 * s, bh = 5 * s;
                    Bar(g, bx, by, bw, bh, A(Color.FromArgb(60, 0, 0, 0), a));
                    float from = bx + bw * (float)((d.DMin[i] - low) / span), to = bx + bw * (float)((d.DMax[i] - low) / span);
                    var seg = new RectangleF(from, by, Math.Max(bh, to - from), bh);
                    using (var p = IslandForm.Continuous(seg, bh / 2))
                    using (var b = new LinearGradientBrush(RectangleF.Inflate(seg, 1, 1), A(Heat(d.DMin[i]), a), A(Heat(d.DMax[i]), a), 0f)) g.FillPath(b, p);
                    if (i == 0)
                    {
                        float dot = bx + bw * (float)Math.Max(0, Math.Min(1, (d.Temp - low) / span));
                        using (var b = new SolidBrush(white)) g.FillEllipse(b, dot - 3.5f * s, by - s, 7 * s, 7 * s);
                    }
                }
                y = box.Bottom + 10 * s;
            }

            // details
            float half = (w - 10 * s) / 2, th = 82 * s;
            string[] compass = AppLanguage.IsChinese ? new[] { "北", "东北", "东", "东南", "南", "西南", "西", "西北" } : new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            Detail(g, left, y, half, th, s, a, "FEELS LIKE", Degrees(d.Feels), Math.Abs(d.Feels - d.Temp) < 1.5 ? "Same as actual" : d.Feels > d.Temp ? "Warmer than it is" : "Colder than it is", -1);
            Detail(g, left + half + 10 * s, y, half, th, s, a, "PRECIPITATION", (d.DRain.Length > 0 ? d.DRain[0] : 0) + "%", "Chance today", -1); y += th + 10 * s;
            Detail(g, left, y, half, th, s, a, "WIND", WeatherFeed.Speed(d.Wind), AppLanguage.Format("From {0}", compass[(int)Math.Round(d.WindDir / 45.0) % 8]), -1);
            Detail(g, left + half + 10 * s, y, half, th, s, a, "HUMIDITY", Math.Round(d.Humidity) + "%", "Relative humidity", -1); y += th + 10 * s;
            Detail(g, left, y, half, th, s, a, "UV INDEX", Math.Round(d.Uv).ToString(), d.Uv < 3 ? "Low" : d.Uv < 6 ? "Moderate" : d.Uv < 8 ? "High" : d.Uv < 11 ? "Very high" : "Extreme", (float)(d.Uv / 11));
            Detail(g, left + half + 10 * s, y, half, th, s, a, "AIR QUALITY (US)", d.Aqi < 0 ? "--" : Math.Round(d.Aqi).ToString(),
                d.Aqi < 0 ? "Not available" : d.Aqi <= 50 ? "Good" : d.Aqi <= 100 ? "Moderate" : d.Aqi <= 150 ? "Unhealthy for some" : d.Aqi <= 200 ? "Unhealthy" : d.Aqi <= 300 ? "Very unhealthy" : "Hazardous", d.Aqi < 0 ? -1 : (float)(d.Aqi / 300)); y += th + 10 * s;
            if (d.Rise.Length > 0)
            {
                Detail(g, left, y, half, th, s, a, "SUNRISE", WeatherFeed.Clock(WeatherFeed.At(d.Rise[0])), "Local time", -1);
                Detail(g, left + half + 10 * s, y, half, th, s, a, "SUNSET", WeatherFeed.Clock(WeatherFeed.At(d.Set[0])), "Local time", -1); y += th + 10 * s;
            }

            if (clocks)
            {
                int shown = 0;
                foreach (string part in (SetCfg.Get("island-worldclock") ?? "London, New York, Tokyo").Split(','))
                {
                    TimeZoneInfo z = Cities.Zone(part.Trim());
                    if (z == null || shown == 3) continue;
                    if (shown++ == 0) { Text(g, "WORLD CLOCK", 10 * s, true, dim, left + 4 * s, y, w, 18 * s); y += 20 * s; }
                    DateTime t = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, z);
                    Panel(g, new RectangleF(left, y, w, 34 * s), s, a);
                    Text(g, part.Trim(), 13 * s, true, white, left + 12 * s, y, w / 2, 34 * s);
                    Text(g, (t.Date > DateTime.Today ? AppLanguage.Text("Tomorrow") + "  " : t.Date < DateTime.Today ? AppLanguage.Text("Yesterday") + "  " : "") + WeatherFeed.Clock(t), 13 * s, true, white, left, y, w - 12 * s, 34 * s, StringAlignment.Far);
                    y += 38 * s;
                }
            }

            refresh = new RectangleF(left, y, w, 28 * s);
            Text(g, (WeatherFeed.Failed ? AppLanguage.Text("Could not reach Open-Meteo · ") : "") + AppLanguage.Format("Updated {0} · Open-Meteo · Refresh", WeatherFeed.Clock(d.Fetched.ToLocalTime())), 11 * s, false, dim, left, y, w, 28 * s, StringAlignment.Center);
            return y + 34 * s - top;
        }

        static void Detail(Graphics g, float x, float y, float w, float h, float s, int a, string title, string value, string note, float meter)
        {
            Panel(g, new RectangleF(x, y, w, h), s, a);
            Text(g, title, 10 * s, true, Dim(a), x + 12 * s, y + 6 * s, w - 24 * s, 16 * s);
            Text(g, value, 24 * s, false, A(Color.White, a), x + 12 * s, y + 22 * s, w - 24 * s, 32 * s);
            if (meter >= 0)
            {
                var bar = new RectangleF(x + 12 * s, y + 57 * s, w - 24 * s, 4 * s);
                using (var p = IslandForm.Continuous(bar, 2 * s))
                using (var b = new LinearGradientBrush(RectangleF.Inflate(bar, 1, 1), Color.Black, Color.Black, 0f))
                {
                    b.InterpolationColors = new ColorBlend { Colors = new[] { A(Rgb(0x30D158), a), A(Rgb(0xFFD60A), a), A(Rgb(0xFF453A), a), A(Rgb(0xBF5AF2), a) }, Positions = new[] { 0f, 0.4f, 0.72f, 1f } };
                    g.FillPath(b, p);
                }
                float dot = bar.Left + bar.Width * Math.Max(0, Math.Min(1, meter));
                using (var b = new SolidBrush(A(Color.White, a))) g.FillEllipse(b, dot - 3.5f * s, bar.Top - 1.5f * s, 7 * s, 7 * s);
            }
            Text(g, note, 11 * s, false, A(Color.White, a), x + 12 * s, y + (meter >= 0 ? 63 : 56) * s, w - 24 * s, 16 * s);
        }

        static void Bar(Graphics g, float x, float y, float w, float h, Color c)
        {
            using (var p = IslandForm.Continuous(new RectangleF(x, y, w, h), h / 2)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        // Temperature colours of the iOS range bars.
        static Color Heat(double c)
        {
            int[] stops = { 0x5E5CE6, 0x64D2FF, 0x63E6A0, 0xFFD60A, 0xFF9F0A, 0xFF453A };
            double[] at = { -10, 5, 15, 22, 30, 40 };
            if (c <= at[0]) return Rgb(stops[0]);
            for (int i = 1; i < at.Length; i++)
                if (c <= at[i])
                {
                    double t = (c - at[i - 1]) / (at[i] - at[i - 1]);
                    Color from = Rgb(stops[i - 1]), to = Rgb(stops[i]);
                    return Color.FromArgb((int)(from.R + (to.R - from.R) * t), (int)(from.G + (to.G - from.G) * t), (int)(from.B + (to.B - from.B) * t));
                }
            return Rgb(stops[stops.Length - 1]);
        }
    }
}
