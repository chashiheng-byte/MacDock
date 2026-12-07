// More cache folders for the Cleaner list: other browsers, app caches, developer tool caches and GPU shader caches.
// Same rules as the rest: only folders that really exist, never through a link or junction, left alone while the app is open.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MacDock
{
    static partial class PcData
    {
        static void AddCacheKinds(List<PcJunk> kinds, string fakeRoaming = null, string fakeLocal = null) // the two folders: for tests
        {
            string roaming = fakeRoaming ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                local = fakeLocal ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Func<string, string, string[]> profiles = (root, pattern) =>
            {
                try { return Directory.Exists(root) ? Directory.GetDirectories(root, pattern) : new string[0]; }
                catch (IOException) { return new string[0]; }
                catch (UnauthorizedAccessException) { return new string[0]; }
            };
            Action<string, string, string[], bool, IEnumerable<string>> add = (name, note, running, ticked, folders) =>
            {
                string[] there = folders.Where(d => Directory.Exists(d) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).ToArray();
                if (there.Length == 0) return;
                bool open = Running(running);
                kinds.Add(new PcJunk
                {
                    Name = name, Note = open ? AppLanguage.Format("Quit {0} first. Skipped while it is open", running[0]) : note, Folders = there,
                    MinAgeHours = 24, Apps = running, Cache = true, Picked = ticked, Recommended = ticked
                });
            };
            Func<string, string[], IEnumerable<string>> under = (root, subs) => subs.Select(s => Path.Combine(root, s));
            string[] web = { @"Cache\Cache_Data", "Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", "Service Worker\\CacheStorage" };

            // browsers the main Browser caches entry does not cover
            var other = new List<string>();
            other.AddRange(profiles(Path.Combine(local, @"Mozilla\Firefox\Profiles"), "*").Select(p => Path.Combine(p, "cache2")));
            other.AddRange(profiles(Path.Combine(local, @"Opera Software"), "Opera*").SelectMany(p => under(p, new[] { "Cache", @"Cache\Cache_Data", "Code Cache", "GPUCache" })));
            foreach (string p in profiles(Path.Combine(local, @"Vivaldi\User Data"), "*"))
                if (File.Exists(Path.Combine(p, "Preferences"))) other.AddRange(under(p, new[] { @"Cache\Cache_Data", "Code Cache", "GPUCache" }));
            add("Firefox, Opera and Vivaldi caches", "Sign-ins, bookmarks and history stay", new[] { "firefox", "opera", "vivaldi" }, true, other);

            // chat and editor apps: caches, crash reports and logs only
            add("Discord cache", "Cached images and web data. Messages and sign-in stay", new[] { "Discord" }, true, under(Path.Combine(roaming, "Discord"), web));
            add("Slack cache", "Cached web data. Messages and sign-in stay", new[] { "slack" }, true, under(Path.Combine(roaming, "Slack"), web));
            add("Teams cache", "Cached web data and logs. Chats and sign-in stay", new[] { "Teams", "ms-teams" },
                true, under(Path.Combine(roaming, @"Microsoft\Teams"), web).Concat(profiles(Path.Combine(local, "Packages"), "MSTeams_*").Select(p => Path.Combine(p, @"LocalCache\Microsoft\MSTeams\Logs"))));
            add("VS Code cache", "Cached data, extension downloads and logs. Settings and extensions stay", new[] { "Code" }, true,
                under(Path.Combine(roaming, "Code"), web.Concat(new[] { "CachedData", "CachedExtensionVSIXs", "logs", @"Crashpad\reports" }).ToArray()));

            // package manager caches: downloaded again when a project needs them
            add("npm, pip, Yarn and NuGet caches", "Downloaded packages. Projects fetch them again when needed", null, true,
                new[] { Path.Combine(local, "npm-cache"), Path.Combine(local, @"pip\Cache"), Path.Combine(local, @"Yarn\Cache"), Path.Combine(local, @"NuGet\v3-cache"), Path.Combine(local, @"NuGet\plugins-cache") });

            // GPU shader caches: games and apps rebuild them, so the first start afterwards is a little slower. Not ticked.
            add("GPU shader caches", "NVIDIA, AMD, Intel and Steam. Games rebuild them on next start", null, false,
                new[] { @"NVIDIA\DXCache", @"NVIDIA\GLCache", @"AMD\DxCache", @"AMD\DxcCache", @"AMD\GLCache", @"Intel\ShaderCache", @"Steam\htmlcache" }.Select(s => Path.Combine(local, s)));
        }
    }
}
