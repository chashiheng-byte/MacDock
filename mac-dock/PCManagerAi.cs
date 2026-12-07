// Deep Cleanup's "AI app leftovers": only named cache, log, crash and update folders of AI tools found on this PC.
// Never settings, sign-ins, memory, instructions, chats, sessions, projects, worktrees, models or generated files.
// Never ticked for you, and never part of Boost, Auto Boost or Recommended Cleanup.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MacDock
{
    static partial class PcData
    {
        static void AddAiKinds(List<PcJunk> kinds)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Func<string, string[], IEnumerable<string>> under = (root, subs) => subs.Select(s => Path.Combine(root, s));
            Action<string, string, int, string[], IEnumerable<string>> add = (name, note, hours, running, folders) =>
            {
                // only folders that are really there, and never through a link or junction
                string[] there = folders.Where(d => Directory.Exists(d) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).ToArray();
                if (there.Length == 0) return;
                bool open = Running(running);
                kinds.Add(new PcJunk { Name = name, Note = open ? AppLanguage.Format("Quit {0} first. Skipped while it is open", running[0]) : note, Folders = there, MinAgeHours = hours, Apps = running, Ai = true });
            };

            // desktop apps: the app's own web caches, crash reports and logs. Left alone while the app is open.
            string[] web = { @"Cache\Cache_Data", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", @"Crashpad\reports", "CachedData", "CachedExtensionVSIXs", "logs" };
            foreach (var app in new[] { new[] { "Claude", "Claude_*" }, new[] { "ChatGPT", "OpenAI.ChatGPT*" }, new[] { "Codex", "OpenAI.Codex*" }, new[] { "Cursor", null }, new[] { "Windsurf", null }, new[] { "Antigravity", null } })
            {
                var roots = new List<string> { Path.Combine(roaming, app[0]) };
                string packages = Path.Combine(local, "Packages");
                if (app[1] != null && Directory.Exists(packages))
                    roots.AddRange(Directory.GetDirectories(packages, app[1]).Select(p => Path.Combine(p, @"LocalCache\Roaming", app[0])));
                add(AppLanguage.Format("{0} app caches and logs", app[0]), "Caches, crash reports and logs. Chats and sign-in stay", 24, new[] { app[0] }, roots.SelectMany(r => under(r, web)));
            }

            // command line tools and local models: temporary and log folders only
            add("Claude Code leftovers", "Old debug logs, shell snapshots and caches. Chats and memory stay", 24, null,
                under(Path.Combine(home, ".claude"), new[] { "debug", "shell-snapshots", "telemetry", "cache" }).Concat(new[] { Path.Combine(local, @"claude-cli-nodejs\Cache") }));
            add("Codex leftovers", "Old logs and caches. Sessions and sign-in stay", 24, new[] { "Codex" }, under(Path.Combine(home, ".codex"), new[] { "cache", "log" }));
            add("Cline cache", "Downloaded model lists and caches. Tasks stay", 24, new[] { "Code" }, new[] { Path.Combine(roaming, @"Code\User\globalStorage\saoudrizwan.claude-dev\cache") });
            add("Ollama update downloads", "Old installers. Models stay", 168, null, new[] { Path.Combine(local, @"Ollama\updates") });

            // installers an updater has already used
            foreach (string app in new[] { "Cursor", "Windsurf", "Antigravity", "Claude", "ChatGPT", "Codex" })
                add(AppLanguage.Format("{0} old installers", app), "Update downloads older than a week", 168, new[] { app }, new[] { Path.Combine(local, app.ToLowerInvariant() + "-updater") });
        }

        static bool Running(string[] apps)
        {
            if (apps == null) return false;
            foreach (string name in apps)
            {
                Process[] found = Process.GetProcessesByName(name);
                foreach (Process p in found) p.Dispose();
                if (found.Length > 0) return true;
            }
            return false;
        }
    }
}

namespace MacDock
{
    sealed partial class PCManagerApp
    {
        void AddAiPage(List<Item> l)
        {
            List<PcJunk> ai = junk.Where(j => j.Ai).ToList();
            if (ai.Count == 0) { l.Add(new Item { Title = "No AI app leftovers found" }); return; }
            l.Add(new Item { Title = AppLanguage.Format("Selected: {0}", Size_(ai.Where(j => j.Picked).Sum(j => j.Bytes))), Button = "Clean", Run = CleanPicked, Second = "Rescan", Run2 = () => Load_(9, true) });
            l.Add(Head("Deleted for good, not to the Recycle Bin"));
            foreach (PcJunk each in ai)
            {
                PcJunk j = each;
                l.Add(new Item { Title = j.Name, Sub = j.Note, Value = Size_(j.Bytes), Check = j.Picked, Flip = () => { if (Busy) return; j.Picked = !j.Picked; Invalidate(); } });
            }
            if (removed.Count > 0)
            {
                l.Add(Head("Removed"));
                foreach (string line in removed.Take(20)) l.Add(new Item { Title = line });
            }
        }
    }
}
