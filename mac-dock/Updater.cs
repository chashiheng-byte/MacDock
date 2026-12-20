// "Check for Updates..." : compares the running version with the latest GitHub release, downloads its installer to
// Downloads, checks the SHA-256 the release states, and runs it only when the person clicks Install. The dock never
// renames or replaces its own exe. Settings live in %APPDATA%\MacDock, which the installer does not touch.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    static class Updater
    {
        const string Api = "https://api.github.com/repos/gadgetcue/MacDock/releases/latest";
        const string Downloads = "https://github.com/gadgetcue/MacDock/releases/download/";
        const string Setup = "MacDock-Setup.exe";
        static int busy;

        internal sealed class Release { public string Tag, Url, Sha, SumsUrl; }

        internal static void Run()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            var t = new Thread(() =>
            {
                try { Do(); }
                catch (Exception e) { Program.Log("update: " + e); try { UpdateToast.Post("Update failed: " + e.Message, 8); } catch { } }
                finally { busy = 0; }
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA); // the Install question
            t.Start();
        }

        static Version Parse(string s)
        {
            Match m = Regex.Match(s ?? "", @"\d+(\.\d+){1,3}");
            Version v;
            return m.Success && Version.TryParse(m.Value, out v) ? v : null;
        }

        static Version NormalizeVersion(Version v)
        {
            if (v == null) return null;
            return new Version(v.Major, v.Minor, v.Build < 0 ? 0 : v.Build, v.Revision < 0 ? 0 : v.Revision);
        }

        // The installer and its SHA-256 from the release JSON (GitHub's asset "digest", else the SHA256SUMS.txt asset).
        // Only addresses under this project's own release downloads are accepted.
        internal static Release Pick(string json)
        {
            var o = new JavaScriptSerializer { MaxJsonLength = 8 << 20 }.DeserializeObject(json) as Dictionary<string, object>;
            if (o == null) return null;
            object v;
            var r = new Release { Tag = o.TryGetValue("tag_name", out v) ? v as string : null };
            var assets = o.TryGetValue("assets", out v) ? v as object[] : null;
            foreach (object a in assets ?? new object[0])
            {
                var d = a as Dictionary<string, object>;
                if (d == null) continue;
                string name = d.TryGetValue("name", out v) ? v as string : null;
                string url = d.TryGetValue("browser_download_url", out v) ? v as string : null;
                if (url == null || !url.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase)) continue;
                if (name == Setup)
                {
                    r.Url = url;
                    string digest = d.TryGetValue("digest", out v) ? v as string : null;
                    if (digest != null && digest.StartsWith("sha256:")) r.Sha = digest.Substring(7);
                }
                else if (name == "SHA256SUMS.txt") r.SumsUrl = url;
            }
            return r;
        }

        internal static string FromSums(string sums)
        {
            Match m = Regex.Match(sums ?? "", @"(?im)^([0-9a-f]{64})[ \t]+\*?" + Regex.Escape(Setup) + @"\s*$");
            return m.Success ? m.Groups[1].Value : null;
        }

        internal static bool Matches(string file, string sha)
        {
            if (sha == null || sha.Length != 64) return false;
            using (var h = SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(h.ComputeHash(s)).Replace("-", "").Equals(sha, StringComparison.OrdinalIgnoreCase);
        }

        static string Get(string url)
        {
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "MacDock-Updater";
                return wc.DownloadString(url);
            }
        }

        static void Do()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            UpdateToast.Post("Checking for updates…", 30);
            Release r = Pick(Get(Api));
            Version latest = r == null ? null : Parse(r.Tag), cur = Parse(Application.ProductVersion);
            if (latest == null) throw new Exception("no release found");
            if (cur != null && NormalizeVersion(latest) <= NormalizeVersion(cur)) { Thread.Sleep(2000); UpdateToast.Post(AppLanguage.Format("MacDock {0} is up to date.", cur)); return; }
            if (r.Url == null) throw new Exception("the release has no " + Setup);
            if (r.Sha == null && r.SumsUrl != null) r.Sha = FromSums(Get(r.SumsUrl));
            if (r.Sha == null) throw new Exception("the release states no SHA-256 for the installer");

            UpdateToast.Post("Downloading MacDock " + latest + "…", 600);
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "MacDock-Setup-" + latest + ".exe");
            if (!File.Exists(file) || !Matches(file, r.Sha))
            {
                string part = file + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    using (var wc = new WebClient())
                    {
                        wc.Headers[HttpRequestHeader.UserAgent] = "MacDock-Updater";
                        wc.DownloadFile(r.Url, part);
                    }
                    if (!Matches(part, r.Sha)) throw new Exception("the download did not match its checksum and was removed");
                    if (File.Exists(file)) File.Replace(part, file, null);
                    else File.Move(part, file);
                }
                finally
                {
                    try { if (File.Exists(part)) File.Delete(part); } catch { }
                }
            }
            UpdateToast.Dismiss();
            Offer(file, latest.ToString(), r.Sha);
        }

        // Nothing runs unless the person clicks Yes (No is the default button).
        internal static void Offer(string file, string version, string sha)
        {
            if (MacBox.Show(AppLanguage.Format("MacDock {0} is downloaded and its checksum matches.\n\n{1}\n\nInstall it now? Your pins and settings are kept.", version, file),
                "MacDock Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, (MessageBoxOptions)0x40000) != DialogResult.Yes) return;
            if (!Matches(file, sha)) throw new Exception("the installer changed after it was checked");
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
    }
}
