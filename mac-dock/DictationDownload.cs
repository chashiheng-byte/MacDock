// "Download Whisper" in Settings > Dictation: only on a click. The model comes from the whisper.cpp model repository and the
// program (when this PC has none) from the official whisper.cpp GitHub release; both are checked against pinned published
// hashes before they are used. Nothing here runs on its own.

using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace MacDock
{
    static class WhisperDownload
    {
        public static readonly string[][] Models =
        {
            // file, label, size, SHA-1 as published with the models
            new[] { "ggml-base.bin", "Whisper Base", "148 MB", "465707469ff3a37a2b9b8d8f89f2f99de7299dac" },
            new[] { "ggml-small.bin", "Whisper Small", "488 MB", "55356645c2b361a969dfd0ef2c5a50d530afd8d5" }
        };

        static string Local { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        static string Folder { get { return Path.Combine(Local, @"MacDock\whisper"); } }

        // whisper.cpp's own CPU build for 64-bit Windows (release b5907), SHA-256 as GitHub publishes it.
        const string EngineUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip";
        const string EngineSha256 = "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b";

        static readonly object stateGate = new object();
        static int generation;
        static volatile bool cancel;
        static HttpWebRequest activeRequest;
        static WebResponse activeResponse;
        static Stream activeStream;
        static System.Diagnostics.Process activeProcess;
        public static volatile string Busy;  // the model row being downloaded, else null
        public static volatile int Percent;
        public static volatile string Error;

        // Already on this PC, in MacDock's folder or EditCue's: never fetched twice.
        public static string Existing(string file)
        {
            foreach (string dir in new[] { Folder, Path.Combine(Local, @"EditCue\whisper") })
                if (File.Exists(Path.Combine(dir, file))) return Path.Combine(dir, file);
            return null;
        }

        static bool TryBegin(string key, out int gen)
        {
            lock (stateGate)
            {
                if (Busy != null) { gen = 0; return false; }
                gen = ++generation;
                Busy = key;
                Percent = 0;
                Error = null;
                cancel = false;
                activeRequest = null;
                activeResponse = null;
                activeStream = null;
                activeProcess = null;
                return true;
            }
        }

        static void Finish(int gen)
        {
            lock (stateGate)
            {
                if (generation == gen)
                {
                    Busy = null;
                    activeRequest = null;
                    activeResponse = null;
                    activeStream = null;
                    activeProcess = null;
                }
            }
        }

        static bool IsCanceled(int gen)
        {
            lock (stateGate) return cancel || gen != generation;
        }

        static void ThrowIfCanceled(int gen)
        {
            if (IsCanceled(gen)) throw new OperationCanceledException();
        }

        public static void Cancel()
        {
            HttpWebRequest req;
            WebResponse resp;
            Stream stream;
            System.Diagnostics.Process proc;
            lock (stateGate)
            {
                cancel = true;
                req = activeRequest;
                resp = activeResponse;
                stream = activeStream;
                proc = activeProcess;
                activeRequest = null;
                activeResponse = null;
                activeStream = null;
                activeProcess = null;
            }
            if (req != null) { try { req.Abort(); } catch { } }
            if (stream != null) { try { stream.Dispose(); } catch { } }
            if (resp != null) { try { resp.Close(); } catch { } }
            if (proc != null) { try { if (!proc.HasExited) proc.Kill(); } catch { } }
        }

        // The streaming engine: sherpa-onnx 2.0.3 (k2-fsa on GitHub, Apache-2.0) and an Indian-English streaming Zipformer
        // (Hugging Face, Apache-2.0), both at pinned versions and SHA-256.
        public const string Streaming = "zipformer";
        const string RuntimeUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.3/sherpa-onnx-v2.0.3-win-x64-shared-MT-Release-no-tts.tar.bz2";
        const string RuntimeSha256 = "e1536db1fcd1dde829f3cf26dfdbf60909aee6984983f6cd16b03b1352ac43fc";
        const string ModelUrl = "https://huggingface.co/Akshatkasera007/STT-streaming-zipformer-indian-en/resolve/cacf6b88ddc98ac5d3b785e7e050726a35f0c81b/";
        static readonly string[][] ModelFiles =
        {
            new[] { SherpaDictation.Encoder, "e828f992202ea789ef169a4c205502047a36e72974ad906e680fea783761b40e" },
            new[] { SherpaDictation.Decoder, "94e469437340393baa5ad70171c321a21bd8dc37b6dc9ee87eedbc59b98783bf" },
            new[] { SherpaDictation.Joiner, "eaeac84ef0b928bc923f3ff21ad81ece23e119932a11591e24ca8de2da8e91f3" },
            new[] { SherpaDictation.Tokens, "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb" }
        };

        public static void StartStreaming()
        {
            int gen;
            if (!TryBegin(Streaming, out gen)) return;
            try
            {
                new System.Threading.Thread(() =>
                {
                    try
                    {
                        ThrowIfCanceled(gen);
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        string runtime = SherpaDictation.RuntimeDir, models = SherpaDictation.ModelDir;
                        Directory.CreateDirectory(runtime);
                        Directory.CreateDirectory(models);
                        if (!File.Exists(Path.Combine(runtime, "sherpa-onnx-c-api.dll"))) FetchRuntime(runtime, gen);
                        foreach (string[] file in ModelFiles)
                        {
                            ThrowIfCanceled(gen);
                            string target = Path.Combine(models, file[0]);
                            if (!File.Exists(target)) using (var sha = SHA256.Create()) Fetch(ModelUrl + file[0], target, sha, file[1], gen);
                        }
                        ThrowIfCanceled(gen);
                        SetCfg.Set("dictation-live", "stream", true);
                        SetCfg.Set("dictation-engine", "whisper", true); // "whisper": MacDock's own engines, not Windows'
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { if (!IsCanceled(gen)) { Error = e.Message; Program.Log("Speech engine download: " + e.Message); } }
                    finally { Finish(gen); }
                }) { IsBackground = true, Name = "speech-download" }.Start();
            }
            catch (Exception e) { Error = e.Message; Finish(gen); }
        }

        // Unpacked by Windows' own tar into a new empty folder; only the libraries are kept, by file name.
        static void FetchRuntime(string runtime, int gen)
        {
            string archive = Path.Combine(SherpaDictation.Root, "runtime-" + Guid.NewGuid().ToString("N") + ".tar.bz2");
            string temp = Path.Combine(SherpaDictation.Root, "unpack-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var sha = SHA256.Create()) Fetch(RuntimeUrl, archive, sha, RuntimeSha256, gen);
                ThrowIfCanceled(gen);
                Directory.CreateDirectory(temp);
                var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"), "-xf \"" + archive + "\" -C \"" + temp + "\"") { UseShellExecute = false, CreateNoWindow = true };
                using (var tar = System.Diagnostics.Process.Start(start))
                {
                    lock (stateGate)
                    {
                        if (cancel || gen != generation)
                        {
                            try { if (!tar.HasExited) tar.Kill(); } catch { }
                            throw new OperationCanceledException();
                        }
                        activeProcess = tar;
                    }
                    try
                    {
                        if (!tar.WaitForExit(180000)) { try { tar.Kill(); } catch { } throw new InvalidDataException("Unpacking took too long"); }
                        ThrowIfCanceled(gen);
                        if (tar.ExitCode != 0) throw new InvalidDataException("The runtime could not be unpacked");
                    }
                    finally
                    {
                        lock (stateGate) { if (ReferenceEquals(activeProcess, tar)) activeProcess = null; }
                    }
                }
                // the C library last: its presence means the folder is complete
                string[] dlls = Directory.GetFiles(temp, "*.dll", SearchOption.AllDirectories);
                Array.Sort(dlls, (a, b) => (Path.GetFileName(a) == "sherpa-onnx-c-api.dll").CompareTo(Path.GetFileName(b) == "sherpa-onnx-c-api.dll"));
                foreach (string dll in dlls)
                {
                    ThrowIfCanceled(gen);
                    if (Path.GetFileName(Path.GetDirectoryName(dll)) == "lib") File.Copy(dll, Path.Combine(runtime, Path.GetFileName(dll)), true);
                }
            }
            finally
            {
                TryDelete(archive);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
                catch (Exception e) { Program.Log("Speech engine download: " + e.Message); }
            }
        }

        // A model the user fetched themselves: a Whisper .bin is used where it is; the Zipformer's four files are copied into
        // MacDock's folder once each matches its published SHA-256 (the runtime still comes from the Download button).
        public static void Import(string path)
        {
            if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                lock (stateGate) { if (Busy != null) return; Error = null; }
                SetCfg.Set("dictation-whisper", path, true);
                return;
            }
            int gen;
            if (!TryBegin(Streaming, out gen)) return;
            try
            {
                new System.Threading.Thread(() =>
                {
                    try
                    {
                        string from = Path.GetDirectoryName(path);
                        foreach (string[] file in ModelFiles)
                        {
                            ThrowIfCanceled(gen);
                            string source = Path.Combine(from, file[0]), got;
                            if (!File.Exists(source)) throw new InvalidDataException(file[0] + " is not in that folder");
                            using (var sha = SHA256.Create()) using (var s = File.OpenRead(source)) got = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
                            if (got != file[1]) throw new InvalidDataException(file[0] + " is not the published file");
                        }
                        Directory.CreateDirectory(SherpaDictation.ModelDir);
                        foreach (string[] file in ModelFiles)
                        {
                            ThrowIfCanceled(gen);
                            string target = Path.Combine(SherpaDictation.ModelDir, file[0]);
                            string staged = target + "." + Guid.NewGuid().ToString("N") + ".part";
                            try
                            {
                                File.Copy(Path.Combine(from, file[0]), staged, true);
                                ReplaceFileAtomically(staged, target);
                            }
                            finally { TryDelete(staged); }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { if (!IsCanceled(gen)) { Error = e.Message; Program.Log("Speech model import: " + e.Message); } }
                    finally { Finish(gen); }
                }) { IsBackground = true, Name = "speech-import" }.Start();
            }
            catch (Exception e) { Error = e.Message; Finish(gen); }
        }

        public static void Open(string target)
        {
            try { System.Diagnostics.Process.Start(target); }
            catch (Exception e) { Program.Log("Dictation link: " + e.Message); }
        }

        // MacDock's own copies only.
        public static bool Owns(string file) { return File.Exists(Path.Combine(Folder, file)); }

        public static void Delete(string file)
        {
            try
            {
                if (file == Streaming) { SherpaDictation.Unload(); Directory.Delete(SherpaDictation.ModelDir, true); return; }
                string path = Path.Combine(Folder, file);
                File.Delete(path);
                if (SetCfg.Get("dictation-whisper") == path) SetCfg.Set("dictation-whisper", "", true);
            }
            catch (Exception e) { Error = e.Message; Program.Log("Speech engine delete: " + e.Message); }
        }

        // Fetches whatever is missing: the program, then the chosen model.
        public static void Start(string[] model)
        {
            int gen;
            if (!TryBegin(model[0], out gen)) return;
            try
            {
                new System.Threading.Thread(() =>
                {
                    try
                    {
                        ThrowIfCanceled(gen);
                        Directory.CreateDirectory(Folder);
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        if (!WhisperDictation.EngineFound)
                        {
                            string zip = Path.Combine(Folder, "whisper-bin-x64-" + Guid.NewGuid().ToString("N") + ".zip");
                            try
                            {
                                using (var sha = SHA256.Create()) Fetch(EngineUrl, zip, sha, EngineSha256, gen);
                                ThrowIfCanceled(gen);
                                Unpack(zip);
                            }
                            finally { TryDelete(zip); }
                        }
                        ThrowIfCanceled(gen);
                        string have = Existing(model[0]);
                        if (have == null)
                        {
                            have = Path.Combine(Folder, model[0]);
                            using (var sha = SHA1.Create()) Fetch("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + model[0], have, sha, model[3], gen);
                        }
                        ThrowIfCanceled(gen);
                        SetCfg.Set("dictation-whisper", have, true);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { if (!IsCanceled(gen)) { Error = e.Message; Program.Log("Whisper download: " + e.Message); } }
                    finally { Finish(gen); }
                }) { IsBackground = true, Name = "whisper-download" }.Start();
            }
            catch (Exception e) { Error = e.Message; Finish(gen); }
        }

        static void TryDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) { Program.Log("Temp file cleanup: " + e.Message); }
        }

        // Atomically replaces an existing target without destroying it on failure (e.g. AV lock or move error).
        static void ReplaceFileAtomically(string tempFile, string target)
        {
            if (!File.Exists(target))
            {
                try
                {
                    File.Move(tempFile, target);
                    return;
                }
                catch (IOException)
                {
                    if (!File.Exists(target)) throw;
                }
            }

            string backup = target + "." + Guid.NewGuid().ToString("N") + ".bak";
            bool movedOldToBackup = false;
            try
            {
                try
                {
                    File.Replace(tempFile, target, backup, true);
                    TryDelete(backup);
                    return;
                }
                catch (IOException)
                {
                    if (!File.Exists(target) && File.Exists(backup))
                    {
                        try { File.Move(backup, target); }
                        catch (Exception ex) { Program.Log("Model rollback failed: " + ex.Message); }
                    }
                    if (!File.Exists(target) || !File.Exists(tempFile)) throw;
                }

                File.Move(target, backup);
                movedOldToBackup = true;
                File.Move(tempFile, target);
                movedOldToBackup = false;
                TryDelete(backup);
            }
            catch
            {
                if (movedOldToBackup && !File.Exists(target) && File.Exists(backup))
                {
                    try { File.Move(backup, target); }
                    catch (Exception ex) { Program.Log("Model rollback failed: " + ex.Message); }
                }
                throw;
            }
            finally
            {
                if (File.Exists(target) && File.Exists(backup)) TryDelete(backup);
            }
        }

        // Written to a unique temp file in the same folder and atomically swapped in only once the hash matches.
        static void Fetch(string url, string target, HashAlgorithm sha, string expected, int gen)
        {
            string part = target + "." + Guid.NewGuid().ToString("N") + ".part";
            Percent = 0;
            HttpWebRequest request = null;
            try
            {
                ThrowIfCanceled(gen);
                request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = "MacDock";
                lock (stateGate)
                {
                    if (cancel || gen != generation) throw new OperationCanceledException();
                    activeRequest = request;
                }
                using (var response = request.GetResponse())
                {
                    lock (stateGate)
                    {
                        if (cancel || gen != generation) throw new OperationCanceledException();
                        activeResponse = response;
                    }
                    using (var from = response.GetResponseStream())
                    {
                        if (from == null) throw new IOException("Empty response stream");
                        lock (stateGate)
                        {
                            if (cancel || gen != generation) throw new OperationCanceledException();
                            activeStream = from;
                        }
                        using (var to = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[1 << 17];
                            long done = 0, total = response.ContentLength;
                            while (true)
                            {
                                ThrowIfCanceled(gen);
                                int n = from.Read(buffer, 0, buffer.Length);
                                if (n <= 0) break;
                                ThrowIfCanceled(gen);
                                to.Write(buffer, 0, n);
                                done += n;
                                if (total > 0) Percent = (int)(done * 100 / total);
                            }
                            to.Flush(true);
                        }
                    }
                }
                ThrowIfCanceled(gen);
                string got;
                using (var f = File.OpenRead(part)) got = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                ThrowIfCanceled(gen);
                if (got != expected) throw new InvalidDataException("The downloaded file did not match the published one");
                ReplaceFileAtomically(part, target);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                if (IsCanceled(gen)) throw new OperationCanceledException();
                throw;
            }
            finally
            {
                lock (stateGate)
                {
                    if (ReferenceEquals(activeRequest, request))
                    {
                        activeRequest = null;
                        activeResponse = null;
                        activeStream = null;
                    }
                }
                TryDelete(part);
            }
        }

        // Only whisper-cli and its libraries, flat (file names only, so nothing can land outside the folder).
        static void Unpack(string zip)
        {
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var entry in archive.Entries)
                {
                    string name = Path.GetFileName(entry.FullName);
                    if (name.Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("whisper-server.exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        entry.ExtractToFile(Path.Combine(Folder, name), true);
                }
            if (!File.Exists(Path.Combine(Folder, "whisper-cli.exe"))) throw new InvalidDataException("The release has no whisper-cli.exe");
        }
    }

    sealed partial class SettingsForm
    {
        // Which engine types the words, then the downloads, then what is not here yet.
        void SpeechEngineRows()
        {
            Head("Speech engine");
            Note("Which should I pick? Zipformer: words as you speak, least CPU.");
            bool windows = SetCfg.Get("dictation-engine") == "windows";
            bool zip = SherpaDictation.Installed, whisper = WhisperDictation.Model != null && WhisperDictation.EngineFound;
            string active = windows || (!zip && !whisper) ? "windows" : SherpaDictation.Selected ? "zipformer" : "whisper";
            Action rebuild = () => BeginInvoke((Action)(() => BuildPage(current)));
            Action<string> use = which =>
            {
                SetCfg.Set("dictation-engine", which == "windows" ? "windows" : "whisper", true);
                if (which != "windows") SetCfg.Set("dictation-live", which == "zipformer" ? "stream" : "whisper", true);
                rebuild();
            };
            SetCard c = NewCard();
            bool busy = WhisperDownload.Busy == WhisperDownload.Streaming;
            Func<string> state = () => WhisperDownload.Busy == WhisperDownload.Streaming ? WhisperDownload.Percent + "%  Cancel" : active == "zipformer" ? null : SherpaDictation.Installed ? "Installed" : "Download (102 MB)";
            SetRow row = Link(c, "Zipformer English (India)", state(), () =>
            {
                if (WhisperDownload.Busy == WhisperDownload.Streaming) { WhisperDownload.Cancel(); return; }
                if (SherpaDictation.Installed) { use("zipformer"); return; }
                if (WhisperDownload.Busy != null) return;
                WhisperDownload.StartStreaming();
                rebuild();
            });
            row.Chevron = false;
            row.Check = active == "zipformer" && !busy;
            row.Sub = "Recommended: fastest, real-time. CPU, Apache-2.0.";
            row.Source = () => WhisperDownload.Open("https://huggingface.co/Akshatkasera007/STT-streaming-zipformer-indian-en");
            if (busy) Watch(row, WhisperDownload.Streaming, state);
            row = Link(c, "Whisper only", whisper ? null : "Needs a model", () => { if (whisper) use("whisper"); });
            row.Chevron = false;
            row.Check = active == "whisper";
            row.Sub = "Slower to appear, much more CPU. MIT.";
            row.Source = () => WhisperDownload.Open("https://github.com/ggml-org/whisper.cpp/releases");
            row = Link(c, "Windows built-in", null, () => use("windows"));
            row.Chevron = false;
            row.Check = active == "windows";
            row.Sub = "Basic accuracy. Nothing to download.";
            if (zip) Link(c, "Delete Zipformer", null, () => { WhisperDownload.Delete(WhisperDownload.Streaming); rebuild(); }).Chevron = false;

            Head("Typing");
            c = NewCard();
            DictationTypingRows(c);
            if (zip && whisper) Toggle(c, "Correct with Whisper (best text)", SetCfg.GetBool("dictation-correct", true), v => SetCfg.SetBool("dictation-correct", v));
            Info(c, "Run on", "CPU");
            Note("CPU while speaking here: Zipformer 1%, corrected 3%, Whisper only 20-36%.");

            Head("Whisper models");
            c = NewCard();
            foreach (string[] each in WhisperDownload.Models)
            {
                string[] model = each;
                string have = WhisperDownload.Existing(model[0]);
                bool chosen = have != null && WhisperDictation.Model == have && WhisperDictation.EngineFound;
                Func<string> show = () => WhisperDownload.Busy == model[0] ? WhisperDownload.Percent + "%  Cancel" : !WhisperDictation.EngineFound ? "Download (" + (have == null ? model[2] + " + 9 MB program)" : "9 MB program)") : chosen ? null : have != null ? "Installed" : "Download (" + model[2] + ")";
                var item = Link(c, model[1], show(), null);
                item.Chevron = false;
                item.Check = chosen && WhisperDownload.Busy != model[0];
                item.Sub = model[0] == "ggml-base.bin" ? "Light. Recommended for correction." : "Better with hard words. Slower.";
                item.Click = () =>
                {
                    if (WhisperDownload.Busy == model[0]) { WhisperDownload.Cancel(); return; }
                    if (WhisperDownload.Busy != null) return;
                    if (have != null && WhisperDictation.EngineFound) { SetCfg.Set("dictation-whisper", have, true); rebuild(); return; }
                    WhisperDownload.Start(model);
                    rebuild();
                };
                item.Source = () => WhisperDownload.Open("https://huggingface.co/ggerganov/whisper.cpp");
                if (WhisperDownload.Busy == model[0]) Watch(item, model[0], show);
                if (WhisperDownload.Owns(model[0])) Link(c, "Delete " + model[1], null, () => { WhisperDownload.Delete(model[0]); rebuild(); }).Chevron = false;
            }
            Head("Model files");
            c = NewCard();
            SetRow folderRow = Link(c, "Open models folder", null, () =>
            {
                string folder = Path.GetDirectoryName(SherpaDictation.Root);
                Directory.CreateDirectory(folder);
                WhisperDownload.Open(folder);
            });
            folderRow.Chevron = false; folderRow.Out = true;
            Link(c, "Import from file...", WhisperDownload.Busy == WhisperDownload.Streaming ? "Checking..." : null, () =>
            {
                using (var d = new MacOpenDialog { Title = "Choose a Whisper model (ggml-*.bin) or the Zipformer's tokens.txt", Filter = "Speech models|*.bin;*.onnx;*.txt" })
                    if (d.ShowDialog(this) == DialogResult.OK) { WhisperDownload.Import(d.FileName); rebuild(); }
            }).Chevron = false;
            Note(WhisperDownload.Error != null ? "Failed: " + WhisperDownload.Error : "From the official downloads, only when you click.");

            Head("Coming soon");
            c = NewCard();
            foreach (string[] each in new[] {
                new[] { "Parakeet-TDT 0.6B", "Accuracy-focused.", "https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2" },
                new[] { "Nemotron streaming", "Real-time.", "https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b" },
                new[] { "Whisper on GPU", "NVIDIA CUDA build.", "https://github.com/ggml-org/whisper.cpp/releases" },
                new[] { "Moonshine", "Light. CPU.", "https://github.com/moonshine-ai/moonshine" },
                new[] { "Zipformer English (Kroko)", "Real-time, other accents. CPU.", "https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models" } })
            {
                string[] soon = each;
                SetRow later = Info(c, soon[0], "Coming soon");
                later.Sub = soon[1];
                later.Source = () => WhisperDownload.Open(soon[2]);
            }
        }

        // Keeps a downloading row's percentage current, then redraws the page.
        void Watch(SetRow row, string key, Func<string> show)
        {
            var tick = new Timer { Interval = 300 };
            tick.Tick += (s, e) =>
            {
                if (IsDisposed || current != "dictation-engine") { tick.Dispose(); return; }
                if (WhisperDownload.Busy == key) { row.Value = show(); row.Invalidate(); return; }
                tick.Dispose();
                BuildPage(current);
            };
            tick.Start();
            Disposed += (s, e) => tick.Dispose();
        }
    }
}
