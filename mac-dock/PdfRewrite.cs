// Rewrites a PDF smaller without turning pages into pictures, so text stays selectable: metadata and unused objects
// are dropped, identical resources merged, streams recompressed into object and xref streams, and (when asked)
// embedded JPEG/Flate pictures re-encoded. Anything not understood is copied byte for byte.
// Encrypted files and unreadable structures throw.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MacDock
{
    static class Zlib
    {
        public static byte[] Pack(byte[] data)
        {
            var ms = new MemoryStream();
            ms.WriteByte(0x78); ms.WriteByte(0xDA);
            if (data.Length == 0) { ms.WriteByte(3); ms.WriteByte(0); } // DeflateStream writes nothing at all for no data
            else using (var d = new DeflateStream(ms, CompressionLevel.Optimal, true)) d.Write(data, 0, data.Length);
            uint a = 1, b = 0;
            for (int i = 0; i < data.Length; )
            {
                int end = Math.Min(data.Length, i + 5000);
                for (; i < end; i++) { a += data[i]; b += a; }
                a %= 65521; b %= 65521;
            }
            uint sum = (b << 16) | a;
            for (int s = 24; s >= 0; s -= 8) ms.WriteByte((byte)(sum >> s));
            return ms.ToArray();
        }

        public static byte[] Unpack(byte[] data)
        {
            if (data == null || data.Length < 2) return new byte[0];
            using (var src = new MemoryStream(data, 2, data.Length - 2))
            using (var d = new DeflateStream(src, CompressionMode.Decompress))
            using (var o = new MemoryStream())
            {
                var buf = new byte[65536];
                int n;
                while ((n = d.Read(buf, 0, buf.Length)) > 0)
                {
                    o.Write(buf, 0, n);
                    if (o.Length > 400 * 1024 * 1024) throw new IOException("PDF stream too large");
                }
                return o.ToArray();
            }
        }
    }

    sealed class PdfRewrite
    {
        // Parsed objects: PDict, List<object>, PName, PRef, PRaw (numbers, strings, true/false/null, kept as written).
        sealed class PName { public string V; public PName(string v) { V = v; } }
        sealed class PRaw { public string V; public PRaw(string v) { V = v; } }
        sealed class PRef { public int N; public PRef(int n) { N = n; } }
        sealed class PDict : Dictionary<string, object> { public byte[] Stream; }

        static readonly Encoding L1 = Encoding.GetEncoding(28591);

        readonly Dictionary<int, object> objs = new Dictionary<int, object>();
        readonly PDict trailer = new PDict();
        public bool HasText;
        public int PictureCount { get { return pictures.Count; } }
        readonly List<int> pictures = new List<int>();   // objects holding a picture that can be re-encoded

        // ---------- reading ----------

        string s; int p;

        public static PdfRewrite Open(byte[] file)
        {
            var r = new PdfRewrite();
            r.Read(file);
            return r;
        }

        void Read(byte[] file)
        {
            s = L1.GetString(file);
            var head = new Regex(@"(?<![0-9])(\d{1,9})[\x00\t\n\f\r ]+\d{1,5}[\x00\t\n\f\r ]+obj(?![A-Za-z])|(?<![A-Za-z])trailer(?![A-Za-z])");
            int at = 0;
            while (true)
            {
                Match m = head.Match(s, at);
                if (!m.Success) break;
                p = m.Index + m.Length;
                if (!m.Groups[1].Success)
                {
                    var t = Parse(0) as PDict;
                    if (t != null) TakeTrailer(t);
                    at = p;
                    continue;
                }
                int num = int.Parse(m.Groups[1].Value);
                object o = Parse(0);
                var d = o as PDict;
                Skip();
                if (d != null && string.CompareOrdinal(s, p, "stream", 0, 6) == 0)
                {
                    p += 6;
                    if (p < s.Length && s[p] == '\r') p++;
                    if (p < s.Length && s[p] == '\n') p++;
                    int len = StreamLength(d, p);
                    d.Stream = new byte[len];
                    Array.Copy(file, p, d.Stream, 0, len);
                    p += len;
                    int end = s.IndexOf("endstream", p, StringComparison.Ordinal);
                    if (end < 0) throw new IOException("Damaged PDF (a stream has no end)");
                    p = end + 9;
                }
                at = p;
                string type = d == null ? null : NameOf(d, "Type");
                if (type == "XRef") { TakeTrailer(d); continue; }
                if (type == "ObjStm") { Expand(d); continue; }
                objs[num] = o; // a later definition (incremental save) replaces an earlier one
            }
            s = null;
            if (trailer.ContainsKey("Encrypt")) throw new IOException("This PDF is password-protected or locked, so it can't be rewritten");
            var root = Get(trailer, "Root") as PDict;
            if (root == null || !(Get(root, "Pages") is PDict)) throw new IOException("Can't read this PDF's structure");
        }

        void TakeTrailer(PDict t)
        {
            foreach (string k in new[] { "Root", "Encrypt", "ID" }) if (t.ContainsKey(k)) trailer[k] = t[k];
        }

        int StreamLength(PDict d, int start)
        {
            if (start < 0 || start > s.Length) throw new IOException("Damaged PDF (bad stream start)");
            object l; d.TryGetValue("Length", out l);
            int n = -1;
            var raw = l as PRaw;
            if (raw != null) int.TryParse(raw.V, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
            var rf = l as PRef;
            if (rf != null)
            {
                var m = Regex.Matches(s, @"(?<![0-9])" + rf.N + @"[\t\n\f\r ]+\d+[\t\n\f\r ]+obj[\t\n\f\r ]*(\d+)");
                if (m.Count > 0) int.TryParse(m[m.Count - 1].Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
            }
            if (n >= 0 && n <= s.Length - start)
            {
                int q = start + n;
                int lim = s.Length - q < 4 ? s.Length : q + 4;
                while (q < lim && s[q] <= ' ') q++;
                if (q <= s.Length - 9 && string.CompareOrdinal(s, q, "endstream", 0, 9) == 0) return n;
            }
            int end = s.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) throw new IOException("Damaged PDF (a stream has no end)");
            if (end > start && s[end - 1] == '\n') end--;
            if (end > start && s[end - 1] == '\r') end--;
            return end - start;
        }

        void Expand(PDict d)
        {
            if (d == null || d.Stream == null) throw new IOException("Damaged PDF (object stream has no stream)");
            byte[] data = Decode(d);
            if (data == null) throw new IOException("This PDF uses a compression that can't be rewritten");
            int n, first;
            if (!TryGetStrictInt(d, "N", out n) || !TryGetStrictInt(d, "First", out first)
                || n < 0 || first < 0 || first > data.Length || n > data.Length)
                throw new IOException("Damaged PDF (invalid object stream header)");
            string outer = s; int op = p;
            try
            {
                s = L1.GetString(data); p = 0;
                var index = new List<int[]>();
                for (int i = 0; i < n; i++)
                {
                    var numRaw = Parse(-1) as PRaw;
                    var offRaw = Parse(-1) as PRaw;
                    int objNum, off;
                    if (numRaw == null || offRaw == null
                        || !int.TryParse(numRaw.V, NumberStyles.Integer, CultureInfo.InvariantCulture, out objNum)
                        || !int.TryParse(offRaw.V, NumberStyles.Integer, CultureInfo.InvariantCulture, out off)
                        || objNum < 0 || off < 0 || off > s.Length - first)
                        throw new IOException("Damaged PDF (invalid object stream index)");
                    index.Add(new[] { objNum, off });
                }
                foreach (int[] e in index)
                {
                    p = first + e[1];
                    objs[e[0]] = Parse(0);
                }
            }
            finally
            {
                s = outer; p = op;
            }
        }

        void Skip()
        {
            while (p < s.Length)
            {
                char c = s[p];
                if (c == '%') { while (p < s.Length && s[p] != '\n' && s[p] != '\r') p++; }
                else if (c == ' ' || c == '\n' || c == '\r' || c == '\t' || c == '\f' || c == '\0') p++;
                else break;
            }
        }

        static bool Delimiter(char c) { return c <= ' ' || "()<>[]{}/%".IndexOf(c) >= 0; }

        // depth -1: a bare token (no "n g R" lookahead).
        object Parse(int depth)
        {
            if (depth > 100) throw new IOException("Damaged PDF (nested too deeply)");
            Skip();
            if (p >= s.Length) throw new IOException("Damaged PDF (ends early)");
            char c = s[p];
            int from = p;
            if (c == '<' && p + 1 < s.Length && s[p + 1] == '<')
            {
                p += 2;
                var d = new PDict();
                while (true)
                {
                    Skip();
                    if (p + 1 < s.Length && s[p] == '>' && s[p + 1] == '>') { p += 2; return d; }
                    var key = Parse(depth + 1) as PName;
                    if (key == null) throw new IOException("Damaged PDF (bad dictionary)");
                    d[key.V] = Parse(depth + 1);
                }
            }
            if (c == '<') { int e = s.IndexOf('>', p); if (e < 0) throw new IOException("Damaged PDF (bad string)"); p = e + 1; return new PRaw(s.Substring(from, p - from)); }
            if (c == '(')
            {
                int open = 0;
                for (; p < s.Length; p++)
                {
                    if (s[p] == '\\') p++;
                    else if (s[p] == '(') open++;
                    else if (s[p] == ')' && --open == 0) { p++; return new PRaw(s.Substring(from, p - from)); }
                }
                throw new IOException("Damaged PDF (bad string)");
            }
            if (c == '[')
            {
                p++;
                var l = new List<object>();
                while (true)
                {
                    Skip();
                    if (p < s.Length && s[p] == ']') { p++; return l; }
                    l.Add(Parse(depth + 1));
                }
            }
            if (c == '/') { p++; while (p < s.Length && !Delimiter(s[p])) p++; return new PName(s.Substring(from + 1, p - from - 1)); }
            while (p < s.Length && !Delimiter(s[p])) p++;
            if (p == from) throw new IOException("Damaged PDF (unexpected character)");
            string word = s.Substring(from, p - from);
            int num;
            if (depth >= 0 && int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out num))
            {
                int back = p;
                Skip();
                int g = p;
                while (p < s.Length && char.IsDigit(s[p])) p++;
                if (p > g) { Skip(); if (p < s.Length && s[p] == 'R' && (p + 1 >= s.Length || Delimiter(s[p + 1]))) { p++; return new PRef(num); } }
                p = back;
            }
            return new PRaw(word);
        }

        // ---------- helpers ----------

        object Resolve(object o)
        {
            for (int i = 0; i < 32; i++)
            {
                var r = o as PRef;
                if (r == null) return o;
                if (!objs.TryGetValue(r.N, out o)) return null;
            }
            return null;
        }
        object Get(PDict d, string key) { object o; return d.TryGetValue(key, out o) ? Resolve(o) : null; }
        string NameOf(PDict d, string key) { var n = Get(d, key) as PName; return n == null ? null : n.V; }
        int Int(PDict d, string key)
        {
            var r = Get(d, key) as PRaw;
            double v;
            return r != null && double.TryParse(r.V, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (int)v : 0;
        }

        List<string> Filters(PDict d)
        {
            object f = Get(d, "Filter");
            var n = f as PName;
            if (n != null) return new List<string> { n.V };
            var l = f as List<object>;
            return l == null ? new List<string>() : l.Select(x => { var m = Resolve(x) as PName; return m == null ? "?" : m.V; }).ToList();
        }

        PDict Parms(PDict d)
        {
            object o = Get(d, "DecodeParms");
            var l = o as List<object>;
            if (l != null) o = l.Count > 0 ? Resolve(l[0]) : null;
            return o as PDict;
        }

        bool TryGetStrictInt(PDict d, string key, out int value)
        {
            value = 0;
            if (d == null || !d.ContainsKey(key)) return false;
            var r = Get(d, key) as PRaw;
            return r != null && int.TryParse(r.V, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        bool TryGetParamInt(PDict d, string key, int defaultValue, out int value)
        {
            if (d == null || !d.ContainsKey(key)) { value = defaultValue; return true; }
            return TryGetStrictInt(d, key, out value);
        }

        // The stream's bytes when it is plain or a single Flate filter (with or without a PNG predictor); otherwise null.
        byte[] Decode(PDict d)
        {
            if (d == null || d.Stream == null) return null;
            List<string> f = Filters(d);
            if (f.Count == 0) return d.Stream;
            if (f.Count != 1 || (f[0] != "FlateDecode" && f[0] != "Fl")) return null;
            byte[] data;
            try { data = Zlib.Unpack(d.Stream); } catch (InvalidDataException) { return null; }
            PDict parms = Parms(d);
            int predictor;
            if (!TryGetParamInt(parms, "Predictor", 1, out predictor)) return null;
            if (predictor == 1) return data;
            if (predictor < 10 || predictor > 15) return null;
            int colors, bits, columns;
            if (!TryGetParamInt(parms, "Colors", 1, out colors)
                || !TryGetParamInt(parms, "BitsPerComponent", 8, out bits)
                || !TryGetParamInt(parms, "Columns", 1, out columns))
                return null;
            if (colors < 1 || colors > 256 || columns < 1) return null;
            if (bits != 1 && bits != 2 && bits != 4 && bits != 8 && bits != 16) return null;
            long bitsPerPixel = (long)colors * bits;
            int bpp = (int)((bitsPerPixel + 7) / 8);
            if (bpp < 1) return null;
            if ((long)columns > (long.MaxValue - 7) / bitsPerPixel) return null;
            long rowLong = (bitsPerPixel * (long)columns + 7) / 8;
            if (rowLong < 1 || rowLong >= int.MaxValue) return null;
            long stride = rowLong + 1;
            long rowsLong = data.Length / stride;
            long outLen = rowsLong * rowLong;
            if (outLen < 0 || outLen > int.MaxValue) return null;
            int row = (int)rowLong, rows = (int)rowsLong, strideInt = (int)stride;
            var o = new byte[outLen];
            for (int y = 0; y < rows; y++)
            {
                int type = data[y * strideInt];
                for (int x = 0; x < row; x++)
                {
                    int a = x >= bpp ? o[y * row + x - bpp] : 0, b = y > 0 ? o[(y - 1) * row + x] : 0, c = x >= bpp && y > 0 ? o[(y - 1) * row + x - bpp] : 0, add = 0;
                    if (type == 1) add = a; else if (type == 2) add = b; else if (type == 3) add = (a + b) / 2;
                    else if (type == 4) { int q = a + b - c, pa = Math.Abs(q - a), pb = Math.Abs(q - b), pc = Math.Abs(q - c); add = pa <= pb && pa <= pc ? a : pb <= pc ? b : c; }
                    o[y * row + x] = (byte)(data[y * strideInt + 1 + x] + add);
                }
            }
            return o;
        }

        // ---------- clean up ----------

        static IEnumerable<PRef> Refs(object o)
        {
            var r = o as PRef;
            if (r != null) { yield return r; yield break; }
            IEnumerable<object> inner = o is PDict ? ((PDict)o).Values : o as IEnumerable<object>;
            if (inner == null) yield break;
            foreach (object x in inner) foreach (PRef y in Refs(x)) yield return y;
        }

        HashSet<int> Reachable()
        {
            var seen = new HashSet<int>();
            var todo = new Stack<PRef>(Refs(trailer["Root"]));
            while (todo.Count > 0)
            {
                int n = todo.Pop().N;
                object o;
                if (!objs.TryGetValue(n, out o) || !seen.Add(n)) continue;
                foreach (PRef r in Refs(o)) todo.Push(r);
            }
            return seen;
        }

        // Metadata, unused objects, recompression, duplicate resources; finds text and re-encodable pictures.
        public void Clean()
        {
            foreach (PDict d in objs.Values.OfType<PDict>().ToList())
            {
                d.Remove("Metadata"); d.Remove("PieceInfo"); d.Remove("Thumb"); d.Remove("LastModified");
                if (d.Stream != null) d.Remove("Length");
            }
            HashSet<int> live = Reachable();
            foreach (int n in objs.Keys.ToList()) if (!live.Contains(n)) objs.Remove(n);
            HasText = FindText();
            foreach (PDict d in objs.Values.OfType<PDict>())
            {
                if (d.Stream == null) continue;
                List<string> f = Filters(d);
                if (f.Count == 0) { byte[] z = Zlib.Pack(d.Stream); if (z.Length + 20 < d.Stream.Length) { d.Stream = z; d["Filter"] = new PName("FlateDecode"); d.Remove("DecodeParms"); } }
                else if (f.Count == 1 && f[0] == "FlateDecode" && Parms(d) == null)
                {
                    byte[] raw = Decode(d);
                    if (raw == null) continue;
                    byte[] z = Zlib.Pack(raw);
                    if (z.Length < d.Stream.Length) d.Stream = z;
                }
            }
            Merge();
            var masks = new HashSet<int>();
            foreach (PDict d in objs.Values.OfType<PDict>())
                foreach (string k in new[] { "SMask", "Mask" })
                { object o; if (d.TryGetValue(k, out o) && o is PRef) masks.Add(((PRef)o).N); }
            pictures.Clear();
            foreach (var kv in objs)
            {
                var d = kv.Value as PDict;
                if (d != null && d.Stream != null && !masks.Contains(kv.Key) && Reencodable(d)) pictures.Add(kv.Key);
            }
        }

        // Identical streams and font / graphics-state dictionaries become one object. Pages and the like are left alone.
        void Merge()
        {
            using (var sha = SHA256.Create())
                for (int round = 0; round < 6; round++)
                {
                    var first = new Dictionary<string, int>();
                    var swap = new Dictionary<int, int>();
                    foreach (int n in objs.Keys.OrderBy(x => x).ToList())
                    {
                        var d = objs[n] as PDict;
                        if (d == null) continue;
                        string type = NameOf(d, "Type");
                        if (d.Stream == null && type != "Font" && type != "FontDescriptor" && type != "ExtGState" && type != "Encoding") continue;
                        var ms = new MemoryStream();
                        Write(ms, d);
                        if (d.Stream != null) ms.Write(d.Stream, 0, d.Stream.Length);
                        string key = System.Convert.ToBase64String(sha.ComputeHash(ms.ToArray()));
                        int same;
                        if (first.TryGetValue(key, out same)) swap[n] = same; else first[key] = n;
                    }
                    if (swap.Count == 0) break;
                    foreach (int n in swap.Keys) objs.Remove(n);
                    foreach (object o in objs.Values)
                        foreach (PRef r in Refs(o)) { int to; if (swap.TryGetValue(r.N, out to)) r.N = to; }
                }
        }

        // True when any page or form draws text (also true when a content stream can't be read: assume the worst).
        bool FindText()
        {
            var content = new List<PDict>();
            foreach (PDict d in objs.Values.OfType<PDict>())
            {
                if (d.Stream != null && NameOf(d, "Subtype") == "Form") content.Add(d);
                if (NameOf(d, "Type") != "Page") continue;
                object c; if (!d.TryGetValue("Contents", out c)) continue;
                var list = Resolve(c) as List<object>;
                foreach (object x in list ?? new List<object> { c }) { var st = Resolve(x) as PDict; if (st != null && st.Stream != null) content.Add(st); }
            }
            var shows = new Regex(@"(?:\)|>|\])\s*(?:Tj|TJ|'|"")(?![A-Za-z])");
            foreach (PDict d in content)
            {
                byte[] raw = Decode(d);
                if (raw == null || shows.IsMatch(L1.GetString(raw))) return true;
            }
            return false;
        }

        // ---------- pictures ----------

        int Channels(PDict d)
        {
            object cs = Get(d, "ColorSpace");
            var n = cs as PName;
            if (n != null) return n.V == "DeviceRGB" ? 3 : n.V == "DeviceGray" ? 1 : 0;
            var l = cs as List<object>;
            if (l == null || l.Count < 2) return 0;
            var kind = Resolve(l[0]) as PName;
            var icc = Resolve(l[1]) as PDict;
            if (kind == null || kind.V != "ICCBased" || icc == null) return 0;
            int c = Int(icc, "N");
            return c == 1 || c == 3 ? c : 0;
        }

        bool Reencodable(PDict d)
        {
            if (NameOf(d, "Subtype") != "Image" || Int(d, "BitsPerComponent") != 8 || d.ContainsKey("ImageMask") || d.ContainsKey("Decode")) return false;
            if (Get(d, "Mask") is List<object>) return false; // colour-key masking needs exact sample values
            if (Channels(d) == 0 || d.Stream.Length < 4096) return false;
            long w = Int(d, "Width"), h = Int(d, "Height");
            if (w < 16 || h < 16 || w * h > 80000000) return false;
            List<string> f = Filters(d);
            return f.Count == 1 && (f[0] == "DCTDecode" || f[0] == "FlateDecode");
        }

        Bitmap Picture(PDict d)
        {
            if (Filters(d)[0] == "DCTDecode")
                using (var ms = new MemoryStream(d.Stream))
                using (var img = Image.FromStream(ms))
                    return new Bitmap(img);
            byte[] raw = Decode(d);
            int w = Int(d, "Width"), h = Int(d, "Height"), n = Channels(d);
            if (raw == null || raw.Length < (long)w * h * n) return null;
            var b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            BitmapData data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            var line = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * n;
                    line[x * 3] = raw[i + (n == 3 ? 2 : 0)]; line[x * 3 + 1] = raw[i + (n == 3 ? 1 : 0)]; line[x * 3 + 2] = raw[i];
                }
                Marshal.Copy(line, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), line.Length);
            }
            b.UnlockBits(data);
            return b;
        }

        sealed class Swap { public byte[] Data; public int W, H; }

        // Bytes used by all re-encodable pictures at this quality and scale; swaps holds the ones that got smaller.
        // encode(picture, width, height) returns a JPEG.
        long Try(double scale, Func<Bitmap, int, int, byte[]> encode, Dictionary<int, Swap> swaps)
        {
            long total = 0;
            swaps.Clear();
            foreach (int n in pictures)
            {
                var d = (PDict)objs[n];
                Swap made = null;
                try
                {
                    using (Bitmap b = Picture(d))
                        if (b != null)
                        {
                            int w = Math.Max(1, (int)Math.Round(b.Width * scale)), h = Math.Max(1, (int)Math.Round(b.Height * scale));
                            byte[] jpg = encode(b, w, h);
                            if (jpg.Length < d.Stream.Length) made = new Swap { Data = jpg, W = w, H = h };
                        }
                }
                catch (ArgumentException e) { Program.Log("pdf picture kept as is: " + e.Message); }
                if (made != null) swaps[n] = made;
                total += made != null ? made.Data.Length : d.Stream.Length;
            }
            return total;
        }

        // The smallest-loss version no larger than limit, or null. encode(picture, width, height, quality) returns a JPEG.
        public byte[] Fit(long limit, Func<Bitmap, int, int, int, byte[]> encode, out int quality, out double scale)
        {
            quality = 0; scale = 1; // quality 0: no picture was touched
            byte[] plain = Save(null);
            if (plain.Length <= limit) return plain;
            if (pictures.Count == 0) return null;
            long rest = plain.Length - pictures.Sum(n => (long)((PDict)objs[n]).Stream.Length);
            var swaps = new Dictionary<int, Swap>();
            Func<double, int, bool> fits = (k, q) => rest + Try(k, (b, w, h) => encode(b, w, h, q), swaps) <= limit;
            if (fits(1, 60))
            {
                int lo = 60, hi = 100;
                while (lo < hi) { int mid = (lo + hi + 1) / 2; if (fits(1, mid)) lo = mid; else hi = mid - 1; }
                quality = lo;
            }
            else if (fits(0.35, 60))
            {
                double lo = 0.35, hi = 1;
                for (int i = 0; i < 7; i++) { double mid = (lo + hi) / 2; if (fits(mid, 60)) lo = mid; else hi = mid; }
                quality = 60; scale = lo;
            }
            else if (fits(0.35, 30)) { quality = 30; scale = 0.35; }
            else return null;
            if (!fits(scale, quality)) return null;
            byte[] done = Save(swaps);
            return done.Length <= limit ? done : null;
        }

        // ---------- writing ----------

        static void Put(Stream o, string text) { byte[] b = L1.GetBytes(text); o.Write(b, 0, b.Length); }

        static void Write(Stream o, object v) { Write(o, v, null); }

        static void Write(Stream o, object v, Dictionary<int, int> map)
        {
            var d = v as PDict;
            var l = v as List<object>;
            if (d != null)
            {
                Put(o, "<<");
                foreach (var kv in d.OrderBy(x => x.Key, StringComparer.Ordinal)) { Put(o, "/" + kv.Key + " "); Write(o, kv.Value, map); }
                Put(o, ">>");
            }
            else if (l != null) { Put(o, "["); foreach (object x in l) { Write(o, x, map); Put(o, " "); } Put(o, "]"); }
            else if (v is PName) Put(o, "/" + ((PName)v).V + " ");
            else if (v is PRaw) Put(o, ((PRaw)v).V + " ");
            else
            {
                int n = ((PRef)v).N;
                if (map != null && !map.TryGetValue(n, out n)) Put(o, "null "); // a reference to nothing
                else Put(o, n + " 0 R ");
            }
        }

        // PDF 1.7 with objects packed into object streams and a compressed cross-reference stream.
        byte[] Save(Dictionary<int, Swap> swaps)
        {
            var order = objs.Keys.OrderBy(x => x).ToList();
            var map = new Dictionary<int, int>();
            for (int i = 0; i < order.Count; i++) map[order[i]] = i + 1;
            var entries = new SortedDictionary<int, long[]>(); // new number -> type, field 2, field 3
            var o = new MemoryStream();
            Put(o, "%PDF-1.7\n%âãÏÓ\n");
            var packed = new List<int>();
            foreach (int old in order)
            {
                var d = objs[old] as PDict;
                if (d == null || d.Stream == null) { packed.Add(old); continue; }
                byte[] data = d.Stream;
                var head = new PDict();
                foreach (var kv in d) head[kv.Key] = kv.Value;
                Swap sw;
                if (swaps != null && swaps.TryGetValue(old, out sw))
                {
                    data = sw.Data;
                    head["Filter"] = new PName("DCTDecode"); head.Remove("DecodeParms");
                    head["Width"] = new PRaw(sw.W.ToString()); head["Height"] = new PRaw(sw.H.ToString());
                    if (Channels(d) == 1) head["ColorSpace"] = new PName("DeviceRGB"); // the encoder writes three channels
                }
                head["Length"] = new PRaw(data.Length.ToString());
                entries[map[old]] = new long[] { 1, o.Position, 0 };
                Put(o, map[old] + " 0 obj\n"); Write(o, head, map); Put(o, "\nstream\n");
                o.Write(data, 0, data.Length);
                Put(o, "\nendstream\nendobj\n");
            }
            int next = order.Count + 1;
            for (int at = 0; at < packed.Count; at += 200)
            {
                var index = new StringBuilder();
                var body = new MemoryStream();
                int count = Math.Min(200, packed.Count - at), number = next++;
                for (int i = 0; i < count; i++)
                {
                    int old = packed[at + i];
                    index.Append(map[old]).Append(' ').Append(body.Position).Append(' ');
                    entries[map[old]] = new long[] { 2, number, i };
                    Write(body, objs[old], map); Put(body, "\n");
                }
                byte[] start = L1.GetBytes(index.ToString()), all = new byte[start.Length + body.Length];
                start.CopyTo(all, 0); body.ToArray().CopyTo(all, start.Length);
                byte[] z = Zlib.Pack(all);
                entries[number] = new long[] { 1, o.Position, 0 };
                Put(o, number + " 0 obj\n<</Type /ObjStm /N " + count + " /First " + start.Length + " /Filter /FlateDecode /Length " + z.Length + ">>\nstream\n");
                o.Write(z, 0, z.Length);
                Put(o, "\nendstream\nendobj\n");
            }
            int self = next;
            long xref = o.Position;
            entries[self] = new long[] { 1, xref, 0 };
            var table = new MemoryStream();
            for (int n = 0; n <= self; n++)
            {
                long[] e;
                if (!entries.TryGetValue(n, out e)) e = new long[] { 0, 0, 65535 };
                table.WriteByte((byte)e[0]);
                for (int sh = 24; sh >= 0; sh -= 8) table.WriteByte((byte)(e[1] >> sh));
                table.WriteByte((byte)(e[2] >> 8)); table.WriteByte((byte)e[2]);
            }
            byte[] tz = Zlib.Pack(table.ToArray());
            Put(o, self + " 0 obj\n<</Type /XRef /Size " + (self + 1) + " /W [1 4 2] /Root "); Write(o, trailer["Root"], map);
            object id; if (trailer.TryGetValue("ID", out id)) { Put(o, "/ID "); Write(o, id, map); }
            Put(o, "/Filter /FlateDecode /Length " + tz.Length + ">>\nstream\n");
            o.Write(tz, 0, tz.Length);
            Put(o, "\nendstream\nendobj\nstartxref\n" + xref + "\n%%EOF\n");
            return o.ToArray();
        }
    }
}
