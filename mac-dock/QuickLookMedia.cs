// Quick Look: audio waveform and trim, text search in PDFs (Windows OCR on the rendered pages), PDF markup and signature.
// Everything saved is a new copy next to the original.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.MediaProperties;
using Windows.Media.Ocr;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using BitmapData = System.Drawing.Imaging.BitmapData;

namespace MacDock
{
    sealed partial class QuickLookWindow
    {
        // ---------- audio: waveform and trim ----------
        float[] peaks;
        bool trimming;
        double trimFrom, trimTo = 1;
        int trimDrag = -1;                   // 0 start, 1 end, 2 seeking on the wave
        Rectangle saveTrimR, cancelTrimR;

        Rectangle WaveRect { get { return new Rectangle(P(24), Strip + P(44), Math.Max(10, ClientSize.Width - P(48)), Math.Max(10, ClientSize.Height - Strip - P(44) - P(66))); } }

        static void Transcode(string from, string toDir, string name, MediaEncodingProfile profile, TimeSpan? start, TimeSpan? stop, out string made)
        {
            StorageFile input = WinRt.Wait(StorageFile.GetFileFromPathAsync(Path.GetFullPath(from)));
            StorageFolder dir = WinRt.Wait(StorageFolder.GetFolderFromPathAsync(toDir));
            StorageFile output = WinRt.Wait(dir.CreateFileAsync(name, CreationCollisionOption.GenerateUniqueName));
            made = output.Path;
            var transcoder = new MediaTranscoder();
            if (start != null) transcoder.TrimStartTime = start.Value;
            if (stop != null) transcoder.TrimStopTime = stop.Value;
            PrepareTranscodeResult ready = WinRt.Wait(transcoder.PrepareFileTranscodeAsync(input, output, profile));
            if (!ready.CanTranscode) throw new InvalidOperationException(ready.FailureReason.ToString());
            var work = ready.TranscodeAsync();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (work.Status == AsyncStatus.Started)
            {
                if (clock.Elapsed.TotalMinutes > 5) { work.Cancel(); throw new TimeoutException("Transcoding took too long"); }
                Thread.Sleep(20);
            }
            if (work.Status != AsyncStatus.Completed) throw new InvalidOperationException(work.ErrorCode == null ? "Cancelled" : work.ErrorCode.Message);
        }

        void LoadWave()
        {
            if (new FileInfo(path).Length > 150000000) return;
            string file = path, scratch = Scratch;
            new Thread(() =>
            {
                string wav = null;
                try
                {
                    Transcode(file, scratch, Guid.NewGuid().ToString("N") + ".wav", MediaEncodingProfile.CreateWav(AudioEncodingQuality.Low), null, null, out wav);
                    float[] made = Peaks(wav, 240);
                    Post(() => { peaks = made; Invalidate(); }, null);
                }
                catch (Exception ex) { Program.Log("Quick Look waveform: " + ex.Message); }
                finally { if (wav != null) Drop(wav); }
            }) { IsBackground = true }.Start();
        }

        // 16-bit PCM, any channel count: the loudest sample of each slice.
        static float[] Peaks(string wav, int n)
        {
            using (var r = new BinaryReader(File.OpenRead(wav)))
            {
                r.BaseStream.Position = 12;
                while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                {
                    string id = new string(r.ReadChars(4));
                    long size = r.ReadUInt32();
                    if (id != "data") { r.BaseStream.Position += size + (size & 1); continue; }
                    size = Math.Min(size, r.BaseStream.Length - r.BaseStream.Position);
                    var made = new float[n];
                    long each = Math.Max(2, size / n / 2 * 2);
                    for (int i = 0; i < n; i++)
                    {
                        byte[] b = r.ReadBytes((int)Math.Min(each, 4000000));
                        int top = 0;
                        for (int k = 0; k + 1 < b.Length; k += 2) top = Math.Max(top, Math.Abs((int)BitConverter.ToInt16(b, k)));
                        made[i] = top / 32768f;
                    }
                    float max = Math.Max(0.05f, made.Max());
                    return made.Select(v => v / max).ToArray();
                }
            }
            return null;
        }

        void PaintWave(Graphics g)
        {
            Rectangle r = WaveRect;
            double done = length > 0 ? at / length : 0;
            float step = r.Width / (float)peaks.Length;
            Color rest = Theme.Light ? Color.FromArgb(70, 0, 0, 0) : Color.FromArgb(90, 255, 255, 255);
            using (var past = new Pen(Accent, Math.Max(1, step * 0.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var next = new Pen(rest, past.Width) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 0; i < peaks.Length; i++)
                {
                    float x = r.X + (i + 0.5f) * step, half = Math.Max(1, peaks[i] * r.Height / 2f);
                    g.DrawLine((i + 0.5) / peaks.Length <= done ? past : next, x, r.Y + r.Height / 2f - half, x, r.Y + r.Height / 2f + half);
                }
            if (!trimming) return;
            float a = r.X + (float)(trimFrom * r.Width), b2 = r.X + (float)(trimTo * r.Width);
            using (var shade = new SolidBrush(Color.FromArgb(150, BackColor))) { g.FillRectangle(shade, r.X, r.Y, a - r.X, r.Height); g.FillRectangle(shade, b2, r.Y, r.Right - b2, r.Height); }
            using (var yellow = new Pen(Color.FromArgb(255, 204, 0), 3f * S)) g.DrawRectangle(yellow, a, r.Y, b2 - a, r.Height);
            saveTrimR = new Rectangle(ClientSize.Width - P(130), Strip + P(8), P(110), P(28));
            cancelTrimR = new Rectangle(saveTrimR.X - P(84), saveTrimR.Y, P(76), P(28));
            using (GraphicsPath p = Round(saveTrimR, P(14))) using (var fill = new SolidBrush(Accent)) g.FillPath(fill, p);
            using (GraphicsPath p = Round(cancelTrimR, P(14))) using (var fill = new SolidBrush(Color.FromArgb(40, 128, 128, 128))) g.FillPath(fill, p);
            Say(g, "Save Copy", new Rectangle(saveTrimR.X, saveTrimR.Y + P(5), saveTrimR.Width, P(22)), Typography.Secondary(), Color.White);
            Say(g, "Cancel", new Rectangle(cancelTrimR.X, cancelTrimR.Y + P(5), cancelTrimR.Width, P(22)), Typography.Secondary(), Ink);
        }

        void Trim()
        {
            if (isVideo) { RecTrim.Open(path); Close(); return; }
            if (length <= 0 || peaks == null) { Toast("The waveform is still loading"); return; }
            if (playing) TogglePlay();
            trimming = true; trimFrom = 0; trimTo = 1; Invalidate();
        }

        bool WaveDown(Point p)
        {
            if (isVideo || peaks == null) return false;
            if (trimming && saveTrimR.Contains(p)) { SaveTrim(); return true; }
            if (trimming && cancelTrimR.Contains(p)) { trimming = false; Invalidate(); return true; }
            if (!Rectangle.Inflate(WaveRect, P(12), 0).Contains(p)) return false;
            float x = (p.X - WaveRect.X) / (float)WaveRect.Width;
            trimDrag = !trimming ? 2 : Math.Abs(x - trimFrom) <= Math.Abs(x - trimTo) ? 0 : 1;
            WaveMove(p);
            return true;
        }

        void WaveMove(Point p)
        {
            double k = Math.Max(0, Math.Min(1, (p.X - WaveRect.X) / (double)WaveRect.Width)), min = Math.Min(1, 0.5 / Math.Max(0.5, length));
            if (trimDrag == 0) trimFrom = Math.Max(0, Math.Min(k, trimTo - min));
            else if (trimDrag == 1) trimTo = Math.Min(1, Math.Max(k, trimFrom + min));
            else if (length > 0) { at = k * length; media.Position = TimeSpan.FromSeconds(at); }
            Invalidate();
        }

        void SaveTrim()
        {
            trimming = false; Invalidate();
            string file = path;
            var start = TimeSpan.FromSeconds(trimFrom * length);
            var stop = TimeSpan.FromSeconds(trimTo * length);
            Toast("Saving…");
            new Thread(() => SaveTrimmed(file, start, stop)) { IsBackground = true }.Start();
        }

        static void SaveTrimmed(string file, TimeSpan start, TimeSpan stop)
        {
            try
            {
                string made;
                Transcode(file, Path.GetDirectoryName(file), Path.GetFileNameWithoutExtension(file) + " trimmed.m4a", MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High), start, stop, out made);
                ScreenCapture.Toast("Saved " + Path.GetFileName(made));
            }
            catch (Exception ex) { Program.Log("Quick Look trim: " + ex.Message); ScreenCapture.Toast("Couldn't save the trimmed copy"); }
        }

        // ---------- PDF search ----------
        sealed class Word { public string Text; public RectangleF Area; }
        readonly Dictionary<int, List<List<Word>>> read = new Dictionary<int, List<List<Word>>>(); // page -> lines
        readonly List<KeyValuePair<int, RectangleF>> hits = new List<KeyValuePair<int, RectangleF>>();
        int hit;
        bool searching;

        // BoundingRect is a type this build cannot name (it lives in System.Runtime.WindowsRuntime), so it is read by name.
        static RectangleF AreaOf(OcrWord w, double k)
        {
            object r = typeof(OcrWord).GetProperty("BoundingRect").GetValue(w, null);
            Func<string, float> get = n => (float)(Convert.ToDouble(r.GetType().GetProperty(n).GetValue(r, null)) / k);
            return new RectangleF(get("X"), get("Y"), get("Width"), get("Height"));
        }

        static List<List<Word>> ReadPage(OcrEngine engine, Bitmap source)
        {
            double k = Math.Min(1.0, OcrEngine.MaxImageDimension / (double)Math.Max(source.Width, source.Height));
            using (var bmp = new Bitmap(Math.Max(40, (int)(source.Width * k)), Math.Max(40, (int)(source.Height * k)), PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp)) { g.Clear(Color.White); g.DrawImage(source, 0, 0, bmp.Width, bmp.Height); }
                var bytes = new byte[bmp.Width * bmp.Height * 4];
                BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                Marshal.Copy(d.Scan0, bytes, 0, bytes.Length);
                bmp.UnlockBits(d);
                var writer = new DataWriter();
                writer.WriteBytes(bytes);
                using (var soft = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied))
                    return WinRt.Wait(engine.RecognizeAsync(soft)).Lines.Select(l => l.Words.Select(w => new Word
                    {
                        Text = w.Text,
                        Area = AreaOf(w, k)
                    }).ToList()).ToList();
            }
        }

        static List<KeyValuePair<int, RectangleF>> Matches(Dictionary<int, List<List<Word>>> known, string want)
        {
            var made = new List<KeyValuePair<int, RectangleF>>();
            foreach (var page in known.OrderBy(x => x.Key))
                foreach (List<Word> line in page.Value)
                {
                    string all = string.Join(" ", line.Select(w => w.Text));
                    for (int i = all.IndexOf(want, StringComparison.CurrentCultureIgnoreCase); i >= 0; i = all.IndexOf(want, i + want.Length, StringComparison.CurrentCultureIgnoreCase))
                    {
                        RectangleF area = RectangleF.Empty;
                        int from = 0;
                        foreach (Word w in line)
                        {
                            if (from < i + want.Length && from + w.Text.Length > i) area = area.IsEmpty ? w.Area : RectangleF.Union(area, w.Area);
                            from += w.Text.Length + 1;
                        }
                        made.Add(new KeyValuePair<int, RectangleF>(page.Key, area));
                    }
                }
            return made;
        }

        void FindInPdf()
        {
            if (searching || pages.Count == 0) return;
            string want = MacSheet.Show(this, "Find", "", "Find Next", found);
            if (string.IsNullOrEmpty(want)) return;
            if (want == found && hits.Count > 0) { hit = (hit + 1) % hits.Count; ShowHit(); return; }
            SearchPdf(want);
        }

        void SearchPdf(string want)
        {
            found = want; hits.Clear(); hit = 0; searching = true;
            var copies = new Dictionary<int, Bitmap>();
            for (int i = 0; i < pages.Count; i++) if (!read.ContainsKey(i)) copies[i] = (Bitmap)pages[i].Clone();
            var known = new Dictionary<int, List<List<Word>>>(read);
            Toast("Searching…");
            new Thread(() =>
            {
                try
                {
                    OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages();
                    if (engine == null) throw new InvalidOperationException("Windows has no text recognition language installed");
                    foreach (var c in copies) known[c.Key] = ReadPage(engine, c.Value);
                    var made = Matches(known, want);
                    Post(() =>
                    {
                        searching = false;
                        foreach (var k in known) read[k.Key] = k.Value;
                        hits.AddRange(made);
                        Program.Log("Quick Look PDF search: " + made.Count + " match(es)");
                        if (hits.Count == 0) { Toast("Not found"); Invalidate(); } else ShowHit();
                    }, null);
                }
                catch (Exception ex) { Program.Log("Quick Look PDF search: " + ex.Message); Post(() => { searching = false; Toast("Couldn't search this PDF"); }, null); }
                finally { foreach (Bitmap b in copies.Values) b.Dispose(); }
            }) { IsBackground = true }.Start();
        }

        float PageScale(int i) { return (ClientSize.Width - Side - P(32)) / (float)pages[i].Width; }

        void ShowHit()
        {
            scroll = PageTop(hits[hit].Key) + hits[hit].Value.Y * PageScale(hits[hit].Key) - ClientSize.Height / 3f;
            ClampScroll(); Invalidate();
        }

        void PaintHits(Graphics g)
        {
            for (int i = 0; i < hits.Count; i++)
            {
                int page = hits[i].Key;
                RectangleF a = hits[i].Value;
                float k = PageScale(page), y = Strip + P(8) - scroll + PageTop(page);
                using (var b = new SolidBrush(Color.FromArgb(i == hit ? 150 : 80, 255, 204, 0)))
                    g.FillRectangle(b, Side + P(16) + a.X * k, y + a.Y * k, a.Width * k, a.Height * k);
            }
        }

        // ---------- PDF markup: one page at a time, arrows change page ----------
        readonly Dictionary<int, KeyValuePair<List<Mark>, RectangleF>> pageMarks = new Dictionary<int, KeyValuePair<List<Mark>, RectangleF>>();
        int markPage;

        void KeepPage() { pageMarks[markPage] = new KeyValuePair<List<Mark>, RectangleF>(marks.ToList(), crop); }

        void OpenPage(int n)
        {
            markPage = n; picture = pages[n]; marks.Clear(); crop = RectangleF.Empty;
            KeyValuePair<List<Mark>, RectangleF> kept;
            if (pageMarks.TryGetValue(n, out kept)) { marks.AddRange(kept.Key); crop = kept.Value; }
            Invalidate();
        }

        void MarkStep(int by)
        {
            int n = Math.Max(0, Math.Min(pages.Count - 1, markPage + by));
            if (n == markPage) return;
            KeepPage(); OpenPage(n);
        }

        // Pages are flattened to pictures in the copy.
        void SavePdfCopy()
        {
            if (pages.Count >= 30) { Toast("Markup can save PDFs of up to 29 pages"); return; }
            KeepPage();
            string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), to = Path.Combine(dir, stem + " (markup).pdf");
            for (int i = 2; File.Exists(to); i++) to = Path.Combine(dir, stem + " (markup " + i + ").pdf");
            var made = new List<ImageTools.PdfPage>();
            ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            for (int i = 0; i < pages.Count; i++)
            {
                using (var full = new Bitmap(pages[i].Width, pages[i].Height, PixelFormat.Format24bppRgb))
                {
                    KeyValuePair<List<Mark>, RectangleF> kept;
                    bool has = pageMarks.TryGetValue(i, out kept);
                    using (var g = Graphics.FromImage(full))
                    {
                        g.Clear(Color.White);
                        g.DrawImage(pages[i], 0, 0, full.Width, full.Height);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        if (has) DrawMarks(g, kept.Key, full.Width);
                    }
                    var cut = new Rectangle(0, 0, full.Width, full.Height);
                    if (has && !kept.Value.IsEmpty) cut.Intersect(Rectangle.Round(kept.Value));
                    using (Bitmap page = full.Clone(cut, PixelFormat.Format24bppRgb))
                    using (var ms = new MemoryStream())
                    using (var quality = new EncoderParameters(1))
                    {
                        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                        page.Save(ms, codec, quality);
                        made.Add(new ImageTools.PdfPage { Jpeg = ms.ToArray(), Width = page.Width, Height = page.Height, PtW = page.Width * 72.0 / PdfPages.Dpi, PtH = page.Height * 72.0 / PdfPages.Dpi });
                    }
                }
            }
            byte[] bytes = ImageTools.Pdf(made, false);
            using (var s = new FileStream(to, FileMode.CreateNew)) s.Write(bytes, 0, bytes.Length);
            dirty = false;
            Toast("Saved " + Path.GetFileName(to));
        }

        // ---------- signature: drawn once, kept until the dock restarts ----------
        static List<PointF[]> signature;     // strokes in a 0..1 box
        static float signatureRatio = 3;     // width / height

        bool NeedSignature(bool again)
        {
            if (signature != null && !again) return true;
            using (var pad = new SignaturePad(S, BackColor, Ink))
            {
                pad.ShowDialog(this);
                if (pad.Strokes == null) return signature != null;
                UseSignature(pad.Strokes);
            }
            return true;
        }

        static void UseSignature(List<PointF[]> strokes)
        {
            var all = strokes.SelectMany(x => x).ToList();
            float x0 = all.Min(p => p.X), y0 = all.Min(p => p.Y);
            float w = Math.Max(1, all.Max(p => p.X) - x0), h = Math.Max(1, all.Max(p => p.Y) - y0);
            signatureRatio = w / h;
            signature = strokes.Select(s => s.Select(p => new PointF((p.X - x0) / w, (p.Y - y0) / h)).ToArray()).ToList();
        }
    }

    sealed class SignaturePad : Form
    {
        readonly float s;
        readonly Color ink;
        readonly List<List<PointF>> strokes = new List<List<PointF>>();
        readonly Rectangle area, useR, clearR, cancelR;
        bool down;
        public List<PointF[]> Strokes;

        int P(float v) { return (int)Math.Round(v * s); }

        public SignaturePad(float scale, Color back, Color ink)
        {
            s = scale; this.ink = ink; BackColor = back; Text = AppLanguage.Text("Signature");
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.None; KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            ClientSize = new Size(P(420), P(230));
            area = new Rectangle(P(16), P(40), P(388), P(130));
            cancelR = new Rectangle(P(16), P(184), P(90), P(30));
            clearR = new Rectangle(P(220), P(184), P(88), P(30));
            useR = new Rectangle(P(316), P(184), P(88), P(30));
        }

        void Use()
        {
            var made = strokes.Where(x => x.Count > 1).Select(x => x.ToArray()).ToList();
            if (made.Count > 0) { Strokes = made; Close(); }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys k)
        {
            if (k == Keys.Escape) { Close(); return true; }
            if (k == Keys.Enter) { Use(); return true; }
            return base.ProcessCmdKey(ref msg, k);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (area.Contains(e.Location)) { down = true; strokes.Add(new List<PointF> { e.Location }); }
            else if (useR.Contains(e.Location)) Use();
            else if (clearR.Contains(e.Location)) { strokes.Clear(); Invalidate(); }
            else if (cancelR.Contains(e.Location)) Close();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!down) return;
            strokes[strokes.Count - 1].Add(new PointF(Math.Max(area.Left, Math.Min(area.Right, e.X)), Math.Max(area.Top, Math.Min(area.Bottom, e.Y))));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e) { down = false; }

        void Pill(Graphics g, string text, Rectangle r, Color fill, Color c)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2f)) using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            text = AppLanguage.Text(text);
            TextRenderer.DrawText(g, text, Typography.FontFor(Typography.Secondary(), text), r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            string hint = AppLanguage.Text("Sign inside the box");
            TextRenderer.DrawText(g, hint, Typography.FontFor(Typography.Secondary(), hint), new Rectangle(0, P(10), Width, P(24)), ink, TextFormatFlags.HorizontalCenter);
            using (GraphicsPath p = Layered.RoundedRect(area, P(10))) g.FillPath(Brushes.White, p);
            using (var pen = new Pen(Color.Black, 2.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                foreach (var line in strokes) if (line.Count > 1) g.DrawLines(pen, line.ToArray());
            Color grey = Color.FromArgb(40, 128, 128, 128);
            Pill(g, "Cancel", cancelR, grey, ink);
            Pill(g, "Clear", clearR, grey, ink);
            Pill(g, "Use", useR, Color.FromArgb(10, 132, 255), Color.White);
        }
    }
}
