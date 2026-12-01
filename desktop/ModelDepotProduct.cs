using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using AppBase.Kit;
using Microsoft.Web.WebView2.Core;

namespace ModelDepot
{
    // Model Depot on the app-base kernel. The kernel keeps the window (the page draws its top bar and window buttons),
    // the browser, the remembered place, the icon in the notification area and closing into it. This class starts the
    // background program (scripts\start.ps1, as Start.cmd does) with the loading screen meanwhile, opens its page, draws
    // the icon's menu and the exit question in the page's style (Look.cs), and stops the program on Exit.
    //
    // Folders: the kernel's root is the program folder (config\, strings\, run.py). The window's own files are in the
    // kernel's data folder; Model Depot's data folder is the one depot\paths.py finds.
    sealed class ModelDepotProduct : KitProduct
    {
        [STAThread]
        static int Main(string[] args) => KitHost.Run(args, new ModelDepotProduct());

        // The loading screen's words (desktop\loader-src); each is the string "loader.<word>".
        static readonly string[] LoaderWords =
        {
            "app_starting", "loader_long", "app_failed", "app_retry", "app_logs", "loader_base_model", "loader_architecture",
            "win_window", "win_min", "win_max", "win_restore", "win_close",
        };

        const int RecheckSeconds = 10;      // a window brought forward asks whether the program still runs, at most this often

        KitContext ctx;
        string dataDir;                 // MODEL_DEPOT_DATA, else the setup's choice, else data\ in the program folder
        readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        string appUrl = "";             // the running program's address, ending in "/"
        bool starting;                  // a start is under way
        bool pageReady;                 // the program's own page is showing
        bool loaderShown;               // the loading screen (desktop\loader.html) is the page in the window
        bool stopProgram;               // the user chose Exit: the background program stops with the window
        DateTime lastCheck;
        TaskCompletionSource<bool> loaderLoaded, handed;

        // The kernel's root: the first folder from the program's own upwards that holds config\defaults.json.
        public override string ResolveRoot(string exeDir)
        {
            for (var d = new DirectoryInfo(exeDir); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "config", "defaults.json"))) return d.FullName;
            return exeDir;
        }

        public override void Configure(KitBuilder builder)
        {
            builder.Handle("loader.setFamilies", call =>
            {
                SaveFamilies(call.Param("families"));
                return new KitJsonObject();
            });
        }

        public override async Task OnStartedAsync(KitContext c)
        {
            ctx = c;
            dataDir = FindDataDir(c.Root);
            CarryOverRecords();
            FollowLanguage();
            FollowBackdrop();
            c.Web.NavigationCompleted += OnNavigationCompleted;
            c.Window.Activated += (s, e) => OnBroughtForward();
            await StartAsync();
        }

        // ---- starting ----------------------------------------------------------------------------------------------
        async Task StartAsync()
        {
            if (starting) return;
            starting = true;
            pageReady = false;
            // a program already running answers at once: its page straight away; else the loading screen while it starts
            var asking = RunningUrl();
            var url = await Task.WhenAny(asking, Task.Delay(250)) == asking ? asking.Result : null;
            bool loader = false;
            if (url == null)
            {
                loader = ShowLoader();
                if (!loader) ShowNote(T("loader.app_starting"));
                url = await asking;
                if (url == null && await LaunchProgram()) url = await RunningUrl();
            }
            starting = false;
            if (url == null) { await ShowFailure(); return; }
            appUrl = url;
            if (loader) await HandOver();
            ctx.Navigate(appUrl);
        }

        // The window brought forward (the notification-area icon, a second start, the taskbar): the program may have
        // stopped meanwhile (Stop.cmd, a crash), and is started again.
        void OnBroughtForward()
        {
            if (starting || !pageReady || (DateTime.UtcNow - lastCheck).TotalSeconds < RecheckSeconds) return;
            lastCheck = DateTime.UtcNow;
            _ = CheckProgram();
        }

        async Task CheckProgram()
        {
            if (await RunningUrl() == null) await StartAsync();
        }

        bool IsApp(string uri) => appUrl.Length > 0 && (uri ?? "").StartsWith(appUrl, StringComparison.OrdinalIgnoreCase);

        void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!IsApp(ctx.Web.Source)) { if (loaderShown) loaderLoaded?.TrySetResult(true); return; }
            loaderShown = false;
            if (e.IsSuccess) pageReady = true;
        }

        public override bool OnNavigationFailed(KitContext c, string uri, string status)
        {
            if (!IsApp(uri)) return false;
            c.Log.Write("the program's page did not load: " + status);
            _ = ShowFailure();
            return true;
        }

        // The address of the running program, from the file it writes when it starts, if Model Depot answers there.
        async Task<string> RunningUrl()
        {
            var info = ReadObject(Path.Combine(dataDir, "server.json"));
            if (info == null || !info.TryGetValue("port", out var port) || !(port is long || port is double)) return null;
            var host = info.TryGetValue("host", out var h) ? h as string : null;
            if (string.IsNullOrEmpty(host) || host == "0.0.0.0" || host == "::") host = "127.0.0.1";
            if (host.Contains(":")) host = "[" + host + "]";
            var url = "http://" + host + ":" + Convert.ToInt64(port, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + "/";
            try
            {
                using (var r = await http.GetAsync(url + "api/v1/status"))
                {
                    if (!r.IsSuccessStatusCode) return null;
                    var status = KitJson.Parse(await r.Content.ReadAsStringAsync()) as KitJsonObject;
                    return status != null && status.TryGetValue("app", out var app) && app as string == "Model Depot" ? url : null;
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is FormatException) { return null; }
        }

        // The same start as Start.cmd, minus the browser: scripts\start.ps1 finds a Python, starts the program hidden
        // and waits until it answers. On a computer where nothing is prepared yet it asks before downloading anything.
        // It is waited for as long as the advanced setting desktop.start_wait says (without the shipped settings, a
        // broken installation, until it ends).
        async Task<bool> LaunchProgram()
        {
            var script = Path.Combine(ctx.Root, "scripts", "start.ps1");
            if (!File.Exists(script)) return false;
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" -Quiet")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ctx.Root,
            };
            var wait = AdvancedDesktop("start_wait");
            int ms = wait.HasValue ? (int)Math.Min(int.MaxValue, wait.Value * 1000) : -1;
            try
            {
                using (var p = Process.Start(psi))
                    await Task.Run(() => p.WaitForExit(ms));
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
            {
                ctx.Log.Write("start script: " + e.Message);
                return false;
            }
            return true;
        }

        // ---- the loading screen ------------------------------------------------------------------------------------
        // desktop\loader.html (made by desktop\loader-src\make.py): the library's index of base models with its red
        // marker walking down it, until the program answers; then it hands over to the page's first paint. It is given
        // its words and the base models the library showed last time (the page sends them, loader.setFamilies).
        bool ShowLoader()
        {
            string html;
            try { html = File.ReadAllText(Path.Combine(ctx.Root, "desktop", "loader.html"), Encoding.UTF8); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
            var words = new KitJsonObject { ["lang"] = Lang };
            foreach (var word in LoaderWords) words[word] = T("loader." + word);
            var families = ReadFamilies();
            var given = "<script>window.LOADER_WORDS=" + ScriptJson(words) + ";window.LOADER_FAMILIES=" +
                (families.Count > 0 ? ScriptJson(families) : "null") + ";</script>";
            int at = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            html = at < 0 ? given + html : html.Insert(at + "<head>".Length, given);
            loaderShown = true;
            loaderLoaded = new TaskCompletionSource<bool>();
            ctx.ShowHtml(html, OnHostPageMessage);
            return true;
        }

        // The loading screen has loaded (a call made before would reach the page it replaces), or it never will.
        async Task<bool> LoaderUp()
        {
            var wait = loaderLoaded;
            return loaderShown && wait != null && await Task.WhenAny(wait.Task, Task.Delay(4000)) == wait.Task;
        }

        // Play the hand-over and wait for its last frame (the page posts "handed"; never more than 1.5 s).
        async Task HandOver()
        {
            if (!await LoaderUp()) return;
            handed = new TaskCompletionSource<bool>();
            try { await ctx.ExecuteScriptAsync("window.LOADER && LOADER.ready()"); }
            catch (Exception e) when (e is InvalidOperationException || e is System.Runtime.InteropServices.COMException) { return; }
            await Task.WhenAny(handed.Task, Task.Delay(1500));
        }

        // The loading screen and the note below post handed, min, max, close, retry and logs.
        void OnHostPageMessage(string json)
        {
            string cmd = null;
            try
            {
                if (KitJson.Parse(json) is KitJsonObject message && message.TryGetValue("cmd", out var v)) cmd = v as string;
            }
            catch (FormatException) { return; }
            var w = ctx.Window;
            switch (cmd)
            {
                case "handed": handed?.TrySetResult(true); break;
                case "min": w.WindowState = FormWindowState.Minimized; break;
                case "max": w.WindowState = w.WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; break;
                case "close": w.Close(); break;     // into the notification area, as the page's close button
                case "retry": _ = StartAsync(); break;
                case "logs": OpenFolder(Path.Combine(dataDir, "logs")); break;
            }
        }

        string FamiliesPath => Path.Combine(ctx.DataDir, "loader-families.json");

        // [[code, name, architecture], ...]: only a short list of short strings is kept, the page's answer and nothing else.
        static List<object> CleanFamilies(object value)
        {
            var kept = new List<object>();
            if (!(value is List<object> rows)) return kept;
            foreach (var row in rows.Take(30))
            {
                if (!(row is List<object> cells) || cells.Count < 2) continue;
                var texts = cells.Take(3).Select(c => c as string ?? "").ToList();
                if (texts[0].Length == 0 || texts.Any(x => x.Length > 40)) continue;
                kept.Add(texts.Cast<object>().ToList());
            }
            return kept;
        }

        List<object> ReadFamilies()
        {
            try { return File.Exists(FamiliesPath) ? CleanFamilies(KitJson.Parse(KitJson.ReadFileText(FamiliesPath))) : new List<object>(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException) { return new List<object>(); }
        }

        void SaveFamilies(object value)
        {
            var families = CleanFamilies(value);
            if (families.Count == 0) return;
            try
            {
                var tmp = FamiliesPath + ".tmp";
                File.WriteAllText(tmp, KitJson.Write(families), new UTF8Encoding(false));
                if (File.Exists(FamiliesPath)) File.Delete(FamiliesPath);
                File.Move(tmp, FamiliesPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { ctx.Log.Write("loader families: " + e.Message); }
        }

        // JSON a script element can hold: < > & and the two line separators written as escapes (they occur only in strings).
        static string ScriptJson(object value) =>
            KitJson.Write(value).Replace("<", "\\u003c").Replace(">", "\\u003e").Replace("&", "\\u0026").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");

        // ---- the page shown before the program answers -------------------------------------------------------------
        // Without desktop\loader.html (a damaged installation): a note in the program's own look, with the window buttons.
        void ShowNote(string message, string extra = "")
        {
            loaderShown = false;
            var glyphs =
                "<button onclick=\"post('min')\" aria-label='" + Html(T("loader.win_min")) + "'><svg viewBox='0 0 20 20'><path d='M4 10.5h12' stroke='currentColor' stroke-width='1.6'/></svg></button>" +
                "<button onclick=\"post('max')\" aria-label='" + Html(T("loader.win_max")) + "'><svg viewBox='0 0 20 20'><path d='M4.75 4.75h10.5v10.5H4.75z' fill='none' stroke='currentColor' stroke-width='1.6'/></svg></button>" +
                "<button onclick=\"post('close')\" aria-label='" + Html(T("loader.win_close")) + "'><svg viewBox='0 0 20 20'><path d='M5 5l10 10M15 5L5 15' stroke='currentColor' stroke-width='1.8' stroke-linecap='square'/></svg></button>";
            var css = FontFace() +
                "html,body{margin:0;height:100%;background:#f3f3f2;color:#585b5e;font:14px/1.5 'Segoe UI','Microsoft YaHei UI','Microsoft YaHei',sans-serif;" +
                "-webkit-app-region:drag;app-region:drag;user-select:none;overflow:hidden}" +
                ".box{height:100%;display:grid;place-content:center;justify-items:center;gap:20px;text-align:center}" +
                ".mark{font:900 46px/0.86 Chivo,'Segoe UI Black','Segoe UI',sans-serif;letter-spacing:.01em;color:#161718;white-space:nowrap}" +
                ".mark i{font-style:normal;color:#e60000}" +
                ".win{position:fixed;top:0;right:0;display:flex;-webkit-app-region:no-drag;app-region:no-drag}" +
                ".win button{display:grid;place-items:center;width:46px;height:40px;padding:0;border:0;background:none;color:#393b3d;cursor:pointer}" +
                ".win button:hover{background:#161718;color:#fff}.win svg{width:14px;height:14px}" +
                "pre{max-width:80vw;max-height:40vh;overflow:auto;margin:0;padding:10px 12px;white-space:pre-wrap;text-align:left;color:#393b3d;" +
                "background:#f9f9f8;border:1px solid #c5c7c8;font:12px/1.5 Consolas,monospace;-webkit-app-region:no-drag;app-region:no-drag;user-select:text}" +
                ".act{display:flex;gap:10px;-webkit-app-region:no-drag;app-region:no-drag}" +
                ".act button{min-height:40px;padding:0 18px;border:1.5px solid #161718;background:transparent;color:#161718;" +
                "font:600 14px 'Segoe UI','Microsoft YaHei UI',sans-serif;cursor:pointer}" +
                ".act button:hover,.act button.solid{background:#161718;color:#fff}.act button.solid:hover{background:#2b2e31}";
            var html = "<!doctype html><html><head><meta charset='utf-8'><style>" + css + "</style></head><body>" +
                "<div class='win'>" + glyphs + "</div>" +
                "<div class='box'><div class='mark'>MODEL DEP<i>O</i>T</div><div>" + Html(message) + "</div>" + extra + "</div>" +
                "<script>function post(c){chrome.webview.postMessage({cmd:c})}</script></body></html>";
            ctx.ShowHtml(html, OnHostPageMessage);
        }

        async Task ShowFailure()
        {
            pageReady = false;
            var tail = "";
            foreach (var name in new[] { "stderr.log", "start.log" })
            {
                var path = Path.Combine(dataDir, "logs", name);
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 0)
                        tail += string.Join("\n", File.ReadAllLines(path, Encoding.UTF8).Reverse().Take(12).Reverse()) + "\n";
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { /* the log is locked or gone */ }
            }
            // on the loading screen: its motion stops on a calm frame above the same note and buttons
            if (await LoaderUp())
            {
                var extra = (tail.Length > 0 ? "<pre>" + Html(tail.Trim()) + "</pre>" : "") +
                    "<div class=\"act\"><button type=\"button\" class=\"solid\" data-cmd=\"retry\">" + Html(T("loader.app_retry")) + "</button>" +
                    "<button type=\"button\" data-cmd=\"logs\">" + Html(T("loader.app_logs")) + "</button></div>";
                try
                {
                    await ctx.ExecuteScriptAsync("LOADER.fail(" + ScriptJson(T("loader.app_failed")) + "," + ScriptJson(extra) + ")");
                    return;
                }
                catch (Exception e) when (e is InvalidOperationException || e is System.Runtime.InteropServices.COMException) { /* the plain note below */ }
            }
            ShowNote(T("loader.app_failed"),
                (tail.Length > 0 ? "<pre>" + Html(tail.Trim()) + "</pre>" : "") +
                "<div class='act'><button class='solid' onclick=\"post('retry')\">" + Html(T("loader.app_retry")) + "</button>" +
                "<button onclick=\"post('logs')\">" + Html(T("loader.app_logs")) + "</button></div>");
        }

        // The wordmark's typeface, from the program's own font files, so the note shows the real name.
        string FontFace()
        {
            try
            {
                var font = Path.Combine(ctx.Root, "web", "fonts", "Chivo-latin.woff2");
                return "@font-face{font-family:Chivo;src:url(data:font/woff2;base64," + Convert.ToBase64String(File.ReadAllBytes(font)) +
                       ") format('woff2');font-weight:100 900}";
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return ""; }
        }

        // ---- the notification area and exit -----------------------------------------------------------------------
        // The icon's menu in the page's style, made when it opens, in the language chosen at that moment and at the
        // scale of the screen it opens on.
        public override bool ShowTrayMenu(KitContext c, Point at)
        {
            FollowLanguage();
            new DepotMenu(new[] { T("tray.open"), T("tray.exit") }, new Action[] { c.ShowWindow, Exit }, Look.DpiAtCursor(), Palette.Of(c.State)).Open();
            return true;
        }

        void Exit()
        {
            if (!DepotDialog.Ask(ctx.Window, T("exit.title"), T("exit.body"), T("exit.ok"), T("common.cancel"), Palette.Of(ctx.State))) return;
            stopProgram = true;
            ctx.Quit();
        }

        // Exit stops the background program; it finishes what it is writing and ends on its own. The other ways out
        // (--quit before the exe is replaced, Windows shutting down) leave it running, as Stop.cmd and the setup expect.
        public override async Task OnExitAsync(KitContext c)
        {
            if (!stopProgram) return;
            var url = appUrl.Length > 0 ? appUrl : await RunningUrl();
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                using (var body = new StringContent("{}", Encoding.UTF8, "application/json"))
                using (await http.PostAsync(url + "api/admin/shutdown", body)) { }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException) { /* not running */ }
        }

        // ---- language ----------------------------------------------------------------------------------------------
        // The window's words follow the language chosen in Model Depot (the data folder's config.json; the page also
        // tells the window when it changes), else the language of Windows.
        void FollowLanguage()
        {
            var chosen = ReadObject(Path.Combine(dataDir, "config.json"));
            var lang = chosen != null && chosen.TryGetValue("language", out var v) ? v as string : null;
            var want = lang == "zh" ? "zh-CN" : lang == "en" ? "en" : "system";
            if (ctx.Settings.Get("general.language") as string == want) return;
            try { ctx.SetSettings(new KitJsonObject { ["general.language"] = want }); }
            catch (KitError e) { ctx.Log.Write("language: " + e.Message); }
        }

        // The material behind the window as chosen in Model Depot's settings (config.json appearance.backdrop), set
        // before the page shows, so that the window does not open with one and change to another; else the factory one.
        void FollowBackdrop()
        {
            var chosen = ReadObject(Path.Combine(dataDir, "config.json"));
            var look = chosen != null && chosen.TryGetValue("appearance", out var a) ? a as KitJsonObject : null;
            var kind = look != null && look.TryGetValue("backdrop", out var b) ? b as string : null;
            if (kind != "none" && kind != "mica" && kind != "acrylic") return;
            try { ctx.SetWindowBackdrop(kind); }
            catch (KitError e) { ctx.Log.Write("backdrop: " + e.Message); }
        }

        string Lang => ctx.Strings.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";

        string T(string key) => ctx.Strings.T(key);

        // ---- earlier versions' records -----------------------------------------------------------------------------
        // The window's folder is the one earlier versions used. Their mark that the hint about the notification area was
        // shown is carried into the kernel's record; their remembered place is not (the kernel reads its own before the
        // product starts), so the window opens once at its first-start place.
        void CarryOverRecords()
        {
            if (ctx.State.ContainsKey("tray_hint") || !File.Exists(Path.Combine(ctx.DataDir, "tray-hint.txt"))) return;
            ctx.State["tray_hint"] = true;
            ctx.SaveState();
        }

        // ---- where things are --------------------------------------------------------------------------------------
        // MODEL_DEPOT_DATA, else the folder the Windows setup chose (install.json beside run.py), else data\: the order
        // depot\paths.py and scripts\common.ps1 find it in.
        static string FindDataDir(string root)
        {
            var env = Environment.GetEnvironmentVariable("MODEL_DEPOT_DATA");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            var info = ReadObject(Path.Combine(root, "install.json"));
            if (info != null && info.TryGetValue("data_dir", out var d) && d is string dir && dir.Length > 0) return dir;
            return Path.Combine(root, "data");
        }

        static KitJsonObject ReadObject(string path)
        {
            try { return File.Exists(path) ? KitJson.Parse(KitJson.ReadFileText(path)) as KitJsonObject : null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException) { return null; }
        }

        // A number of the group "desktop" of depot\advanced.json: the shipped value, or this computer's in config.json
        // under "advanced" when it lies within the shipped bounds, as depot\advanced.py takes it. Null when the shipped
        // file cannot be read.
        double? AdvancedDesktop(string key)
        {
            var shipped = ReadObject(Path.Combine(ctx.Root, "depot", "advanced.json"));
            if (!(shipped != null && shipped.TryGetValue("desktop", out var g) && g is KitJsonObject group &&
                  group.TryGetValue(key, out var e) && e is KitJsonObject entry && entry.TryGetValue("value", out var v) && Number(v, out var value)))
                return null;
            var mine = ReadObject(Path.Combine(dataDir, "config.json"));
            if (mine != null && mine.TryGetValue("advanced", out var a) && a is KitJsonObject groups &&
                groups.TryGetValue("desktop", out var dg) && dg is KitJsonObject own && own.TryGetValue(key, out var o) && Number(o, out var n) &&
                (!entry.TryGetValue("min", out var min) || !Number(min, out var low) || n >= low) &&
                (!entry.TryGetValue("max", out var max) || !Number(max, out var high) || n <= high))
                value = n;
            return value;
        }

        static bool Number(object v, out double n)
        {
            n = 0;
            if (v is long l) { n = l; return true; }
            if (v is double d) { n = d; return true; }
            return false;
        }

        void OpenFolder(string path)
        {
            try { Directory.CreateDirectory(path); Process.Start("explorer.exe", "\"" + path + "\""); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.ComponentModel.Win32Exception) { ctx.Log.Write("open folder: " + e.Message); }
        }

        static string Html(string s) => WebUtility.HtmlEncode(s ?? "");
    }
}
