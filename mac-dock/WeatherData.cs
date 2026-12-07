// Weather data (Open-Meteo, no key). Nothing goes online unless NetCfg.Weather (the master internet switch plus
// "Fetch weather") is on, and only while
// something on screen asks for it: Ensure() fetches when the cached answer is 15 minutes old. There is no background loop.
// Requests carry coordinates only; a typed city name is sent only to Open-Meteo's geocoding search. With no chosen
// city, Windows location is used if Windows already permits it, else the internet connection (ipwho.is); every 6 hours at most.
// Settings (dock.txt): allowInternet, island-weather-online, weather-place (name|lat|lon), island-city, weather-win, weather-ip,weather-temp, weather-wind, weather-clock.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MacDock
{
    // One answer, in metric units. Times are the place's own local time.
    sealed class WxData
    {
        public string Key, Place;
        public double Lat, Lon;
        public int Offset;                  // the place's UTC offset in seconds
        public DateTime Fetched;            // UTC
        public double Temp, Feels, Humidity, Wind, WindDir, Uv, Aqi = -1;
        public int Code;
        public bool Day;
        public string[] HTime, DTime, Rise, Set;
        public double[] HTemp, DMax, DMin, DUv;
        public int[] HCode, HRain, HDay, DCode, DRain;
    }

    sealed class WxPlace
    {
        public string Name, Query;          // Query: a typed city that still needs its coordinates
        public double Lat, Lon;
        public bool Auto, FromIp, FromWin;
        public string Key { get { return Query != null ? "q:" + Query : Name + "|" + WeatherFeed.Num(Lat) + "|" + WeatherFeed.Num(Lon); } }
    }

    static class WeatherFeed
    {
        // Main cities of the Cities table, so the automatic location never sends a name.
        static readonly string[] Coords =
        {
            "New Delhi,28.61,77.21", "Mumbai,19.07,72.88", "Bengaluru,12.97,77.59", "Kolkata,22.57,88.36", "London,51.51,-0.13", "Dublin,53.35,-6.26",
            "Paris,48.86,2.35", "Madrid,40.42,-3.70", "Berlin,52.52,13.41", "Rome,41.90,12.50", "Amsterdam,52.37,4.90", "Moscow,55.76,37.62",
            "Istanbul,41.01,28.98", "Cairo,30.04,31.24", "Johannesburg,-26.20,28.05", "Dubai,25.20,55.27", "Karachi,24.86,67.01", "Dhaka,23.81,90.41",
            "Kathmandu,27.72,85.32", "Bangkok,13.76,100.50", "Jakarta,-6.21,106.85", "Singapore,1.35,103.82", "Hong Kong,22.32,114.17",
            "Beijing,39.90,116.41", "Shanghai,31.23,121.47", "Tokyo,35.68,139.69", "Seoul,37.57,126.98", "Sydney,-33.87,151.21",
            "Melbourne,-37.81,144.96", "Auckland,-36.85,174.76", "New York,40.71,-74.01", "Toronto,43.65,-79.38", "Chicago,41.88,-87.63",
            "Denver,39.74,-104.99", "Los Angeles,34.05,-118.24", "San Francisco,37.77,-122.42", "Vancouver,49.28,-123.12", "Honolulu,21.31,-157.86",
            "Sao Paulo,-23.55,-46.63", "Buenos Aires,-34.60,-58.38"
        };

        const int Minutes = 15;
        static readonly object gate = new object();
        static volatile WxData data;
        static volatile bool busy, failed, unknown;
        static bool loaded;
        static DateTime next = DateTime.MinValue;
        static string tried;
        public static WxData Test;          // the --weather-shot check: shown instead of the cache, nothing is saved

        public static bool NetOn { get { return Test != null || NetCfg.Weather; } }
        static string CachePath { get { return Path.Combine(AppPaths.DataDir, "weather.cache"); } }
        internal static string Num(double v) { return Math.Round(v, 2).ToString(CultureInfo.InvariantCulture); }

        static WxPlace Known(string city)
        {
            foreach (string row in Coords)
            {
                string[] p = row.Split(',');
                if (string.Equals(p[0], city, StringComparison.OrdinalIgnoreCase))
                    return new WxPlace { Name = p[0], Lat = double.Parse(p[1], CultureInfo.InvariantCulture), Lon = double.Parse(p[2], CultureInfo.InvariantCulture) };
            }
            return null;
        }

        static WxPlace Saved(string key) // "name|lat|lon"
        {
            string[] p = (SetCfg.Get(key) ?? "").Split('|');
            double lat, lon;
            return p.Length == 3 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat) && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out lon)
                ? new WxPlace { Name = p[0], Lat = lat, Lon = lon } : null;
        }

        static DateTime detectNext = DateTime.MinValue;
        static object Field(Dictionary<string, object> d, string key) { object o; d.TryGetValue(key, out o); return o; }

        // True only when location is already on for the device, the user and desktop apps, so nothing prompts.
        static bool WindowsAllows()
        {
            const string key = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location";
            Func<string, bool> on = k => string.Equals(Microsoft.Win32.Registry.GetValue(k, "Value", null) as string, "Allow", StringComparison.OrdinalIgnoreCase);
            return on(@"HKEY_LOCAL_MACHINE\" + key) && on(@"HKEY_CURRENT_USER\" + key) && on(@"HKEY_CURRENT_USER\" + key + @"\NonPackaged");
        }

        static bool DetectWindows()
        {
            try
            {
                if (!WindowsAllows()) { if (SetCfg.Get("weather-win") != null) SetCfg.Set("weather-win", null, true); return false; }
                var geo = new Windows.Devices.Geolocation.Geolocator { DesiredAccuracyInMeters = 500 };
                var at = WinRt.Wait(geo.GetGeopositionAsync(), 15000).Coordinate.Point.Position;
                if (NetOn)
                {
                    string name = PlaceName(at.Latitude, at.Longitude);
                    if (name == null) { WxPlace old = Saved("weather-win"); if (old != null && old.Name != "Current location") name = old.Name; }
                    SetCfg.Set("weather-win", (name ?? "Current location") + "|" + Num(at.Latitude) + "|" + Num(at.Longitude), true);
                }
                return true;
            }
            catch (Exception e) { Program.Log("Windows location: " + e.Message); return SetCfg.Get("weather-win") != null; }
        }

        // Place name for coordinates (coordinates only are sent). Null when it can't be found.
        static string PlaceName(double lat, double lon)
        {
            try
            {
                var r = Web.Json("https://api.bigdatacloud.net/data/reverse-geocode-client?localityLanguage=en&latitude=" + Num(lat) + "&longitude=" + Num(lon));
                foreach (string k in new[] { "city", "locality", "principalSubdivision" })
                {
                    string n = Convert.ToString(Field(r, k)).Replace('|', ' ').Trim();
                    if (n.Length > 0) return n;
                }
            }
            catch (Exception e) { Program.Log("Place name: " + e.Message); }
            return null;
        }

        // Windows location, else the city of the public IP address. Runs on a worker thread; a failure keeps the last answer.
        static void Detect()
        {
            detectNext = DateTime.UtcNow.AddMinutes(10);
            if (DetectWindows()) { detectNext = DateTime.UtcNow.AddHours(6); return; }
            try
            {
                var loc = Web.Json("https://ipwho.is/?fields=success,city,latitude,longitude");
                string city = Convert.ToString(Field(loc, "city")).Replace('|', ' ').Trim();
                if (city.Length == 0 || Field(loc, "latitude") == null || Field(loc, "longitude") == null) return;
                if (NetOn) SetCfg.Set("weather-ip", city + "|" + Num(Val(loc["latitude"])) + "|" + Num(Val(loc["longitude"])), true);
                detectNext = DateTime.UtcNow.AddHours(6);
            }
            catch (Exception e) { Program.Log("Weather location: " + e.Message); }
        }

        // The chosen search result, else the typed city, else the city of the internet connection, else the main city
        // of the Windows time zone.
        public static WxPlace Where()
        {
            WxPlace chosen = Saved("weather-place");
            if (chosen != null) return chosen;
            string typed = (SetCfg.Get("island-city") ?? "").Trim();
            if (typed.Length > 0) return Known(typed) ?? new WxPlace { Name = typed, Query = typed };
            WxPlace win = Saved("weather-win");
            if (win != null) { win.Auto = win.FromWin = true; return win; }
            WxPlace auto = Saved("weather-ip");
            bool ip = auto != null;
            if (!ip) auto = Known(Cities.ForZone(TimeZoneInfo.Local.Id)) ?? Known("London");
            auto.Auto = true; auto.FromIp = ip;
            return auto;
        }

        // The cached answer for the current place (kept up to 12 hours, with its age shown).
        public static WxData Data
        {
            get
            {
                if (Test != null) return Test;
                lock (gate) if (!loaded) { loaded = true; LoadCache(); }
                WxData d = data;
                return d != null && d.Key == Where().Key && (DateTime.UtcNow - d.Fetched).TotalHours < 12 ? d : null;
            }
        }

        // What to say when there is nothing to show.
        public static string Status
        {
            get { return !NetCfg.Allowed && Test == null ? NetCfg.Blocked : !NetOn ? "Turn on weather in Settings" : unknown ? "City not found" : failed ? "Could not reach Open-Meteo" : "Loading weather…"; }
        }
        public static bool Failed { get { return failed; } }

        // Called by whatever is showing weather right now.
        public static void Ensure()
        {
            if (Test != null || !NetOn || busy) return;
            WxPlace p = Where();
            WxData d = Data;
            bool detect = p.Auto && DateTime.UtcNow >= detectNext;
            if (!detect && d != null && (DateTime.UtcNow - d.Fetched).TotalMinutes < Minutes) return;
            lock (gate)
            {
                if (busy || (!detect && p.Key == tried && DateTime.UtcNow < next)) return;
                if (p.Key != tried) failed = unknown = false;
                busy = true; tried = p.Key; next = DateTime.UtcNow.AddMinutes(2);
            }
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    if (detect)
                    {
                        Detect();
                        p = Where();
                        lock (gate) tried = p.Key;
                        WxData have = Data;
                        if (have != null && (DateTime.UtcNow - have.Fetched).TotalMinutes < Minutes) { busy = false; return; }
                    }
                    WxData w = Fetch(p);
                    unknown = w == null; failed = false;
                    if (w != null && NetOn)
                    {
                        data = w;
                        try { Directory.CreateDirectory(AppPaths.DataDir); File.WriteAllText(CachePath, new JavaScriptSerializer().Serialize(w), Encoding.UTF8); }
                        catch (Exception e) { Program.Log(e); }
                    }
                }
                catch (Exception e) { Program.Log(e); failed = true; }
                busy = false;
            });
        }

        // A tap on "refresh": allowed once a minute.
        public static void Poke()
        {
            lock (gate)
            {
                WxData d = data;
                if (busy || (d != null && !failed && (DateTime.UtcNow - d.Fetched).TotalMinutes < 1)) return;
                if (d != null) d.Fetched = DateTime.UtcNow.AddMinutes(-Minutes);
                next = detectNext = DateTime.MinValue;
            }
            Ensure();
        }

        static void LoadCache()
        {
            try
            {
                if (!File.Exists(CachePath)) return;
                WxData d = new JavaScriptSerializer { MaxJsonLength = 1 << 20 }.Deserialize<WxData>(File.ReadAllText(CachePath, Encoding.UTF8));
                if (d == null || d.Key == null || d.HTime == null || d.DTime == null) return; // an older MacDock's cache
                d.Fetched = d.Fetched.ToUniversalTime();
                data = d;
            }
            catch (Exception e) { Program.Log("Weather cache: " + e.Message); }
        }

        // City search: name, "region, country", latitude, longitude.
        public static List<string[]> Search(string name)
        {
            var found = new List<string[]>();
            var geo = Web.Json("https://geocoding-api.open-meteo.com/v1/search?count=6&format=json&name=" + Uri.EscapeDataString(name));
            object res;
            if (!geo.TryGetValue("results", out res)) return found;
            foreach (Dictionary<string, object> r in (IList)res)
            {
                object region, country;
                r.TryGetValue("admin1", out region); r.TryGetValue("country", out country);
                string place = region == null ? "" + country : country == null ? "" + region : region + ", " + country;
                found.Add(new[] { Convert.ToString(r["name"]).Replace('|', ' '), place, Num(Val(r["latitude"])), Num(Val(r["longitude"])) });
            }
            return found;
        }

        static double Val(object o) { return o == null ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture); }
        static double[] Doubles(Dictionary<string, object> d, string key) { var l = (IList)d[key]; var a = new double[l.Count]; for (int i = 0; i < a.Length; i++) a[i] = Val(l[i]); return a; }
        static int[] Ints(Dictionary<string, object> d, string key) { double[] v = Doubles(d, key); return Array.ConvertAll(v, x => (int)Math.Round(x)); }
        static string[] Strings(Dictionary<string, object> d, string key) { var l = (IList)d[key]; var a = new string[l.Count]; for (int i = 0; i < a.Length; i++) a[i] = Convert.ToString(l[i]); return a; }

        // Null when a typed city is unknown. Runs on a worker thread.
        public static WxData Fetch(WxPlace p)
        {
            string key = p.Key, name = p.Name;
            double lat = p.Lat, lon = p.Lon;
            if (p.Query != null)
            {
                List<string[]> hit = Search(p.Query);
                if (hit.Count == 0) return null;
                name = hit[0][0];
                lat = double.Parse(hit[0][2], CultureInfo.InvariantCulture); lon = double.Parse(hit[0][3], CultureInfo.InvariantCulture);
            }
            string at = "latitude=" + Num(lat) + "&longitude=" + Num(lon) + "&timezone=auto";
            var all = Web.Json("https://api.open-meteo.com/v1/forecast?" + at
                + "&current=temperature_2m,apparent_temperature,relative_humidity_2m,is_day,weather_code,wind_speed_10m,wind_direction_10m,uv_index"
                + "&hourly=temperature_2m,weather_code,precipitation_probability,is_day&forecast_hours=25"
                + "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max,sunrise,sunset,uv_index_max&forecast_days=7&models=icon_global");
            var c = (Dictionary<string, object>)all["current"];
            var h = (Dictionary<string, object>)all["hourly"];
            var d = (Dictionary<string, object>)all["daily"];
            var w = new WxData
            {
                Key = key, Place = name, Lat = lat, Lon = lon, Offset = (int)Val(all["utc_offset_seconds"]), Fetched = DateTime.UtcNow,
                Temp = Val(c["temperature_2m"]), Feels = Val(c["apparent_temperature"]), Humidity = Val(c["relative_humidity_2m"]),
                Wind = Val(c["wind_speed_10m"]), WindDir = Val(c["wind_direction_10m"]), Uv = Val(c["uv_index"]),
                Code = (int)Val(c["weather_code"]), Day = Val(c["is_day"]) > 0,
                HTime = Strings(h, "time"), HTemp = Doubles(h, "temperature_2m"), HCode = Ints(h, "weather_code"), HRain = Ints(h, "precipitation_probability"), HDay = Ints(h, "is_day"),
                DTime = Strings(d, "time"), DCode = Ints(d, "weather_code"), DMax = Doubles(d, "temperature_2m_max"), DMin = Doubles(d, "temperature_2m_min"),
                DRain = Ints(d, "precipitation_probability_max"), Rise = Strings(d, "sunrise"), Set = Strings(d, "sunset"), DUv = Doubles(d, "uv_index_max")
            };
            try
            {
                var uv = Web.Json("https://api.open-meteo.com/v1/forecast?" + at + "&current=uv_index&daily=uv_index_max&forecast_days=7");
                w.Uv = Val(((Dictionary<string, object>)uv["current"])["uv_index"]);
                w.DUv = Doubles((Dictionary<string, object>)uv["daily"], "uv_index_max");
            }
            catch (Exception e) { Program.Log("Weather UV: " + e.Message); }
            try
            {
                var air = (Dictionary<string, object>)Web.Json("https://air-quality-api.open-meteo.com/v1/air-quality?current=us_aqi&" + at)["current"];
                if (air["us_aqi"] != null) w.Aqi = Val(air["us_aqi"]);
            }
            catch (Exception e) { Program.Log("Weather air quality: " + e.Message); }
            return w;
        }

        // ---------- units ----------

        public static bool Fahrenheit
        {
            get { string v = SetCfg.Get("weather-temp"); return v == "f" || (v != "c" && UserRegion.Fahrenheit); } // the region's unit unless chosen
        }
        public static int Deg(double celsius) { return (int)Math.Round(Fahrenheit ? celsius * 9 / 5 + 32 : celsius, MidpointRounding.AwayFromZero); }
        public static string Speed(double kmh) { string unit = SetCfg.Get("weather-wind"); return unit == "mph" || (unit != "kmh" && UserRegion.Miles) ? Math.Round(kmh * 0.621371) + " mph" : Math.Round(kmh) + " km/h"; }
        public static bool Hours24
        {
            get { string v = SetCfg.Get("weather-clock"); return v == "24" || (v != "12" && CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H")); }
        }
        public static DateTime At(string iso)
        {
            DateTime t;
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : DateTime.MinValue;
        }
        public static string Clock(DateTime t) { return AppLanguage.FormatTime(t, Hours24); }
        public static string Hour(DateTime t) { return AppLanguage.FormatHour(t, Hours24); }

        // ---------- the older, smaller view the idle island and the other cards read (display units) ----------

        static Weather shown; static WxData shownFrom; static bool shownF;

        public static Weather Current
        {
            get
            {
                if (!NetOn) return null;
                WxData d = Data;
                if (d == null || d.DMax.Length == 0) return null;
                bool f = Fahrenheit;
                if (shown == null || shownFrom != d || shownF != f)
                {
                    shownFrom = d; shownF = f;
                    shown = new Weather
                    {
                        City = d.Place, Temp = Deg(d.Temp), High = Deg(d.DMax[0]), Low = Deg(d.DMin[0]), Code = d.Code, Day = d.Day, Fetched = d.Fetched,
                        Lat = d.Lat, Lon = d.Lon
                    };
                }
                return shown;
            }
        }

        // The weather location, known without going online (for the sun, moon and air quality widgets).
        public static Weather Location
        {
            get
            {
                WxData d = Data;
                if (d != null) return new Weather { City = d.Place, Lat = d.Lat, Lon = d.Lon };
                WxPlace p = Where();
                return p.Query != null ? null : new Weather { City = p.Name, Lat = p.Lat, Lon = p.Lon };
            }
        }
    }
}
