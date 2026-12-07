using System.Windows.Forms;
using System.Threading.Tasks;
using System.Linq;
using System.IO;
// The macOS Control Center controls that map onto a Windows feature: accessibility, hearing, timer, calculator, note.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MacDock
{
    static partial class Panels
    {
        // Windows' accessibility tools: tile id, name, glyph, process that means "on", and how to switch it.
        sealed class AccessTool
        {
            public string Id, Name, Glyph, Process;
            public Action Toggle;
        }

        static readonly AccessTool[] AccessTools =
        {
            new AccessTool { Id = "magnifier", Name = "Magnifier", Glyph = "magnifier", Process = "Magnify", Toggle = () =>
                WinUtil.Combo(WinUtil.VK_LWIN, Running("Magnify") ? (byte)0x1B : (byte)0xBB) }, // Win+Esc closes, Win+Plus opens
            new AccessTool { Id = "narrator", Name = "Narrator", Glyph = "narrator", Process = "Narrator", Toggle = () =>
                WinUtil.Combo(WinUtil.VK_LWIN, WinUtil.VK_CONTROL, 0x0D) },
            new AccessTool { Id = "captions", Name = "Live Captions", Glyph = "captions", Process = "LiveCaptions", Toggle = () =>
                WinUtil.Combo(WinUtil.VK_LWIN, WinUtil.VK_CONTROL, (byte)'L') },
            // Voice Access has no shortcut: the tile starts it, and it is closed from its own bar.
            new AccessTool { Id = "voice", Name = "Voice Access", Glyph = "voiceaccess", Process = "VoiceAccess", Toggle = () => Open("VoiceAccess.exe")() },
            new AccessTool { Id = "osk", Name = "On-Screen Keyboard", Glyph = "osk", Process = "osk", Toggle = () =>
                WinUtil.Combo(WinUtil.VK_LWIN, WinUtil.VK_CONTROL, (byte)'O') }
        };

        static bool Running(string process)
        {
            Process[] found = Process.GetProcessesByName(process);
            foreach (Process p in found) p.Dispose();
            return found.Length > 0;
        }

        static PanelRow AccessTile(AccessTool tool)
        {
            bool on = Running(tool.Process);
            PanelRow tile = PanelRow.Tile(tool.Name, on ? "On" : "Off", tool.Glyph, on, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tool.Toggle();
                if (tool.Id == "voice") tile.Active = true; else tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "On" : "Off";
            };
            return tile;
        }

        static void AddExtraTiles(List<CcTile> l)
        {
            foreach (AccessTool each in AccessTools)
            {
                AccessTool tool = each;
                l.Add(new CcTile { Id = tool.Id, Build = s => new[] { AccessTile(tool) } });
            }
            Action<string, string, Action> add = (id, title, click) =>
                l.Add(new CcTile { Id = id, Build = s => new[] { PanelRow.Tile(title, "", id, false, false, click) } });
            l.Add(new CcTile { Id = "airdrop", Build = s => new[] { PanelRow.Tile("AirDrop", AirDropSub(), "airdrop", false, false, Go("airdrop")) } });
            add("iphone", "File Share", () => ShareCard.Open(null));
            add("accessibility", "Accessibility", Go("accessibility"));
            add("hearing", "Hearing", Go("hearing"));
            add("timer", "Timer", IslandForm.OpenTimerFromTile);
            add("dictation", "Dictation", Dictation.FromTile);
            add("calculator", "Calculator", () => { if (CalculatorApp.Enabled) CalculatorApp.OpenWindow(); else Open("calc.exe")(); });
            add("reminders", "Reminders", RemindersApp.OpenWindow);
            add("calendar", "Calendar", CalendarApp.OpenWindow);
            add("activity", "Activity Monitor", () => TaskMgr.Open(0));
            add("quicklook", "Quick Look", () => { if (QuickLook.Enabled) AppSurfaces.PreviewLatest(); });
            add("quicknote", "Quick Note", IslandForm.OpenQuickNoteFromTile);
            add("pcmanager", "PC Manager", PCManagerApp.OpenWindow);
            l.Add(new CcTile { Id = "gameboost", Build = s => new[] { GameTile() } });
            l.Add(new CcTile { Id = "hidewidgets", Build = s => new[] { HideWidgetsTile() } });
            l.Add(new CcTile { Id = "settings", Build = s => new[] { PanelRow.Tile("System", "Settings", "gear", false, false, Open("ms-settings:")) } });
        }

        static PanelRow HideWidgetsTile()
        {
            bool on = DeskWidgets.Hidden;
            PanelRow tile = PanelRow.Tile("Hide Widgets", on ? "On" : "Off", "hidewidgets", on, true, null);
            tile.KeepOpen = true;
            tile.Click = () => { DeskWidgets.SetHidden(!DeskWidgets.Hidden); tile.Active = DeskWidgets.Hidden; tile.Sub = tile.Active ? "On" : "Off"; };
            return tile;
        }

        static PanelRow GameTile()
        {
            bool on = PcGame.On;
            PanelRow tile = PanelRow.Tile("Game Boost", on ? "On" : "Off", "gameboost", on, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                bool start = !tile.Active;
                tile.Active = start; tile.Sub = start ? "On" : "Off";
                System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { if (start) PcGame.Start(); else PcGame.Stop(); } catch (Exception ex) { Program.Log(ex); } });
            };
            return tile;
        }

        static string AirDropSub()
        {
            AirDropState s = AirDrop.Service.State;
            return s == AirDropState.Unsupported ? "Not set up" : s == AirDropState.Discoverable ? "Everyone" : s == AirDropState.Error ? "Error" : "Off";
        }

        static List<PanelRow> AirDropRows()
        {
            AirDropCapability c = AirDrop.Detect();
            if (!c.Ready)
                return new List<PanelRow>
                {
                    PanelRow.Title("AirDrop"),
                    PanelRow.Info("Status", "Not set up"),
                    PanelRow.Info("Wi-Fi", c.BuiltIn ?? c.Adapter ?? "Not supported"),
                    PanelRow.Info("Radio driver", NekoDrop.Installed ? "Installed" : "Not installed"),
                    PanelRow.Separator(),
                    PanelRow.Button("Use LocalSend instead", Go("localsend")),
                };
            if (!NekoDrop.Allowed)
            {
                PanelRow allow = PanelRow.Button("Turn On AirDrop Engine", () => { SetCfg.SetBool("airdrop-engine", true); });
                return new List<PanelRow>
                {
                    PanelRow.Title("AirDrop"),
                    PanelRow.Info("Engine", "Off"),
                    PanelRow.Info("Runs", "nekodrop, in its own window"),
                    PanelRow.Separator(),
                    allow,
                    PanelRow.Button("Use LocalSend instead", Go("localsend")),
                };
            }
            lock (NekoDrop.Instance.State) return AirDropRows(NekoDrop.Instance.State, AirDrop.Service.State, AirDrop.Service.Remaining);
        }

        // The live panel, from engine state only: nothing is listed that the engine did not report.
        internal static List<PanelRow> AirDropRows(NekoState s, AirDropState mode, TimeSpan left)
        {
            NekoDrop drop = NekoDrop.Instance;
            bool on = mode == AirDropState.Discoverable;
            var rows = new List<PanelRow> { PanelRow.Title("AirDrop", on, want => { if (want) AirDrop.Service.ReceiveForEveryone(); else AirDrop.Service.TurnOff(); }) };
            rows.Add(PanelRow.Info("Receiving", on ? AppLanguage.Format("Everyone, {0}:{1} left", (int)left.TotalMinutes, left.Seconds.ToString("00")) : "Off"));
            if (s.Problem != null) rows.Add(PanelRow.Info("Problem", NekoDrop.Clean(s.Problem)));
            rows.Add(PanelRow.Header("Nearby"));
            foreach (NekoPeer p in s.Peers.Values.Take(8))
            {
                string peer = p.Id;
                rows.Add(PanelRow.Item(NekoDrop.Clean(p.Name), "Send files...", false, () => AirDropPick(peer)));
            }
            if (s.Peers.Count == 0) rows.Add(PanelRow.Info(s.Looking ? "Looking..." : "Starting...", "Open AirDrop on your iPhone"));
            foreach (NekoOffer o in s.Outgoing.Values.Concat(s.Incoming.Values).Where(o => !NekoDrop.Finished(o.State)).Take(4))
            {
                string id = o.Id;
                string how = o.Total > 0 && o.Done > 0 ? (o.Done * 100 / o.Total.Value) + "%" : o.State;
                PanelRow row = PanelRow.Item(NekoDrop.Clean(o.Sender), AppLanguage.Format("{0}, click to cancel", AppLanguage.Text(how)), false, () => drop.Cancel(id));
                row.KeepOpen = true;
                rows.Add(row);
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Open AirDrop folder", () => { Directory.CreateDirectory(NekoDrop.Folder); Process.Start("explorer.exe", "\"" + NekoDrop.Folder + "\""); }));
            return rows;
        }

        static void AirDropPick(string peer)
        {
            using (var d = new MacOpenDialog { Multiselect = true, Title = "Send with AirDrop" })
                if (d.ShowDialog() == DialogResult.OK) NekoDrop.Instance.SendFiles(peer, d.FileNames);
        }

        // Looks for devices while the panel is open and refreshes it as the engine reports.
        static void AirDropLive(GlassPanel panel)
        {
            Background(panel, AirDropRows);
            if (!AirDrop.Detect().Ready) return;
            NekoDrop.Instance.Look(true);
            Task.Run(() =>
            {
                int seen = -1, ticks = 0;
                while (!panel.IsDisposed)
                {
                    if (seen != NekoDrop.Instance.Version || ++ticks % 4 == 0) { seen = NekoDrop.Instance.Version; Background(panel, AirDropRows); }
                    System.Threading.Thread.Sleep(250);
                }
                NekoDrop.Instance.Look(false);
            });
        }
        // Accessibility Shortcuts: every tool with its state, as one list.
        static List<PanelRow> AccessibilityRows()
        {
            var rows = new List<PanelRow> { PanelRow.Title("Accessibility Shortcuts") };
            foreach (AccessTool tool in AccessTools)
            {
                bool on = Running(tool.Process);
                rows.Add(PanelRow.Item(tool.Name, on ? "On" : "", on, tool.Toggle));
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Accessibility Settings...", Open("ms-settings:easeofaccess")));
            return rows;
        }

        static List<PanelRow> HearingRows()
        {
            bool on = Running("LiveCaptions");
            AccessTool captions = Array.Find(AccessTools, t => t.Id == "captions");
            return new List<PanelRow>
            {
                PanelRow.Title("Hearing"),
                PanelRow.Item("Live Captions", on ? "On" : "", on, captions.Toggle),
                PanelRow.Separator(),
                PanelRow.Button("Mono Audio Settings...", Open("ms-settings:easeofaccess-audio")),
                PanelRow.Button("Hearing Devices...", Open("ms-settings:easeofaccess-hearingaids"))
            };
        }
    }

    static partial class CcGlyphs
    {
        static bool PaintExtra(Graphics g, string name, SolidBrush b, Pen p)
        {
            switch (name)
            {
                case "accessibility": // accessibility: a figure with open arms in a ring
                    p.Width = 1.6f;
                    g.DrawEllipse(p, -10f, -10f, 20f, 20f);
                    g.FillEllipse(b, -1.7f, -7.2f, 3.4f, 3.4f);
                    p.Width = 1.7f;
                    g.DrawLine(p, -5.6f, -2.4f, 5.6f, -2.4f);
                    g.DrawLine(p, 0, -2.2f, 0, 1.8f);
                    g.DrawLines(p, Pts(-3.2f, 6.8f, 0, 1.6f, 3.2f, 6.8f));
                    return true;
                case "magnifier": // plus.magnifyingglass
                    p.Width = 2f;
                    g.DrawEllipse(p, -9.2f, -9.2f, 14.4f, 14.4f);
                    g.DrawLine(p, -5.4f, -2f, 1.4f, -2f);
                    g.DrawLine(p, -2f, -5.4f, -2f, 1.4f);
                    p.Width = 2.6f;
                    g.DrawLine(p, 3.6f, 3.6f, 9.2f, 9.2f);
                    return true;
                case "narrator": // voiceover: a speaking head inside a rounded square
                    p.Width = 1.7f;
                    using (GraphicsPath box = Round(-10f, -10f, 20f, 20f, 5f)) g.DrawPath(p, box);
                    g.FillEllipse(b, -5.6f, -5.2f, 5.2f, 5.2f);
                    using (GraphicsPath body = Round(-7f, 1.2f, 8f, 5.6f, 2.6f)) g.FillPath(b, body);
                    Arc(g, p, -0.4f, -1.4f, 4f, -45, 90);
                    Arc(g, p, -0.4f, -1.4f, 7f, -42, 84);
                    return true;
                case "captions": // captions.bubble
                    p.Width = 1.8f;
                    using (GraphicsPath box = Round(-10.5f, -8.5f, 21f, 15f, 3.6f)) g.DrawPath(p, box);
                    g.DrawLines(p, Pts(-5.5f, 6.8f, -5.5f, 10f, -1.8f, 6.8f));
                    g.DrawLine(p, -6.4f, -3.4f, -1.6f, -3.4f);
                    g.DrawLine(p, 2f, -3.4f, 6.4f, -3.4f);
                    g.DrawLine(p, -6.4f, 1.4f, 2.4f, 1.4f);
                    g.DrawLine(p, 5.8f, 1.4f, 6.4f, 1.4f);
                    return true;
                case "voiceaccess": // mic.fill
                    using (GraphicsPath capsule = Round(-3.8f, -10.4f, 7.6f, 13.6f, 3.8f)) g.FillPath(b, capsule);
                    p.Width = 1.8f;
                    Arc(g, p, 0, -0.8f, 7f, 0, 180);
                    g.DrawLine(p, 0, 6.2f, 0, 9.6f);
                    g.DrawLine(p, -3.8f, 9.6f, 3.8f, 9.6f);
                    return true;
                case "osk": // keyboard
                    p.Width = 1.6f;
                    using (GraphicsPath box = Round(-11f, -7f, 22f, 14f, 3f)) g.DrawPath(p, box);
                    for (int row = 0; row < 2; row++)
                        for (int i = 0; i < 5; i++) g.FillEllipse(b, -8.4f + i * 3.8f, -4.4f + row * 3.4f, 1.8f, 1.8f);
                    g.DrawLine(p, -5f, 3.8f, 5f, 3.8f);
                    return true;
                case "hearing": // ear
                    p.Width = 1.9f;
                    using (var ear = new GraphicsPath())
                    {
                        ear.AddArc(-7.4f, -10f, 14.8f, 14.8f, 180, 215);
                        ear.AddBezier(5.4f, 1f, 2.4f, 4.4f, 3.8f, 9.8f, -1.2f, 9.8f);
                        ear.AddBezier(-1.2f, 9.8f, -3.6f, 9.8f, -5f, 8.2f, -5.2f, 6.4f);
                        g.DrawPath(p, ear);
                    }
                    Arc(g, p, 0, -2.6f, 3.6f, 180, 200);
                    g.DrawLine(p, 3.4f, -1.4f, 0.2f, 2.2f);
                    return true;
                case "iphone": // laptop.and.iphone (File Share)
                    p.Width = 1.7f;
                    g.DrawLines(p, Pts(1.2f, -7.6f, -8.8f, -7.6f, -8.8f, 4.4f, 1.2f, 4.4f)); // laptop screen, behind the phone
                    g.DrawLine(p, -11f, 7.6f, 1.2f, 7.6f);
                    using (GraphicsPath phone = Round(3.4f, -5.4f, 7.4f, 13.8f, 2.2f)) g.DrawPath(p, phone);
                    return true;
                case "calculator": //plus.forwardslash.minus on a calculator body
                    p.Width = 1.7f;
                    using (GraphicsPath box = Round(-8f, -10.5f, 16f, 21f, 3.4f)) g.DrawPath(p, box);
                    using (GraphicsPath screen = Round(-4.8f, -7.4f, 9.6f, 4.6f, 1.2f)) g.FillPath(b, screen);
                    for (int row = 0; row < 3; row++)
                        for (int i = 0; i < 3; i++) g.FillEllipse(b, -4.9f + i * 3.8f, -0.4f + row * 3.4f, 2.2f, 2.2f);
                    return true;
                case "gear": // gearshape: eight rounded teeth and a hub, one stroke weight
                    p.Width = 1.8f;
                    var teeth = new PointF[32];
                    for (int i = 0; i < 32; i++)
                    {
                        double a = (i / 4 * 45 + new[] { -14, -8, 8, 14 }[i % 4]) * Math.PI / 180;
                        float rad = i % 4 == 1 || i % 4 == 2 ? 10.2f : 7.5f;
                        teeth[i] = new PointF((float)Math.Cos(a) * rad, (float)Math.Sin(a) * rad);
                    }
                    g.DrawPolygon(p, teeth);
                    g.DrawEllipse(p, -3.3f, -3.3f, 6.6f, 6.6f);
                    return true;
                case "gameboost": // gamecontroller
                    p.Width = 1.8f;
                    g.DrawArc(p, -10f, -5.5f, 11f, 11f, 90, 180); g.DrawArc(p, -1f, -5.5f, 11f, 11f, 270, 180);
                    g.DrawLine(p, -4.5f, -5.5f, 4.5f, -5.5f); g.DrawLine(p, -4.5f, 5.5f, 4.5f, 5.5f);
                    g.DrawLine(p, -7f, 0f, -2.6f, 0f); g.DrawLine(p, -4.8f, -2.2f, -4.8f, 2.2f);
                    g.FillEllipse(b, 3f, -1.6f, 3.2f, 3.2f);
                    return true;
                case "hidewidgets": // widgets with a slash
                    p.Width = 1.8f;
                    using (GraphicsPath one = Round(-9f, -8f, 7.6f, 7.6f, 2.2f)) g.DrawPath(p, one);
                    using (GraphicsPath two = Round(1.4f, -8f, 7.6f, 7.6f, 2.2f)) g.DrawPath(p, two);
                    using (GraphicsPath low = Round(-9f, 2.4f, 18f, 6.6f, 2.2f)) g.DrawPath(p, low);
                    g.DrawLine(p, -9.5f, -10f, 9.5f, 10f);
                    return true;
                case "pcmanager": // gauge
                    p.Width = 2f;
                    Arc(g, p, 0, 1f, 9.5f, 140, 260);
                    g.DrawLine(p, 0f, 1f, 4.4f, -3.4f);
                    return true;
                case "reminders": // list.bullet
                    p.Width = 1.8f;
                    for (int i = 0; i < 3; i++) { g.FillEllipse(b, -9.6f, -8f + i * 6.4f, 3.2f, 3.2f); g.DrawLine(p, -3.2f, -6.4f + i * 6.4f, 9f, -6.4f + i * 6.4f); }
                    return true;
                case "calendar": // calendar
                    p.Width = 1.7f;
                    using (GraphicsPath box = Round(-9.5f, -9f, 19f, 18.5f, 4f)) g.DrawPath(p, box);
                    g.DrawLine(p, -9.5f, -3.4f, 9.5f, -3.4f);
                    for (int row = 0; row < 2; row++)
                        for (int i = 0; i < 3; i++) g.FillEllipse(b, -6.2f + i * 5.1f, -0.4f + row * 4.2f, 2.2f, 2.2f);
                    return true;
                case "activity": // waveform.path.ecg
                    p.Width = 1.8f;
                    g.DrawLines(p, Pts(-10.5f, 1f, -5.5f, 1f, -2.8f, -8f, 1.6f, 8f, 4.4f, -2f, 5.8f, 1f, 10.5f, 1f));
                    return true;
                case "quicklook": // eye
                    p.Width = 1.7f;
                    g.DrawBezier(p, -10.5f, 0f, -5f, -8.6f, 5f, -8.6f, 10.5f, 0f);
                    g.DrawBezier(p, -10.5f, 0f, -5f, 8.6f, 5f, 8.6f, 10.5f, 0f);
                    g.FillEllipse(b, -3.2f, -3.2f, 6.4f, 6.4f);
                    return true;
                case "quicknote": // note.text
                    p.Width = 1.8f;
                    using (GraphicsPath box = Round(-9f, -10f, 18f, 20f, 4f)) g.DrawPath(p, box);
                    for (int i = 0; i < 3; i++) g.DrawLine(p, -4.6f, -4.4f + i * 4.4f, i == 2 ? 1.4f : 4.6f, -4.4f + i * 4.4f);
                    return true;
                default:
                    return PaintFocus(g, name, b, p);
            }
        }
    }
}
