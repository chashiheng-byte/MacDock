// Settings page "Screensaver".

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class SettingsForm
    {
        void ScreensaverPage()
        {
            Head("Screensaver");
            SetCard c = NewCard();
            Toggle(c, "Screensaver", Saver.Enabled || Saver.StandBy, v =>
            {
                if (!v) SetCfg.SetBool("screensaver-standby", false);
                SetCfg.SetBool("screensaver", v);
                BeginInvoke((Action)(() => BuildPage(current)));
            });
            CycleRow(c, "Start after being idle for", "screensaver-delay", new[] { 1, 2, 3, 5, 10, 15, 20, 30, 60 }, 5, " min");
            string[] styles = Saver.StyleNames.Concat(new[] { "StandBy" }).ToArray();
            PickerRow(c, "Style", styles, Saver.StandBy ? styles.Length - 1 : Array.IndexOf(Saver.Styles, Saver.Style), i =>
            {
                bool standby = i == styles.Length - 1;
                if (!standby) SetCfg.Set("screensaver-style", Saver.Styles[i], false);
                if (standby || Saver.StandBy) SetCfg.SetBool("screensaver", true);
                SetCfg.SetBool("screensaver-standby", standby);
                return true;
            }, "Couldn't save");
            Toggle(c, "Show on every display", Saver.AllScreens, v => SetCfg.SetBool("screensaver-all-screens", v));
            Link(c, "Preview", null, () => { if (Saver.StandBy) Saver.PreviewStandBy(); else Saver.Preview(); });
            Note("Press a key or move the pointer to leave.");

            Head("Home screen to lock screen");
            c = NewCard();
            Toggle(c, "Wallpaper transition", Saver.Transition, v => SetCfg.SetBool("screensaver-lock-transition", v));
            Toggle(c, "Same picture on the Windows lock screen", Saver.LockSync, v => SetCfg.SetBool("screensaver-lock-sync", v));
            Link(c, "Preview transition", null, Saver.PreviewTransition);
            Note("The Wallpaper style plays your desktop's video or picture.");
            Note("Lock Screen in MacDock animates first; Win + L locks at once.");
            Note("Windows shows a still picture on its lock screen.");

            Head("More settings");
            SubPageCard("screensaver-standby", "screensaver-media");
        }

        void StandByPage()
        {
            Head("StandBy screens");
            Note("Click a picture to include or remove that screen.");
            StandByGalleryOnPage();

            Head("StandBy options");
            SetCard c = NewCard();
            PickerRow(c, "Clock colour", StandByState.ColourNames, Math.Max(0, Array.IndexOf(StandByState.Colours, Saver.StandByColour)),
                i => { SetCfg.Set("standby-colour", StandByState.Colours[i], false); return true; }, "Couldn't save");
            string[] night = { "off", "auto", "on" };
            PickerRow(c, "Red night mode", new[] { "Off", "10 PM to 6 AM", "Always" }, Math.Max(0, Array.IndexOf(night, Saver.StandByNight)),
                i => { SetCfg.Set("standby-night", night[i], false); return true; }, "Couldn't save");
            Toggle(c, "Weather on StandBy screens", Saver.StandByWeather, v => { SetCfg.SetBool("standby-weather", v); BeginInvoke((Action)(() => BuildPage(current))); });
            Link(c, "Preview StandBy", null, Saver.PreviewStandBy);

            Head("Widget stacks");
            c = NewCard();
            Toggle(c, "Smart Rotate stacks", SetCfg.GetBool("standby-rotate", false), v => SetCfg.SetBool("standby-rotate", v));
            StandBySwitch(c, "Widget Suggestions", "standby-suggest");
            Link(c, "Restore removed widgets", null, () => { SetCfg.Set("standby-stack-left", null, false); SetCfg.Set("standby-stack-right", null, false); SetStatus("Widget stacks restored"); });

            Head("StandBy extras");
            c = NewCard();
            StandBySwitch(c, "Animations (rolling digits, page slides, jiggle)", "standby-animations");
            StandBySwitch(c, "Sweeping second hand", "standby-sweep");
            StandBySwitch(c, "Next alarm line", "standby-alarm");
            StandBySwitch(c, "Battery ring", "standby-battery");
            StandBySwitch(c, "Charging ring when plugged in", "standby-charging");
            StandBySwitch(c, "Photo captions (time, date, folder)", "standby-captions");
            Note("Hold on a widget stack to edit it.");
            Note("Drag sideways or use the arrow keys to change screens.");

        }

        void SaverMediaPage()
        {
            Head("Photos");
            SetCard c = NewCard();
            Info(c, "Folder", Saver.PhotoFolder ?? "Not chosen");
            Link(c, "Choose photo folder...", null, () => PickSaverFolder("screensaver-photos", Saver.PhotoFolder, "Choose the folder of photos to show"));

            Head("My video");
            c = NewCard();
            Info(c, "Source", Saver.VideoPath ?? "Not chosen");
            Link(c, "Choose a video file...", null, () =>
            {
                using (var d = new MacOpenDialog { Title = "Choose a video for the screensaver", Filter = "Videos|*.mp4;*.mov;*.m4v;*.wmv;*.mkv;*.avi;*.webm|All files|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) { SetCfg.Set("screensaver-video", d.FileName, false); BeginInvoke((Action)(() => BuildPage(current))); }
            });
            Link(c, "Choose a video folder...", null, () => PickSaverFolder("screensaver-video", Saver.VideoPath, "Choose a folder of videos; they play in turn"));
            Note("Your own videos; they play muted.");
        }

        // Preview tiles of every StandBy screen. Missing or outdated pictures are drawn by a second MacDock process.
        void StandByGalleryOnPage()
        {
            var grid = new StandByGallery { Tag = "grid" };
            string start = StandByScreens.Start();
            List<string> chosen = StandByScreens.Chosen();
            foreach (var s in StandByScreens.All)
                grid.Cells.Add(new StandByGallery.Cell { Id = s.Id, Title = s.Name + (s.Weather && !Saver.StandByWeather ? " (weather off)" : ""), Thumb = LoadThumb(s.Id), On = chosen.Contains(s.Id), First = s.Id == start });
            Action rebuild = () => BeginInvoke((Action)(() => BuildPage(current)));
            grid.Toggled += id => { StandByScreens.Toggle(id); rebuild(); };
            grid.Started += id => { StandByScreens.SetStart(id); rebuild(); };
            Add(grid);
            if (StandByScreens.ThumbsCurrent) return;
            try { if (thumbDrawer == null || thumbDrawer.HasExited) thumbDrawer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, Saver.Arg + " thumbs") { UseShellExecute = false }); }
            catch (Exception ex) { Program.Log(ex); return; }
            var poll = new Timer { Interval = 700 };
            int ticks = 0;
            poll.Tick += (s, e) =>
            {
                bool gone = grid.IsDisposed || grid.Parent == null, done = thumbDrawer.HasExited || ++ticks > 90;
                if (!gone) { foreach (var cell in grid.Cells) { var fresh = LoadThumb(cell.Id); if (fresh != null) { if (cell.Thumb != null) cell.Thumb.Dispose(); cell.Thumb = fresh; } } grid.Invalidate(); }
                if (gone || done) { poll.Stop(); poll.Dispose(); }
            };
            poll.Start();
        }

        static System.Diagnostics.Process thumbDrawer;

        static System.Drawing.Bitmap LoadThumb(string id)
        {
            try
            {
                string file = StandByScreens.ThumbFile(id);
                if (!File.Exists(file)) return null;
                using (var s = new MemoryStream(File.ReadAllBytes(file))) using (var img = System.Drawing.Image.FromStream(s)) return new System.Drawing.Bitmap(img);
            }
            catch { return null; } // being written right now: the next look gets it
        }

        void StandBySwitch(SetCard c, string label, string key)
        {
            Toggle(c, label, SetCfg.GetBool(key, true), v => SetCfg.SetBool(key, v));
        }

        void PickSaverFolder(string key, string now, string title)
        {
            using (var d = new MacFolderDialog { Description = title, ShowNewFolderButton = false })
            {
                if (now != null && Directory.Exists(now)) d.SelectedPath = now;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                SetCfg.Set(key, d.SelectedPath, false);
                BeginInvoke((Action)(() => BuildPage(current)));
            }
        }
    }

    // StandBy preview tiles: click a picture to include it, "Start" to make it the first screen.
    sealed class StandByGallery : Control, IFlowGrid
    {
        public sealed class Cell { public string Id, Title; public System.Drawing.Bitmap Thumb; public bool On, First; }
        const int TW = 192, TH = 108, Gap = 14, LabelH = 44;
        public readonly List<Cell> Cells = new List<Cell>();
        public event Action<string> Toggled, Started;
        int hover = -1;

        public StandByGallery()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = System.Drawing.Color.Transparent;
            Cursor = Cursors.Hand;
        }

        int PerRow(int width) { return Math.Max(1, (width + Gap) / (TW + Gap)); }
        public int HeightFor(int width) { int per = PerRow(width), rows = Math.Max(1, (Cells.Count + per - 1) / per); return rows * (TH + LabelH + Gap) - Gap + 8; }

        System.Drawing.Rectangle Tile(int i)
        {
            int per = PerRow(Width);
            return new System.Drawing.Rectangle(4 + (i % per) * (TW + Gap), 4 + (i / per) * (TH + LabelH + Gap), TW, TH);
        }
        System.Drawing.Rectangle StartPill(int i) { var r = Tile(i); return new System.Drawing.Rectangle(r.X + TW / 2 - 34, r.Bottom + 23, 68, 19); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = -1;
            for (int k = 0; k < Cells.Count; k++) if (Tile(k).Contains(e.Location)) i = k;
            if (i != hover) { hover = i; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Invalidate(); } }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < Cells.Count; i++)
            {
                if (StartPill(i).Contains(e.Location)) { if (Started != null) Started(Cells[i].Id); return; }
                if (Tile(i).Contains(e.Location)) { if (Toggled != null) Toggled(Cells[i].Id); return; }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            const TextFormatFlags centred = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            for (int i = 0; i < Cells.Count; i++)
            {
                var r = Tile(i);
                if (!e.ClipRectangle.IntersectsWith(new System.Drawing.Rectangle(r.X - 4, r.Y - 4, r.Width + 8, r.Height + LabelH + 8))) continue;
                Cell c = Cells[i];
                using (var path = SetUi.Round(new System.Drawing.RectangleF(r.X, r.Y, r.Width, r.Height), 9))
                {
                    var old = g.Clip;
                    g.SetClip(path, System.Drawing.Drawing2D.CombineMode.Intersect);
                    using (var black = new System.Drawing.SolidBrush(System.Drawing.Color.Black)) g.FillRectangle(black, r);
                    if (c.Thumb != null) g.DrawImage(c.Thumb, r);
                    if (!c.On) using (var veil = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(125, 50, 50, 54))) g.FillRectangle(veil, r);
                    g.Clip = old;
                    if (c.On) using (var p = new System.Drawing.Pen(SetUi.Accent, 3f)) using (var ring = SetUi.Round(new System.Drawing.RectangleF(r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4), 11)) g.DrawPath(p, ring);
                    else using (var p = new System.Drawing.Pen(i == hover ? SetUi.Dim : SetUi.CardLine, 1f)) g.DrawPath(p, path);
                }
                SetText.DrawText(g, c.Title, Typography.Caption(), new System.Drawing.Rectangle(r.X, r.Bottom + 2, r.Width, 21), c.On ? SetUi.Text : SetUi.Dim, centred);
                var pill = StartPill(i);
                using (var path = SetUi.Round(new System.Drawing.RectangleF(pill.X, pill.Y, pill.Width, pill.Height), 9.5f))
                {
                    if (c.First) using (var b = new System.Drawing.SolidBrush(SetUi.Accent)) g.FillPath(b, path);
                    else using (var p = new System.Drawing.Pen(SetUi.CardLine, 1f)) g.DrawPath(p, path);
                }
                SetText.DrawText(g, c.First ? "First" : "Set as first", Typography.Caption(), pill, c.First ? System.Drawing.Color.White : SetUi.Dim, centred);
            }
        }
    }
}
