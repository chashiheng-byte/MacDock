// The menu bar's weather item (condition symbol and temperature) and its panel: current conditions, hourly and 7-day
// forecast, and details behind "Show Details". Everything comes from WeatherFeed (WeatherData.cs), so it follows the
// same internet switches and 15-minute cache. Hidden or shown with Settings > Menu bar > Icons > Weather.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace MacDock
{
    sealed partial class TopBar
    {
        string weatherKey = "";

        // Read on the bar's half-second tick: asks for fresh data while the item is on the bar, and notes what it shows.
        void PollWeatherItem()
        {
            if (BarLayout.Hidden().Contains("weather")) { weatherKey = ""; return; }
            WeatherFeed.Ensure();
            Weather w = WeatherFeed.Current;
            weatherKey = w == null ? "" : w.Temp + "|" + w.Code + "|" + w.Day;
        }

        void DrawWeatherItem(Graphics g, ref float right, Brush white)
        {
            Weather w = WeatherFeed.Current;
            float edge = right;
            if (w != null)
            {
                string temp = w.Temp + "°";
                right -= Typography.MeasureTabular(g, temp, regular);
                Typography.DrawTabular(g, temp, regular, white, right, 0, BaseHeight - 1);
                right -= 4;
            }
            right -= 18;
            // Off or still loading: the plain sun-and-cloud symbol, no temperature.
            WxArt.Icon(g, w == null ? 2 : w.Code, w == null || w.Day, right + 9, 15, 0.68f, 240);
            AddHit("weather", right - 5, edge - right + 10, () => TogglePanel("weather"));
            right -= 11;
        }
    }

    sealed partial class GlassPanel
    {
        static bool weatherDetails;

        public List<PanelRow> WeatherRows()
        {
            WxData d = WeatherFeed.NetOn ? WeatherFeed.Data : null;
            if (d != null && (d.DTime.Length == 0 || d.HTime.Length == 0)) d = null;
            WxData shown = d;
            int days = d == null ? 0 : Math.Min(7, d.DTime.Length);
            var row = new PanelRow
            {
                Kind = RowKind.Custom,
                Tall = d == null ? 190 : 251 + days * 26 + (weatherDetails ? 228 : 0),
                Paint = (g, r, text, muted) => DrawWeatherPanel(g, r, shown)
            };
            string seen = WeatherSeen(shown);
            row.Sync = () =>
            {
                WeatherFeed.Ensure();
                WxData now = WeatherFeed.NetOn ? WeatherFeed.Data : null;
                string state = WeatherSeen(now);
                if (state == seen) return false;
                seen = state;
                BeginInvoke(new Action(() => SetRows(WeatherRows())));
                return false;
            };
            return new List<PanelRow> { row };
        }

        // Changes when the panel has to be drawn again: new data, a new hour, or a different message.
        static string WeatherSeen(WxData d)
        {
            return d == null ? WeatherFeed.Status : d.Key + d.Fetched.Ticks + DateTime.Now.Hour + WeatherFeed.Fahrenheit + WeatherFeed.Failed;
        }

        void DrawWeatherPanel(Graphics g, PanelRow r, WxData d)
        {
            r.Hits.Clear();
            float s = PanelRow.Scale;
            RectangleF rc = r.Rect;
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // the sky is the panel's own card, edge to edge, with that card's single rim (not a second card inside it)
            Rectangle card = cards.Find(c => c.Contains((int)(rc.Left + rc.Width / 2), (int)(rc.Top + 4)));
            RectangleF sky = card.IsEmpty ? rc : new RectangleF(card.Left + 0.5f, card.Top + 0.5f, card.Width - 1, card.Height - 1);
            float round = card.IsEmpty ? 14 * s : Math.Min(CardRadius, card.Height / 2f);
            using (GraphicsPath p = Layered.RoundedRect(sky, round))
            {
                WxArt.FillSky(g, p, sky, d, 225);
                if (!card.IsEmpty)
                {
                    if (GlassRim.On) GlassRim.Draw(g, sky, round, s, true);
                    else using (var rim = new Pen(Color.FromArgb(46, 255, 255, 255), 1f)) g.DrawPath(rim, p);
                }
            }
            Color white = Color.White, dim = Color.FromArgb(195, 255, 255, 255);
            float x = rc.Left + 12 * s, w = rc.Width - 24 * s, y = rc.Top + 8 * s;

            if (d == null)
            {
                WxArt.Icon(g, 2, true, rc.Left + rc.Width / 2, y + 40 * s, 2.2f * s, 255);
                WxArt.Text(g, WeatherFeed.Status, 13 * s, true, white, x, y + 76 * s, w, 22 * s, StringAlignment.Center);
                bool off = !WeatherFeed.NetOn;
                var b = new RectangleF(rc.Left + (rc.Width - 150 * s) / 2, y + 112 * s, 150 * s, 30 * s);
                if (off || WeatherFeed.Failed)
                    WeatherButton(g, r, b, off ? "Open Settings" : "Try Again", () =>
                    {
                        if (!off) { WeatherFeed.Poke(); return; }
                        BeginClose(); SettingsForm.ShowSettings("island-internet");
                    });
                g.Restore(state);
                return;
            }

            // now
            WxArt.Text(g, d.Place, 15 * s, true, white, x, y, w * 0.55f, 22 * s);
            WxArt.Text(g, WeatherFeed.Deg(d.Temp) + "°", 46 * s, false, white, x - 2 * s, y + 22 * s, w * 0.5f, 58 * s);
            WxArt.Icon(g, d.Code, d.Day, rc.Right - 28 * s, y + 15 * s, 1.25f * s, 255);
            WxArt.Text(g, WxArt.Condition(d.Code), 13 * s, true, white, x + w * 0.4f, y + 38 * s, w * 0.6f, 20 * s, StringAlignment.Far);
            WxArt.Text(g, "H:" + WeatherFeed.Deg(d.DMax[0]) + "°  L:" + WeatherFeed.Deg(d.DMin[0]) + "°", 12 * s, false, white, x + w * 0.4f, y + 58 * s, w * 0.6f, 18 * s, StringAlignment.Far);
            y += 88 * s;

            // the next six hours
            WeatherRule(g, x, y, w);
            DateTime there = DateTime.UtcNow.AddSeconds(d.Offset);
            int first = 0;
            while (first + 1 < d.HTime.Length && WeatherFeed.At(d.HTime[first + 1]) <= there) first++;
            int n = Math.Min(6, d.HTime.Length - first);
            float cw = w / 6;
            for (int i = 0; i < n; i++)
            {
                int k = first + i;
                float cx = x + i * cw;
                WxArt.HourLabel(g, i == 0 ? "Now" : WeatherFeed.Hour(WeatherFeed.At(d.HTime[k])), 11 * s, true, dim, cx, y + 7 * s, cw, 16 * s);
                int rain = d.HRain[k];
                WxArt.Icon(g, i == 0 ? d.Code : d.HCode[k], i == 0 ? d.Day : d.HDay[k] > 0, cx + cw / 2, y + (rain >= 20 ? 36 : 40) * s, 0.95f * s, 255);
                if (rain >= 20) WxArt.Text(g, rain + "%", 9.5f * s, true, Color.FromArgb(143, 224, 255), cx, y + 50 * s, cw, 13 * s, StringAlignment.Center);
                WxArt.Text(g, WeatherFeed.Deg(i == 0 ? d.Temp : d.HTemp[k]) + "°", 13 * s, true, white, cx, y + 63 * s, cw, 18 * s, StringAlignment.Center);
            }
            y += 90 * s;

            // the week, with range bars over its span
            int days = Math.Min(7, d.DTime.Length);
            double low = double.MaxValue, high = double.MinValue;
            for (int i = 0; i < days; i++) { low = Math.Min(low, d.DMin[i]); high = Math.Max(high, d.DMax[i]); }
            double span = Math.Max(1, high - low);
            for (int i = 0; i < days; i++, y += 26 * s)
            {
                WeatherRule(g, x, y, w);
                WxArt.Text(g, i == 0 ? "Today" : AppLanguage.WeekdayShort(WeatherFeed.At(d.DTime[i]).DayOfWeek), 13 * s, true, white, x, y, 48 * s, 26 * s);
                int rain = d.DRain[i];
                WxArt.Icon(g, d.DCode[i], true, x + 62 * s, y + 13 * s, 0.8f * s, 255);
                if (rain >= 20) WxArt.Text(g, rain + "%", 9.5f * s, true, Color.FromArgb(143, 224, 255), x + 76 * s, y, 30 * s, 26 * s);
                WxArt.Text(g, WeatherFeed.Deg(d.DMin[i]) + "°", 13 * s, false, dim, x + 104 * s, y, 32 * s, 26 * s, StringAlignment.Far);
                WxArt.Text(g, WeatherFeed.Deg(d.DMax[i]) + "°", 13 * s, true, white, x + w - 32 * s, y, 32 * s, 26 * s, StringAlignment.Far);
                float bx = x + 143 * s, bw = w - 143 * s - 39 * s, by = y + 11 * s, bh = 4.5f * s;
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(bx, by, bw, bh), bh / 2))
                using (var b = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillPath(b, p);
                float from = bx + bw * (float)((d.DMin[i] - low) / span), to = bx + bw * (float)((d.DMax[i] - low) / span);
                var seg = new RectangleF(from, by, Math.Max(bh, to - from), bh);
                using (GraphicsPath p = Layered.RoundedRect(seg, bh / 2))
                using (var b = new LinearGradientBrush(RectangleF.Inflate(seg, 1, 1), Color.FromArgb(100, 210, 255), Color.FromArgb(255, 159, 10), 0f)) g.FillPath(b, p);
                if (i == 0)
                {
                    float dot = bx + bw * (float)Math.Max(0, Math.Min(1, (d.Temp - low) / span));
                    g.FillEllipse(Brushes.White, dot - 3 * s, by - 0.75f * s, 6 * s, 6 * s);
                }
            }
            y += 6 * s;

            if (weatherDetails)
            {
                string[] compass = AppLanguage.IsChinese ? new[] { "北", "东北", "东", "东南", "南", "西南", "西", "西北" } : new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
                string uv = d.Uv < 3 ? "Low" : d.Uv < 6 ? "Moderate" : d.Uv < 8 ? "High" : d.Uv < 11 ? "Very high" : "Extreme";
                string air = d.Aqi < 0 ? "Not available" : d.Aqi <= 50 ? "Good" : d.Aqi <= 100 ? "Moderate" : d.Aqi <= 150 ? "Unhealthy for some" : d.Aqi <= 200 ? "Unhealthy" : d.Aqi <= 300 ? "Very unhealthy" : "Hazardous";
                bool sun = d.Rise != null && d.Rise.Length > 0 && d.Set != null && d.Set.Length > 0;
                string[][] cells =
                {
                    new[] { "FEELS LIKE", WeatherFeed.Deg(d.Feels) + "°", AppLanguage.Format("Actual {0}°", WeatherFeed.Deg(d.Temp)) },
                    new[] { "HUMIDITY", Math.Round(d.Humidity) + "%", "Relative" },
                    new[] { "WIND", WeatherFeed.Speed(d.Wind), AppLanguage.Format("From {0}", compass[(int)Math.Round(d.WindDir / 45.0) % 8]) },
                    new[] { "UV INDEX", Math.Round(d.Uv).ToString(), uv },
                    new[] { "CHANCE OF RAIN", d.DRain[0] + "%", "Today" },
                    new[] { "AIR QUALITY", d.Aqi < 0 ? "--" : Math.Round(d.Aqi).ToString(), air },
                    new[] { "SUNRISE", sun ? WeatherFeed.Clock(WeatherFeed.At(d.Rise[0])) : "--", "Local time" },
                    new[] { "SUNSET", sun ? WeatherFeed.Clock(WeatherFeed.At(d.Set[0])) : "--", "Local time" }
                };
                float cell = (w - 6 * s) / 2;
                for (int i = 0; i < cells.Length; i++)
                {
                    var b = new RectangleF(x + (i % 2) * (cell + 6 * s), y + (i / 2) * 57 * s, cell, 51 * s);
                    using (GraphicsPath p = Layered.RoundedRect(b, 10 * s))
                    using (var fill = new SolidBrush(Color.FromArgb(46, 0, 0, 0))) g.FillPath(fill, p);
                    WxArt.Text(g, cells[i][0], 9.5f * s, true, dim, b.X + 9 * s, b.Y + 3 * s, b.Width - 14 * s, 14 * s);
                    WxArt.Text(g, cells[i][1], 17 * s, false, white, b.X + 9 * s, b.Y + 16 * s, b.Width - 14 * s, 21 * s);
                    WxArt.Text(g, cells[i][2], 9.5f * s, false, dim, b.X + 9 * s, b.Y + 36 * s, b.Width - 14 * s, 13 * s);
                }
                y += 228 * s;
            }

            float half = (w - 6 * s) / 2;
            WeatherButton(g, r, new RectangleF(x, y + 2 * s, half, 28 * s), weatherDetails ? "Hide Details" : "Show Details", () => { weatherDetails = !weatherDetails; SetRows(WeatherRows()); });
            WeatherButton(g, r, new RectangleF(x + half + 6 * s, y + 2 * s, half, 28 * s), "Change Location…", () => { BeginClose(); SettingsForm.ShowSettings("island-widgets"); });
            y += 34 * s;
            var foot = new RectangleF(x, y, w, 18 * s);
            WxArt.Text(g, (WeatherFeed.Failed ? AppLanguage.Text("Offline · ") : "") + AppLanguage.Format("Updated {0} · Open-Meteo · Refresh", WeatherFeed.Clock(d.Fetched.ToLocalTime())), 10 * s, false, dim, foot.X, foot.Y, foot.Width, foot.Height, StringAlignment.Center);
            r.Hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(foot), WeatherFeed.Poke));
            g.Restore(state);
        }

        static void WeatherRule(Graphics g, float x, float y, float w)
        {
            using (var line = new Pen(Color.FromArgb(40, 255, 255, 255))) g.DrawLine(line, x, y, x + w, y);
        }

        static void WeatherButton(Graphics g, PanelRow r, RectangleF b, string text, Action click)
        {
            using (GraphicsPath p = Layered.RoundedRect(b, b.Height / 2))
            using (var fill = new SolidBrush(Color.FromArgb(52, 255, 255, 255))) g.FillPath(fill, p);
            WxArt.Text(g, text, 12 * PanelRow.Scale, true, Color.White, b.X, b.Y, b.Width, b.Height, StringAlignment.Center);
            r.Hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(b), click));
        }
    }
}
