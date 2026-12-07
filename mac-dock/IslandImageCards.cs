// Island cards "Reduce size" and "Convert", their drop tiles and result pop-ups.
// Settings (dock.txt): island-imgreduce, island-imgconvert (both off by default).

using System;
using System.Drawing;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        const int ActReduce = 3, ActConvert = 4, ActShare = 5; // drop tile numbers, after the built-in three
        static bool ImgReduceOn { get { return SetCfg.GetBool("island-imgreduce", false); } }
        static bool ImgConvertOn { get { return SetCfg.GetBool("island-imgconvert", false); } }
        static bool ImgCardsOn { get { return ImgReduceOn || ImgConvertOn; } }

        bool dragReduce, dragConvert; // what the files being dragged can go to

        void ImageDragStart(DragEventArgs e)
        {
            string[] files = ImgCardsOn ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
            dragReduce = ImgReduceOn && ImageTools.AllAccepted(files);
            dragConvert = ImgConvertOn && ImageTools.AllAccepted(files);
        }

        void RegisterImageCards()
        {
            IslandStack.Register(new IslandCard("image-reducer", 62, () => ImgReduceOn, s => (int)(78 * s), (c, r) => DrawImageCard(c, r, false)));
            IslandStack.Register(new IslandCard("image-converter", 63, () => ImgConvertOn, s => (int)(78 * s), (c, r) => DrawImageCard(c, r, true)));
        }

        void DrawImageCard(IslandCardContext c, RectangleF r, bool convert)
        {
            Graphics g = c.G;
            float s = c.Scale;
            CardHeader(c, new RectangleF(r.Left, r.Top - 4 * s, r.Width, r.Height), "photo", convert ? "Convert" : "Reduce size", Color.FromArgb(100, 210, 255));
            var chips = new System.Collections.Generic.List<Tuple<string, Action>>(); // left to right
            if (convert)
            {
                chips.Add(Tuple.Create<string, Action>("To " + ImageTools.Format.ToUpperInvariant(),
                    () => { ImageToolUi.Next(ImageTools.Formats, v => ImageTools.Format = v, ImageTools.Format); Wake(); }));
                if (ImageTools.Format == "pdf")
                    chips.Add(Tuple.Create<string, Action>(ImageTools.A4 ? "A4" : "As is", () => { ImageTools.A4 = !ImageTools.A4; Wake(); }));
            }
            else
            {
                string size = ImageTools.PixelSize;
                chips.Add(Tuple.Create<string, Action>(ImageTools.TargetKb + " KB",
                    () => { ImageToolUi.Next(ImageTools.KbPresets, v => ImageTools.TargetKb = v, ImageTools.TargetKb); Wake(); }));
                chips.Add(Tuple.Create<string, Action>(ImageTools.SizeLabel(size),
                    () => { ImageToolUi.Next(ImageTools.SizePresets, v => ImageTools.PixelSize = v, ImageTools.PixelSize); Wake(); }));
                if (size != "keep")
                    chips.Add(Tuple.Create<string, Action>(ImageTools.Crop ? "Crop" : "Fit", () => { ImageTools.Crop = !ImageTools.Crop; Wake(); }));
            }
            chips.Add(Tuple.Create<string, Action>("Pick…", () => ImageToolUi.Pick(convert)));

            // The row fills the card's side padding exactly: even gaps, the same room round every label.
            int n = chips.Count;
            float gap = 6 * s, left = r.Left + 18, x = r.Right - 18, room = x - left - gap * (n - 1), text = 0;
            var w = new float[n];
            for (int i = 0; i < n; i++) text += w[i] = g.MeasureStringAA(chips[i].Item1, nameFont, PointF.Empty, StringFormat.GenericTypographic).Width;
            float pad = (room - text) / n;
            for (int i = n - 1; i >= 0; i--)
            {
                float cw = pad >= 0 ? w[i] + pad : w[i] * room / text;
                CardButton(c, x, r.Top + 37 * s, cw, 24 * s, chips[i].Item1, chips[i].Item2);
                x -= cw + gap;
            }
            string last = convert ? ImageJobs.LastConvert : ImageJobs.LastReduce;
            string notice = convert || ImageJobs.Busy ? null : ImageJobs.LastNotice;
            using (var amber = new SolidBrush(c.Fade(Color.FromArgb(255, 159, 10))))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawStringAA(ImageJobs.Busy ? "Working…" : notice != null ? notice + " · " + Typography.Safe(last) : last != null ? Typography.Safe(last) : "Drop images or PDFs here", nameFont, notice != null ? amber : c.Gray,
                    new RectangleF(r.Left + 12, r.Top + 52 * s, r.Width - 24, 20 * s), sf);
        }

        // Result pop-up on the island, or a small label when the island is off. Safe from any thread.
        public static void ImageToast(string text, string sub, bool ok, bool warn = false)
        {
            sub = Typography.Safe(sub ?? "");
            IslandForm f = live;
            if (Enabled && f != null && f.IsHandleCreated && !f.IsDisposed && !Fullscreen.Active)
            {
                try
                {
                    f.BeginInvoke((Action)delegate
                    {
                        f.ActionToast(text, sub, "doc", warn ? Color.FromArgb(255, 159, 10) : ok ? Color.FromArgb(48, 209, 88) : Color.FromArgb(255, 69, 58), warn ? 6 : ok ? 3 : 5);
                    });
                    return;
                }
                catch (Exception e) { Program.Log(e); }
            }
            UpdateToast.Notify(sub.Length == 0 ? "MacDock" : text, sub.Length == 0 ? text : sub);
        }
    }
}
