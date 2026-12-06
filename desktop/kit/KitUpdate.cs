#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AppBase.Kit
{
    // Updates through the app's installer (04 sections 2, 4 and 6): read the manifest and check its signature (KitSignature),
    // download into <data>/updates, check every file's size and sha256, and start the installer once the app has quit, after
    // checking the files once more. The installer waits for the app to end,
    // installs silently and, when asked to, opens the app again. Either the whole package (kind full, install installer),
    // or, when shell.update.parts_file names the installed-parts record, the parts whose part_version differs from it plus
    // the installer entry (kind part, install installer), listed for the installer in update.json. update.mode (a
    // setting, auto when the app declares none): auto checks every check_hours, downloads in the background and installs
    // on quitting; notify only checks; off checks only when the page asks. Off screen nothing runs on its own. All of it
    // runs on the window's thread.
    sealed class KitUpdate
    {
        readonly KitApp app;
        readonly HttpClient http;
        readonly int timeoutMs;
        readonly string product;    // the app's own id; a manifest signed for another app is refused
        readonly string partsFile;  // the installed-parts record the app's installer writes; null for a whole package
        string state = "idle", version = "", code = "";
        int percent = -1;
        Plan plan;                  // what the last check found to fetch
        string ready;               // the verified installer
        List<string> readyFiles;    // every verified file the installer needs, the installer first
        KitJsonObject readyParts;   // part -> part_version of the parts in readyFiles; null for a whole package
        List<Expected> readyChecks; // size and sha256 of each of readyFiles, checked again right before the installer starts
        bool busy, automatic, reopen;
        System.Windows.Forms.Timer timer;

        public bool Installing { get; private set; }

        // What one check found: the files to fetch, the installer first.
        sealed class Plan
        {
            public string Version;
            public readonly List<KitJsonObject> Files = new List<KitJsonObject>();
            public KitJsonObject Parts;     // parts mode: part -> part_version of the parts fetched
        }

        sealed class Expected
        {
            public string Path, Sha256;
            public long Size;
        }

        KitUpdate(KitApp app)
        {
            this.app = app;
            timeoutMs = (int)app.Config.Int("shell.update.timeout_ms");
#if !NETCOREAPP
            // a program built with csc carries no target framework: .NET Framework then offers only TLS 1.0 and refuses SystemDefault
            var protocols = ServicePointManager.SecurityProtocol;
            if (protocols != SecurityProtocolType.SystemDefault && (protocols & SecurityProtocolType.Tls12) == 0) ServicePointManager.SecurityProtocol = protocols | SecurityProtocolType.Tls12;
#endif
            http = new HttpClient(Handler(app.Config.Str("shell.update.proxy"))) { Timeout = Timeout.InfiniteTimeSpan };
            product = app.Config.Str("shell.update.product");
            if (app.Config.Optional("shell.update.parts_file", "string", null) is string f)
            {
                try { partsFile = f.Trim().Length == 0 ? null : Path.GetFullPath(Path.Combine(app.Root, f)); }
                catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException) { partsFile = null; }
                if (partsFile == null) throw new KitConfigException("type", "shell.update.parts_file", "expected a path relative to the app root, or null");
            }
        }

        // Whether update requests go through a proxy is set, not left to the library (04 section 4.3): "system", "none",
        // or the address of one proxy (http://host:port).
        internal static HttpClientHandler Handler(string proxy)
        {
            if (proxy == "system") return new HttpClientHandler { UseProxy = true };
            if (proxy == "none") return new HttpClientHandler { UseProxy = false };
            if (Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
                return new HttpClientHandler { UseProxy = true, Proxy = new WebProxy(uri) };
            throw new KitConfigException("type", "shell.update.proxy", "expected system, none or an http:// address");
        }

        public static KitUpdate Create(KitApp app) => app.Config.Obj("shell.update", true) == null ? null : new KitUpdate(app);

        string Mode => app.SettingOr("update.mode", "auto") as string;

        static string Current => KitApp.Version;

        string Folder => Path.Combine(app.DataDir, KitData.UpdatesFolder);

        // Once the browser is up: what the last install did (04 section 4.2 item 6), told once. A parts install has
        // succeeded when the program is at the target version and the record has every part it was given at its version.
        // While the installer still runs (its file in updates is in use) nothing in the folder is touched; after a failed
        // parts install the verified files stay for the retry.
        public void Start()
        {
            if (!(app.State.TryGetValue("update", out var u) && u is KitJsonObject record && record.TryGetValue("installing", out var target))) return;
            var installer = record.TryGetValue("installer", out var i) && i is string name ? Path.Combine(Folder, SafeName(name)) : null;
            var running = installer != null && InUse(installer);
            var updated = !running && Compare((string)target, Current) == 0 && PartsInstalled(record);
            var parts = record.TryGetValue("parts", out var rp) ? rp as KitJsonObject : null;
            if (running || installer == null && !ClearFolder(null) && !updated)
            {
                app.Log.Write("update: the installer of " + target + " is still at work");
                Set("installing", (string)target, "");
                return;
            }
            if (updated || parts == null) ClearFolder(null);
            if (updated) app.State.Remove("update");
            else
            {
                var failed = new KitJsonObject { ["failed"] = target };
                if (parts != null) failed["failed_parts"] = KitJson.Clone(parts);
                app.State["update"] = failed;
            }
            app.SaveState();
            app.Log.Write("update: " + (updated ? "now at " + target : "still at " + Current + " after installing " + target));
            if (updated) Set("updated", (string)target, "");
            else Set("failed", (string)target, "install");
        }

        bool PartsInstalled(KitJsonObject record)
        {
            if (!(record.TryGetValue("parts", out var p) && p is KitJsonObject wanted) || wanted.Count == 0) return true;
            var have = partsFile == null ? null : ReadRecord(partsFile);
            if (have == null) return false;
            foreach (var pair in wanted)
                if (!(have.TryGetValue(pair.Key, out var v) && v is string s && s == pair.Value as string))
                {
                    app.Log.Write("update: part " + pair.Key + " is not recorded at " + pair.Value);
                    return false;
                }
            return true;
        }

        // False when the app updates by parts and its installed-parts record is not there: this copy was not installed by
        // the app's installer (it runs from a repository, say), so it is not updated from within; update.* answer unavailable.
        // A record that is there but cannot be read is something else: the check fails (install).
        public bool Installed => partsFile == null || File.Exists(partsFile);

        // Checks on a timer (the kernel off screen does not call this; the conformance host does).
        public void StartAutomatic()
        {
            if (!Installed) { app.Log.Write("update: no installed-parts record, so no checks: " + partsFile); return; }
            automatic = true;
            timer = new System.Windows.Forms.Timer { Interval = (int)Math.Min(int.MaxValue, app.Config.Int("shell.update.check_hours") * 3600000) };
            timer.Tick += (s, e) => Tick();
            timer.Start();
            Tick();
        }

        void Tick()
        {
            if (busy || state == "ready" || state == "installing" || Mode == "off") return;
            _ = CheckAsync();
        }

        // ---- the commands ---------------------------------------------------------------------------------------------
        public async Task<object> CheckAsync()
        {
            if (busy) throw new KitError("busy", "an update check or download is under way");
            if (state == "ready" || state == "installing") return new KitJsonObject { ["state"] = state };    // the downloaded one waits for its install
            busy = true;
            Set("checking", "", "");
            try
            {
                var found = await ReadManifest();
                plan = found;
                if (found == null) Set("idle", "", "");
                else Set("available", found.Version, "");
            }
            catch (UpdateFailure f) { plan = null; Fail(f, ""); }
            finally { busy = false; }
            // a version (with the same parts) whose install failed is not fetched again by itself; the page can still ask for it
            if (state == "available" && automatic && Mode == "auto" && !FailedBefore(plan)) _ = DownloadAsync();
            return new KitJsonObject { ["state"] = state };
        }

        bool FailedBefore(Plan p)
        {
            if (!(p != null && app.State.TryGetValue("update", out var u) && u is KitJsonObject r && r.TryGetValue("failed", out var f) && f as string == p.Version)) return false;
            return SameParts(r.TryGetValue("failed_parts", out var fp) ? fp as KitJsonObject : null, p.Parts);
        }

        static bool SameParts(KitJsonObject a, KitJsonObject b)
        {
            var na = a == null ? 0 : a.Count;
            var nb = b == null ? 0 : b.Count;
            if (na != nb) return false;
            if (na == 0) return true;
            foreach (var pair in a)
                if (!(b.TryGetValue(pair.Key, out var v) && v as string == pair.Value as string)) return false;
            return true;
        }

        // update.download answers once the download has begun; update.state reports the rest.
        public async Task<object> Download()
        {
            if (busy) throw new KitError("busy", "an update check or download is under way");
            if (plan == null && state != "ready") await CheckAsync();
            if (plan != null && !busy && state != "ready") _ = DownloadAsync();
            return new KitJsonObject { ["state"] = state };
        }

        async Task DownloadAsync()
        {
            busy = true;
            ready = null;
            readyFiles = null;
            readyParts = null;
            readyChecks = null;
            var p = plan;
            var target = p.Version;
            var folder = Folder;
            var fetching = "";
            Set("downloading", target, "");
            try
            {
                var paths = p.Files.Select(e => Path.Combine(folder, SafeName((string)e["file"]))).ToList();
                Directory.CreateDirectory(folder);
                ClearFolder(paths);
                long total = 0, done = 0, missing = 0;
                var needed = new List<int>();
                for (int i = 0; i < paths.Count; i++)
                {
                    var path = paths[i];
                    var size = (long)p.Files[i]["size"];
                    total += size;
                    // a file an earlier, interrupted run verified is not fetched again
                    if (File.Exists(path) && new FileInfo(path).Length == size && await Task.Run(() => Hash(path)) == (string)p.Files[i]["sha256"]) done += size;
                    else { needed.Add(i); missing += size; }
                }
                var free = FreeBytes(folder);
                if (missing > free) throw new UpdateFailure("disk", missing + " bytes to download, " + free + " free");
                foreach (var i in needed)
                {
                    fetching = paths[i] + ".part";
                    await Fetch(p.Files[i], paths[i], fetching, done, total);
                    done += (long)p.Files[i]["size"];
                }
                fetching = "";
                var files = new List<string>(paths);
                var checks = new List<Expected>();
                for (int i = 0; i < paths.Count; i++) checks.Add(new Expected { Path = paths[i], Size = (long)p.Files[i]["size"], Sha256 = (string)p.Files[i]["sha256"] });
                if (p.Parts != null)
                {
                    var list = WriteList(p, paths);
                    files.Add(list);
                    checks.Add(new Expected { Path = list, Size = new FileInfo(list).Length, Sha256 = await Task.Run(() => Hash(list)) });
                }
                ready = paths[0];
                readyFiles = files;
                readyParts = p.Parts;
                readyChecks = checks;
                Set("ready", target, "");
            }
            catch (Exception e) when (e is UpdateFailure || e is IOException || e is UnauthorizedAccessException || e is HttpRequestException)
            {
                if (fetching.Length > 0) try { File.Delete(fetching); } catch (Exception d) when (d is IOException || d is UnauthorizedAccessException) { }
                Fail(e as UpdateFailure ?? new UpdateFailure(e is HttpRequestException ? "network" : "disk", e.Message), target);
            }
            finally { busy = false; }
        }

        // update.json beside the files: what the installer installs (04 section 6).
        string WriteList(Plan p, List<string> paths)
        {
            var parts = new List<object>();
            for (int i = 1; i < p.Files.Count; i++)
            {
                var e = p.Files[i];
                parts.Add(new KitJsonObject
                {
                    ["part"] = e["part"], ["part_version"] = e["part_version"], ["file"] = Path.GetFileName(paths[i]), ["size"] = e["size"], ["sha256"] = e["sha256"],
                });
            }
            var list = Path.Combine(Folder, KitData.UpdateListFile);
            KitStore.Write(list, new KitJsonObject { ["contract"] = 1L, ["version"] = p.Version, ["installer"] = Path.GetFileName(paths[0]), ["parts"] = parts });
            return list;
        }

        bool ReadyThere => readyFiles != null && readyFiles.All(File.Exists);

        // update.apply: quit as the user would, then install and open again.
        public void Apply()
        {
            if (ready != null && !ReadyThere) { ready = null; readyFiles = null; Set("failed", version, "disk"); }    // removed since, by a virus scanner say
            if (ready == null) throw new KitError("unavailable", "no update has been downloaded");
            app.Window.BeginInvoke((Action)(() => app.Window.Quit("update")));
        }

        // ---- leaving --------------------------------------------------------------------------------------------------
        // On a deliberate exit: install after update.apply, or after any quit by the user, the page or the product when
        // update.mode is auto. Not on the --quit signal (an installer is ending the app), not when Windows shuts down.
        public void Leaving(string reason)
        {
            if (ready == null || !ReadyThere) return;
            reopen = reason == "update";
            if (!reopen && !(automatic && Mode == "auto" && (reason == "user" || reason == "page" || reason == "product"))) return;
            Installing = true;
            var record = new KitJsonObject { ["installing"] = version, ["installer"] = Path.GetFileName(ready) };
            if (readyParts != null) record["parts"] = KitJson.Clone(readyParts);
            app.State["update"] = record;
            app.SaveState();
            Set("installing", version, "");
        }

        // After the instance lock is free. Shell execute, so an installer that needs elevation can ask for it. {folder}
        // in the arguments is the folder that holds the downloaded files.
        public void Launch()
        {
            var changed = Changed();
            if (changed != null)
            {
                app.Log.Write("update: the installer was not started: " + changed);    // the next start reports install
                return;
            }
            var args = app.Config.Str(reopen ? "shell.update.installer_args" : "shell.update.installer_args_on_quit").Replace("{folder}", Path.GetDirectoryName(ready));
            try
            {
                Process.Start(new ProcessStartInfo(ready, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(ready) })?.Dispose();
                app.Log.Write("update: started " + ready + " " + args);
            }
            catch (Exception e) when (e is Win32Exception || e is InvalidOperationException)
            {
                app.Log.Write("update: the installer did not start: " + e.Message);     // the next start reports install
            }
        }

        // Null when every file handed to the installer still has the size and sha256 it was verified with, else what differs.
        string Changed()
        {
            if (readyChecks == null) return "nothing was verified";
            foreach (var e in readyChecks)
                try
                {
                    if (!File.Exists(e.Path)) return e.Path + " is gone";
                    if (new FileInfo(e.Path).Length != e.Size || Hash(e.Path) != e.Sha256) return e.Path + " changed after it was verified";
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return e.Path + " cannot be read: " + x.Message; }
            return null;
        }

        // ---- the manifest (04 section 2) ------------------------------------------------------------------------------
        // What to fetch for the newest version when it is newer than this program, or, with an installed-parts record, for
        // this version when a part is behind the record; else null.
        async Task<Plan> ReadManifest()
        {
            string source = null;
            var bytes = await Body(await Open(Urls(app.Config.Arr("shell.update.manifests")), true, url => source = url), "the manifest");
            // the signature comes from the source that answered and covers the bytes exactly as received
            var problem = KitSignature.Check(bytes, await Signature(source + KitSignature.Suffix));
            if (problem != null) throw new UpdateFailure("verify", "manifest signature: " + problem);
            KitJsonObject m;
            try { m = KitJson.ParseObject(KitJson.DecodeFile(bytes)); }
            catch (Exception e) when (e is FormatException || e is ArgumentException) { throw new UpdateFailure("manifest", e.Message); }
            var v = m.TryGetValue("version", out var vv) ? vv as string : null;
            if (!(m.TryGetValue("contract", out var c) && c is long cl && cl == 1)) throw new UpdateFailure("manifest", "contract is not 1");
            if (!(m.TryGetValue("channel", out var ch) && ch as string == app.Config.Str("shell.update.channel"))) throw new UpdateFailure("manifest", "another channel: " + ch);
            // one key signs every app's manifests: the signature alone does not say which app this one is for
            if (!(m.TryGetValue("product", out var pr) && pr as string == product)) throw new UpdateFailure("manifest", "another product: " + pr);
            if (Parse(v) == null) throw new UpdateFailure("manifest", "no version like 1.2.3: " + v);
            var order = Compare(v, Current);
            if (order < 0) return null;
            var entries = new List<KitJsonObject>();
            if (m.TryGetValue("packages", out var ps) && ps is List<object> list)
                foreach (var item in list)
                    if (item is KitJsonObject p && Is(p, "platform", KitData.UpdatePlatform)) entries.Add(p);
            if (partsFile != null && entries.Any(e => Is(e, "kind", "part") && Is(e, "install", "installer"))) return PartsPlan(v, order > 0, entries, partsFile);
            if (order == 0) return null;
            foreach (var p in entries)
                if (Is(p, "kind", "full") && Is(p, "install", "installer") && Entry(p, v) is KitJsonObject found)
                {
                    var whole = new Plan { Version = v };
                    whole.Files.Add(found);
                    return whole;
                }
            throw new UpdateFailure("manifest", "no full installer for " + KitData.UpdatePlatform + " in version " + v);
        }

        // The installer entry and every part whose part_version differs from the record. A part the record gives as false
        // was declined at install (left out by the user's choice) and is never fetched; a part the record does not name is
        // fetched. A record that is missing or cannot be read fails the check (install): the installed state is unknown,
        // and fetching every part, the declined ones too, could mean gigabytes nobody wanted.
        Plan PartsPlan(string v, bool newer, List<KitJsonObject> entries, string recordPath)
        {
            var installed = ReadRecord(recordPath);
            if (installed == null) throw new UpdateFailure("install", "the installed-parts record is missing or cannot be read: " + recordPath);
            var plan = new Plan { Version = v, Parts = new KitJsonObject() };
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { KitData.UpdateListFile };
            var parts = new HashSet<string>(StringComparer.Ordinal);
            KitJsonObject installer = null;
            foreach (var e in entries)
            {
                if (!Is(e, "kind", "part")) continue;
                var entry = Entry(e, v);
                if (entry == null) throw new UpdateFailure("manifest", "a part entry without file, size, sha256 or urls");
                var safe = SafeName((string)entry["file"]);
                if (!files.Add(safe) || safe.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || safe.EndsWith(".writing", StringComparison.OrdinalIgnoreCase))
                    throw new UpdateFailure("manifest", "an entry downloads to " + safe + ", which another entry or the kernel uses");
                if (Is(e, "install", "installer"))
                {
                    if (installer != null) throw new UpdateFailure("manifest", "more than one installer entry");
                    installer = entry;
                    continue;
                }
                if (!(e.TryGetValue("part", out var pn) && pn is string part && part.Length > 0 && e.TryGetValue("part_version", out var pv) && pv is string partVersion && partVersion.Length > 0))
                    throw new UpdateFailure("manifest", "a part entry without part or part_version");
                if (!parts.Add(part)) throw new UpdateFailure("manifest", "part " + part + " is listed twice");
                if (installed.TryGetValue(part, out var have) && (have is bool b && !b || have as string == partVersion)) continue;
                plan.Files.Add(entry);
                plan.Parts[part] = partVersion;
            }
            if (!newer && plan.Parts.Count == 0) return null;
            plan.Files.Insert(0, installer);
            app.Log.Write("update: " + v + (newer ? "" : " again") + ", parts " + (plan.Parts.Count == 0 ? "none" : string.Join(", ", plan.Parts.Keys)));
            return plan;
        }

        // The "parts" object of the record: part -> installed part_version, or false for a declined part. Null when the
        // record is missing or cannot be read.
        KitJsonObject ReadRecord(string path)
        {
            try
            {
                if (KitJson.ParseObject(KitJson.DecodeFile(File.ReadAllBytes(path))).TryGetValue("parts", out var p) && p is KitJsonObject parts) return parts;
                app.Log.Write("update: " + path + " has no parts");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException)
            {
                app.Log.Write("update: the parts record cannot be read: " + e.Message);
            }
            return null;
        }

        // The whole body of a small file, within the time limit.
        async Task<byte[]> Body(HttpResponseMessage response, string what)
        {
            using (response)
            {
                var read = response.Content.ReadAsByteArrayAsync();
                if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read) throw new UpdateFailure("network", what + " did not arrive within " + timeoutMs + " ms");
                try { return await read; }
                catch (Exception e) when (e is HttpRequestException || e is IOException) { throw new UpdateFailure("network", e.Message); }
            }
        }

        // The manifest's signature file. A source that answers without it fails the check as verify, not manifest.
        async Task<byte[]> Signature(string url)
        {
            HttpResponseMessage response;
            try { response = await Open(new List<string> { url }, true); }
            catch (UpdateFailure f) when (f.Code == "manifest") { throw new UpdateFailure("verify", "manifest signature: none at " + url + " (" + f.Message + ")"); }
            return await Body(response, "the manifest signature");
        }

        // A copy of a package entry with what a download needs, or null when something is missing.
        static KitJsonObject Entry(KitJsonObject p, string v)
        {
            if (!(p.TryGetValue("file", out var f) && f is string && p.TryGetValue("size", out var s) && s is long size && size > 0
                  && p.TryGetValue("sha256", out var h) && h is string hash && hash.Length == 64 && p.TryGetValue("urls", out var u) && u is List<object>)) return null;
            var found = (KitJsonObject)KitJson.Clone(p);
            found["version"] = v;
            found["sha256"] = hash.ToLowerInvariant();
            return found;
        }

        static bool Is(KitJsonObject o, string key, string value) => o.TryGetValue(key, out var v) && v as string == value;

        // https, and http only to this computer (tests).
        List<string> Urls(List<object> values)
        {
            var urls = new List<string>();
            foreach (var value in values)
                if (Uri.TryCreate(value as string, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)) urls.Add(uri.AbsoluteUri);
                else app.Log.Write("update: address skipped, only https: " + value);
            return urls;
        }

        // Every source at once; the first good answer is used (04 section 2, the ViEW way). The time limit covers the
        // wait for an answer; the body then has the same limit between reads.
        // chosen: told the configured address of the source used.
        async Task<HttpResponseMessage> Open(List<string> urls, bool manifest, Action<string> chosen = null)
        {
            // one token per request: cancelling the others must not touch the body of the one that answered
            var pending = new Dictionary<Task<HttpResponseMessage>, CancellationTokenSource>();
            var addresses = new Dictionary<Task<HttpResponseMessage>, string>();
            foreach (var url in urls)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (manifest) request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                var cts = new CancellationTokenSource(timeoutMs);
                var sent = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                pending[sent] = cts;
                addresses[sent] = url;
            }
            var last = "no address";
            var answered = false;       // a source answered with an HTTP error: the manifest is not there (04 section 4.1)
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending.Keys);
                pending[done].Dispose();
                pending.Remove(done);
                if (done.Status == TaskStatus.RanToCompletion && done.Result.IsSuccessStatusCode)
                {
                    foreach (var other in pending)
                    {
                        other.Value.Cancel();
                        _ = other.Key.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
                    }
                    chosen?.Invoke(addresses[done]);
                    return done.Result;
                }
                last = done.Status == TaskStatus.RanToCompletion ? "HTTP " + (int)done.Result.StatusCode : done.Exception?.GetBaseException().Message ?? "no answer within " + timeoutMs + " ms";
                if (done.Status == TaskStatus.RanToCompletion) { answered = true; done.Result.Dispose(); }
            }
            throw new UpdateFailure(manifest && answered ? "manifest" : "network", last);
        }

        // ---- the files ------------------------------------------------------------------------------------------------
        // before and total: the bytes of the whole set already there and in all, for the progress.
        async Task Fetch(KitJsonObject p, string path, string part, long before, long total)
        {
            var size = (long)p["size"];
            using (var response = await Open(Urls((List<object>)p["urls"]), false))
            using (var sha = SHA256.Create())
            {
                var declared = response.Content.Headers.ContentLength;
                long received = 0;
                Stream body;
                try { body = await response.Content.ReadAsStreamAsync(); }
                catch (Exception e) when (e is HttpRequestException || e is IOException) { throw new UpdateFailure("network", e.Message); }
                using (body)
                using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1 << 16];
                    while (true)
                    {
                        int n;
                        var stalled = false;
                        // a stalled read ends when the response is let go
                        using (var stall = new CancellationTokenSource(timeoutMs))
                        using (stall.Token.Register(() => { stalled = true; response.Dispose(); }))
                        {
                            try { n = await body.ReadAsync(buffer, 0, buffer.Length); }
                            catch (Exception e) when (e is IOException || e is HttpRequestException || e is ObjectDisposedException || e is OperationCanceledException || e is WebException)
                            {
                                throw new UpdateFailure("network", stalled ? "no data for " + timeoutMs + " ms" : e.Message);
                            }
                        }
                        if (stalled) throw new UpdateFailure("network", "no data for " + timeoutMs + " ms");
                        if (n == 0) break;
                        if (received + n > size) throw new UpdateFailure("verify", "more than the " + size + " bytes the manifest says");
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        await file.WriteAsync(buffer, 0, n);
                        received += n;
                        Progress(before + received, total);
                    }
                }
                if (declared.HasValue && received < declared.Value) throw new UpdateFailure("network", "the connection ended after " + received + " of " + declared + " bytes");
                sha.TransformFinalBlock(new byte[0], 0, 0);
                if (received != size || Hex(sha.Hash) != (string)p["sha256"])
                    throw new UpdateFailure("verify", received != size ? received + " bytes, the manifest says " + size : "the sha256 differs from the manifest");
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(part, path);
        }

        void Progress(long received, long size)
        {
            var now = (int)Math.Min(100, received * 100 / Math.Max(1, size));
            if (now == percent) return;     // at most a hundred events (kernel.json event_queue_limit)
            percent = now;
            Set("downloading", version, "");
        }

        // Free bytes where the files go; a place that does not say (a network share) is not held back.
        static long FreeBytes(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException) { return long.MaxValue; }
        }

        // Files left by an earlier version or an interrupted download; keep is the set being fetched.
        bool ClearFolder(ICollection<string> keep)
        {
            var folder = Folder;
            var all = true;
            if (!Directory.Exists(folder)) return all;
            foreach (var file in Directory.GetFiles(folder))
                if (keep == null || !keep.Any(k => string.Equals(file, k, StringComparison.OrdinalIgnoreCase)))
                    try { File.Delete(file); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { all = false; app.Log.Write("update: not deleted: " + file); }
            return all;
        }

        // The installer still runs from this file: Windows keeps a running program's file from being opened exclusively.
        static bool InUse(string path)
        {
            if (!File.Exists(path)) return false;
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // The last segment of a manifest file name in letters, digits, dot, hyphen and underscore; never . or .. (no
        // Path.GetFileName: on .NET Framework it throws on characters a manifest may carry).
        static string SafeName(string file)
        {
            var last = file ?? "";
            var cut = last.LastIndexOfAny(new[] { '/', '\\' });
            if (cut >= 0) last = last.Substring(cut + 1);
            var name = new StringBuilder();
            foreach (var ch in last) if (char.IsLetterOrDigit(ch) && ch < 128 || ch == '.' || ch == '-' || ch == '_') name.Append(ch);
            var safe = name.ToString().Trim('.');
            return safe.Length == 0 ? "setup.exe" : safe;
        }

        static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path)) return Hex(sha.ComputeHash(file));
        }

        static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }

        // ---- versions: three numbers, compared as numbers (04 section 1.1) ----------------------------------------------
        static long[] Parse(string v)
        {
            var parts = (v ?? "").Split('.');
            if (parts.Length < 3) return null;
            var n = new long[3];
            for (int i = 0; i < 3; i++) if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return null;
            return n;
        }

        static int Compare(string a, string b)
        {
            var x = Parse(a) ?? new long[3];
            var y = Parse(b) ?? new long[3];
            for (int i = 0; i < 3; i++) if (x[i] != y[i]) return x[i].CompareTo(y[i]);
            return 0;
        }

        // ---- update.state ---------------------------------------------------------------------------------------------
        void Fail(UpdateFailure f, string target)
        {
            app.Log.Write("update: " + f.Code + ": " + f.Message);
            Set("failed", target, f.Code);
        }

        void Set(string newState, string newVersion, string newCode)
        {
            if (newState != "downloading") percent = -1;
            state = newState;
            version = newVersion;
            code = newCode;
            Emit();
        }

        // The current state again, for a page that replaced an earlier one; nothing while idle.
        internal void EmitState()
        {
            if (state != "idle") Emit();
        }

        void Emit()
        {
            app.Bridge.Emit("update.state", new KitJsonObject
            {
                ["state"] = state, ["version"] = version, ["progress"] = state == "downloading" ? Math.Max(0, percent) / 100.0 : state == "ready" ? 1.0 : 0.0, ["code"] = code,
            });
        }

        sealed class UpdateFailure : Exception
        {
            public readonly string Code;
            public UpdateFailure(string code, string detail) : base(detail) { Code = code; }
        }
    }
}
