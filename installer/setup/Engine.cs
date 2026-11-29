// What the setup does, behind its page.
//
// The package folder:
//   Model Depot Setup.exe
//   setup\manifest.json     the parts, written by installer\build.py: [{name, file, target, bytes, files}]
//   setup\*.7z              one 7-Zip archive per part
//   setup\7za.exe           7-Zip's standalone program, to unpack them
//   setup\ui\               the setup's page
//   Model Inbox\            model files to sort into the library once Model Depot runs (the manifest's
//                           product.inbox_folder; "models" before 0.6.2)
//
// Installed (docs\安装包对接说明.md): <install>\app, python, llm\llama.cpp, data, Model Inbox, uninstall. The package
// carries no ComfyUI: Model Depot works with one already on the computer (the "ComfyUI Model Depot works with" section),
// of which nothing changes but the workflows added in a "Model Depot" folder of its workflow list; its models folder is
// the model library. An installation an earlier package gave a ComfyUI of its own (<install>\ComfyUI) keeps it as it is.
// The places are kept in <install>\app\install.json and under HKCU\Software\Model Depot; Windows's list of programs
// finds the uninstaller under HKCU\...\Uninstall\ModelDepot. Everything is for the user who runs the setup: no
// administrator rights.
//
// install.json also holds the installed-parts record the window reads for updates in parts (its config's
// shell.update.parts_file; app-base 04 section 6): "parts": {part: part_version, ...}. An update in parts runs this exe
// from the window's updates folder with the parts the window downloaded and update.json, their list (InstallParts).
//
// The exe carries what it needs without the package beside it: the manifest, 7-Zip's standalone program and the page
// (resources manifest.json, 7za.exe and ui.zip, put in by installer\compile.py); files beside it come first.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ModelDepotSetup
{
    sealed class Engine
    {
        // For checks, a test installation that leaves this computer's own one alone: its registration under another key
        // of HKCU (MODEL_DEPOT_SETUP_REGISTRY), its shortcuts in another folder (MODEL_DEPOT_SETUP_SHELL), and the
        // arguments Model Depot is opened and asked to quit with (MODEL_DEPOT_SETUP_OPEN_ARGS: --offscreen --data <folder>).
        static readonly string TestRegistry = Environment.GetEnvironmentVariable("MODEL_DEPOT_SETUP_REGISTRY");
        static readonly string TestShell = Environment.GetEnvironmentVariable("MODEL_DEPOT_SETUP_SHELL");
        static string AppArgs => (Environment.GetEnvironmentVariable("MODEL_DEPOT_SETUP_OPEN_ARGS") ?? "").Trim();
        static string RegKey => string.IsNullOrEmpty(TestRegistry) ? @"Software\Model Depot" : TestRegistry + @"\App";
        static string UninstallKey => string.IsNullOrEmpty(TestRegistry) ? @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ModelDepot" : TestRegistry + @"\Uninstall";
        static string DesktopFolder => string.IsNullOrEmpty(TestShell) ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Path.Combine(TestShell, "Desktop");
        // How long the setup waits for the programs of an installation to end once asked to (the window's own --quit waits
        // up to its shell.quit_wait_ms first).
        const int StopWaitMs = 60000;
        const int StopAgainMs = 5000;   // and asks the back end to stop again this often while it still runs
        const int QuietMs = 5000;       // nothing of the installation running for this long: it has ended
        // what removing the program leaves: the user's models, pictures, inputs and saved workflows (and, in
        // custom_nodes, the custom nodes other programs or the user put there: only the setup's own are removed)
        static readonly string[] ComfyKept = { "models", "user", "output", "input", "custom_nodes" };
        // The custom nodes that 0.6.0 and 0.6.1 shipped, for an installation that did not note its own.
        static readonly string[] OldOwnNodes = { "ComfyUI-Crystools", "ComfyUI-Impact-Pack", "ComfyUI-Impact-Subpack", "ComfyUI-KJNodes",
            "ComfyUI-Krea2-Ostris-Edit", "ComfyUI-PixAI-Tagger", "comfyui_controlnet_aux", "ComfyUI_essentials", "ComfyUI_UltimateSDUpscale",
            "rgthree-comfy", "seedvr2_videoupscaler", "was-node-suite-comfyui" };
        // The folder for model files to sort that installations before 0.6.2 had, beside the package and in the
        // installation.
        const string OldInboxName = "models";
        // The installation's layout under the folder chosen (docs\安装包对接说明.md): where the bundled ComfyUI's model
        // library and the data folder go unless the user puts them elsewhere. The page is told it too.
        static readonly string LibraryUnderInstall = Path.Combine("ComfyUI", "ComfyUI", "models");
        const string DataUnderInstall = "data";

        readonly string exeDir;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 << 20 };
        Dictionary<string, object> manifest;

        public Engine(string exeDir, string scratch)
        {
            this.exeDir = exeDir;
            this.scratch = scratch;
        }

        readonly string scratch;        // where the resources the exe carries are unpacked (a temporary folder)

        // A line for the setup's log (Program.cs); nothing by default.
        public Action<string> Log = _ => { };

        string Payload => Path.Combine(exeDir, "setup");

        static Stream Resource(string name) => typeof(Engine).Assembly.GetManifestResourceStream(name);

        // A resource the exe carries, as a file in the scratch folder.
        string Unpacked(string name)
        {
            var path = Path.Combine(scratch, name);
            if (File.Exists(path)) return path;
            using (var res = Resource(name))
            {
                if (res == null) throw new SetupProblem("no_payload", name);
                Directory.CreateDirectory(scratch);
                using (var file = File.Create(path)) res.CopyTo(file);
            }
            return path;
        }

        // 7-Zip's standalone program: the package's, else the one the exe carries.
        string SevenZip
        {
            get
            {
                var beside = Path.Combine(Payload, "7za.exe");
                return File.Exists(beside) ? beside : Unpacked("7za.exe");
            }
        }

        public string UiFolder
        {
            get
            {
                foreach (var dir in new[] { Path.Combine(exeDir, "setup", "ui"), Path.Combine(exeDir, "ui") })
                    if (File.Exists(Path.Combine(dir, "index.html"))) return dir;
                var carried = Path.Combine(scratch, "ui");
                if (File.Exists(Path.Combine(carried, "index.html"))) return carried;
                using (var res = Resource("ui.zip"))
                {
                    if (res == null) return null;
                    using (var zip = new System.IO.Compression.ZipArchive(res, System.IO.Compression.ZipArchiveMode.Read))
                        foreach (var entry in zip.Entries)
                        {
                            if (entry.Name.Length == 0) continue;
                            var to = Path.GetFullPath(Path.Combine(carried, entry.FullName));
                            if (!to.StartsWith(Path.GetFullPath(carried) + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(to));
                            using (var from = entry.Open())
                            using (var file = File.Create(to)) from.CopyTo(file);
                        }
                }
                return File.Exists(Path.Combine(carried, "index.html")) ? carried : null;
            }
        }

        static string Lang => CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";

        // The package's manifest beside the exe, else the one the exe carries (the same, put in when the package was built).
        Dictionary<string, object> Manifest
        {
            get
            {
                if (manifest == null)
                {
                    var path = Path.Combine(Payload, "manifest.json");
                    string text;
                    if (File.Exists(path)) text = File.ReadAllText(path, Encoding.UTF8);
                    else
                        using (var res = Resource("manifest.json"))
                        {
                            if (res == null) throw new SetupProblem("no_payload", path);
                            using (var reader = new StreamReader(res, Encoding.UTF8)) text = reader.ReadToEnd();
                        }
                    manifest = json.Deserialize<Dictionary<string, object>>(text);
                }
                return manifest;
            }
        }

        public string Version => (string)Manifest["version"];

        List<Dictionary<string, object>> Parts => ((System.Collections.ArrayList)Manifest["parts"]).Cast<Dictionary<string, object>>().ToList();

        static long Long(object v) => Convert.ToInt64(v, CultureInfo.InvariantCulture);

        long BytesOf(Func<string, bool> which) => Parts.Where(p => which((string)p["target"])).Sum(p => Long(p["bytes"]));

        // The product's own values, written by installer\build.py from installer\build.json: folder names, the oldest
        // driver, a portable ComfyUI's launchers, what a model file is. The page is given them too.
        Dictionary<string, object> Product => Manifest.TryGetValue("product", out var v) && v is Dictionary<string, object> d
            ? d : throw new SetupProblem("no_payload", "manifest.json: product");

        string ProductText(string key) => Product.TryGetValue(key, out var v) && v is string s && s.Length > 0
            ? s : throw new SetupProblem("no_payload", "manifest.json: product." + key);

        List<string> ProductList(string key) => Product.TryGetValue(key, out var v) && v is System.Collections.ArrayList list
            ? list.Cast<object>().Select(o => o.ToString()).ToList() : throw new SetupProblem("no_payload", "manifest.json: product." + key);

        string AppFolder => ProductText("app_folder");              // the installation's own folder, under the place chosen
        string InboxName => ProductText("inbox_folder");            // the folder for model files to sort
        string WorkflowFolder => ProductText("workflow_folder");
        string Publisher => ProductText("publisher");               // the publisher Windows lists for the installed program    // an existing ComfyUI gets the workflows in a folder of their own
        List<string> Launchers => ProductList("launchers");         // a portable ComfyUI's launch scripts, the usual first
        int MinDriver => Convert.ToInt32(Product["min_driver"], CultureInfo.InvariantCulture);
        HashSet<string> ModelExtensions => new HashSet<string>(ProductList("model_extensions"), StringComparer.OrdinalIgnoreCase);

        // ---- what the page shows first ---------------------------------------------------------------------------------
        public object Info()
        {
            var parts = Parts.Select(p => new Dictionary<string, object> { { "name", p["name"] }, { "bytes", p["bytes"] } }).ToList();
            var existing = Existing();
            var defaults = existing ?? Defaults(BestDrive());
            var packageInbox = new[] { Path.Combine(exeDir, InboxName), Path.Combine(exeDir, OldInboxName) }.FirstOrDefault(Directory.Exists) ?? Path.Combine(exeDir, InboxName);
            return new Dictionary<string, object>
            {
                { "mode", "install" }, { "lang", Lang }, { "version", Manifest["version"] }, { "comfyui", Manifest["comfyui"] },
                { "parts", parts }, { "bytes", BytesOf(t => true) }, { "defaults", defaults }, { "gpu", Graphics(MinDriver) },
                { "inbox", Inbox(packageInbox, ModelExtensions) },
                { "upgrade", existing != null },
                { "comfy", new Dictionary<string, object> { { "found", FindComfy(existing) } } },
                { "product", Product },
                { "layout", new Dictionary<string, object> { { "library", LibraryUnderInstall }, { "data", DataUnderInstall } } },
            };
        }

        static Dictionary<string, object> Defaults(string install) => new Dictionary<string, object>
        {
            { "install", install }, { "library", Path.Combine(install, LibraryUnderInstall) }, { "data", Path.Combine(install, DataUnderInstall) },
        };

        // The fixed drive with the most room: the models want it.
        string BestDrive()
        {
            var best = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault();
            return Path.Combine(best?.RootDirectory.FullName ?? @"C:\", AppFolder);
        }

        // An installation already on this computer: installing again goes to the same places (its data is kept).
        Dictionary<string, object> Existing()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RegKey))
            {
                var install = key?.GetValue("InstallDir") as string;
                if (string.IsNullOrEmpty(install) || !Directory.Exists(install)) return null;
                return new Dictionary<string, object>
                {
                    { "install", install },
                    { "library", key.GetValue("LibraryDir") as string ?? Path.Combine(install, LibraryUnderInstall) },
                    { "data", key.GetValue("DataDir") as string ?? Path.Combine(install, DataUnderInstall) },
                    { "comfy", key.GetValue("ComfyUIDir") as string ?? Path.Combine(install, "ComfyUI") },
                };
            }
        }

        static string Norm(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd('\\'); }
            catch { return path ?? ""; }
        }

        // ---- the ComfyUI Model Depot works with --------------------------------------------------------------------------
        // The package carries no ComfyUI: Model Depot works with one on the computer, in any of its forms (Model Depot
        // itself reads them all, depot\comfy.py):
        //   portable  <root>\ComfyUI\folder_paths.py beside <root>\python_embeded\python.exe, the portable package
        //   launcher  <root>\ComfyUI\folder_paths.py, a build the Comfy Desktop launcher lists (a Standalone one: its
        //             Python in ComfyUI\.venv); it reads the launcher's shared models folders
        //   manual    <root>\folder_paths.py, ComfyUI installed by hand from its repository (a git clone)
        //   desktop   <root>\models, custom_nodes and user, the base folder of the earlier ComfyUI Desktop app (its
        //             config.json's basePath; the program elsewhere), which the launcher lists as a Legacy Desktop build
        // Root is what the setup records (install.json's comfyui_dir) and shows; App the folder of folder_paths.py (null
        // when not known); Home the folder of custom_nodes and user, where the workflows go; Models where it reads models.
        // Where the desktop apps keep their settings is the manifest's product.comfyui_places (installer\build.json).
        sealed class ComfyPlace
        {
            public string Kind, Root, App, Home, Models;
        }

        // A place of product.comfyui_places: environment variables and {documents} expanded; null when not named.
        string Place(string key)
        {
            if (!(Product.TryGetValue("comfyui_places", out var p) && p is Dictionary<string, object> places
                  && places.TryGetValue(key, out var v) && v is string s && s.Length > 0)) return null;
            try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(s.Replace("{documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)))); }
            catch { return null; }
        }

        object ReadJson(string path)
        {
            try { return string.IsNullOrEmpty(path) || !File.Exists(path) ? null : json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)); }
            catch { return null; }
        }

        static IEnumerable<object> Items(object v) => v is object[] a ? a : v is System.Collections.ArrayList l ? l.Cast<object>() : Enumerable.Empty<object>();

        // A build the Comfy Desktop launcher lists (its installations.json; Comfy-Org/Comfy-Desktop src/main/installations.ts):
        // Root its installPath; Base the old base folder of a build adopted from the ComfyUI Desktop app, whose user and
        // custom_nodes folders it keeps using (launched with --base-directory and --user-directory there); Shared
        // whether it reads the launcher's shared models folders (useSharedModels, true unless false).
        sealed class LauncherBuild
        {
            public string Root, Base;
            public bool Shared;
        }

        List<LauncherBuild> launcherBuilds;     // read once
        List<LauncherBuild> LauncherBuilds()
        {
            if (launcherBuilds != null) return launcherBuilds;
            launcherBuilds = new List<LauncherBuild>();
            foreach (var item in Items(ReadJson(Place("launcher_installs"))))
                if (item is Dictionary<string, object> e && e.TryGetValue("installPath", out var p) && p is string s && s.Length > 0)
                    launcherBuilds.Add(new LauncherBuild
                    {
                        Root = Norm(s),
                        Base = e.TryGetValue("adopted", out var a) && a is bool adopted && adopted && e.TryGetValue("adoptedBaseDir", out var b) && b is string bs && bs.Length > 0 ? Norm(bs) : null,
                        Shared = !(e.TryGetValue("useSharedModels", out var u) && u is bool shared && !shared),
                    });
            return launcherBuilds;
        }

        List<string> LauncherInstalls() => LauncherBuilds().Select(b => b.Root).ToList();

        LauncherBuild Listed(string root) => root == null ? null
            : LauncherBuilds().FirstOrDefault(b => string.Equals(b.Root, Norm(root), StringComparison.OrdinalIgnoreCase));

        // The launcher's shared models folder: the first of its settings' modelsDirs that is there (src/main/settings.ts).
        // Every build that shares models reads them, through a model paths file the launcher writes for it.
        string LauncherModels()
        {
            if (ReadJson(Place("launcher_settings")) is Dictionary<string, object> settings && settings.TryGetValue("modelsDirs", out var v))
                foreach (var d in Items(v))
                    if (d is string s && s.Length > 0 && Directory.Exists(s)) return Norm(s);
            return null;
        }

        // The ComfyUI Desktop app's base folder, as its config.json names it.
        string DesktopBase() =>
            ReadJson(Place("desktop_config")) is Dictionary<string, object> config && config.TryGetValue("basePath", out var v) && v is string s && s.Length > 0
                ? Norm(s) : null;

        // What a folder is, or null. A ComfyUI folder picked by hand stands for the package or installation it is in.
        ComfyPlace ComfyAt(string folder)
        {
            try
            {
                folder = Path.GetFullPath((folder ?? "").Trim().Trim('"'));
                if (folder.Length > 3) folder = folder.TrimEnd('\\');
            }
            catch { return null; }
            var parent = Path.GetDirectoryName(folder);
            if (File.Exists(Path.Combine(folder, "ComfyUI", "folder_paths.py")))
            {
                if (File.Exists(Path.Combine(folder, "python_embeded", "python.exe"))) return InFolder(folder, null);
                var build = Listed(folder);
                return build != null ? InFolder(folder, build) : Manual(Path.Combine(folder, "ComfyUI"));
            }
            if (File.Exists(Path.Combine(folder, "folder_paths.py")))
            {
                if (parent != null && File.Exists(Path.Combine(parent, "python_embeded", "python.exe"))) return InFolder(parent, null);
                var build = Listed(parent);
                return build != null ? InFolder(parent, build) : Manual(folder);
            }
            if (new[] { "models", "custom_nodes", "user" }.All(d => Directory.Exists(Path.Combine(folder, d))))
            {
                var program = Place("desktop_program");
                return new ComfyPlace
                {
                    Kind = "desktop", Root = folder, Home = folder, Models = Path.Combine(folder, "models"),
                    App = program != null && File.Exists(Path.Combine(program, "folder_paths.py")) ? program : null,
                };
            }
            return null;
        }

        // A portable package (build null), or a build of the launcher: its ComfyUI folder holds custom_nodes and user, but
        // for an adopted build, whose old base folder does; its models are the shared folder when it shares them.
        ComfyPlace InFolder(string root, LauncherBuild build)
        {
            var app = Path.Combine(root, "ComfyUI");
            if (build == null) return new ComfyPlace { Kind = "portable", Root = root, App = app, Home = app, Models = ModelsOf(root, app) };
            var home = build.Base ?? app;
            return new ComfyPlace
            {
                Kind = "launcher", Root = root, App = app, Home = home,
                Models = (build.Shared ? LauncherModels() : null) ?? Path.Combine(home, "models"),
            };
        }

        ComfyPlace Manual(string app) => new ComfyPlace { Kind = "manual", Root = app, App = app, Home = app, Models = ModelsOf(app, app) };

        // The ComfyUI an earlier package installed in the installation's own folder, as the installation recorded it:
        // kept as it is, and still the setup's own (removing the program removes its program files, as before).
        static bool OwnCopy(string install, Dictionary<string, object> info, string root) =>
            info.Count > 0 && OwnComfyInfo(info) && root != null &&
            string.Equals(Norm(root), Norm(Path.Combine(install, "ComfyUI")), StringComparison.OrdinalIgnoreCase);

        // The custom nodes the workflows use, by folder name (written by installer\build.py from installer\build.json).
        List<string> NodeNames => Manifest.TryGetValue("custom_node_names", out var v) && v is System.Collections.ArrayList list
            ? list.Cast<object>().Select(o => o.ToString()).ToList() : new List<string>();

        // The fingerprints of the workflow files 0.6.0 and 0.6.1 wrote, which those installations did not record
        // (installer\workflows\shipped-before.json, carried by the manifest).
        bool EarlierWorkflow(string rel, string hash) =>
            Manifest.TryGetValue("earlier_workflow_files", out var v) && v is Dictionary<string, object> d
            && d.TryGetValue(rel.Replace('\\', '/'), out var list) && list is System.Collections.ArrayList hashes
            && hashes.Cast<object>().Any(h => h as string == hash);

        // Custom nodes installed by hand keep their repository's name; ComfyUI Manager's registry writes it in lower case
        // and may drop the "ComfyUI" in it: compared without either.
        static string NodeKey(string name) =>
            Regex.Replace(Regex.Replace(name.ToLowerInvariant(), "comfyui", ""), "[^a-z0-9]", "");

        // An option of ComfyUI's main.py as a launcher gives it: --name value, --name=value or --name "value". The
        // option's name is group 1, its value OptionValue.
        static Match LauncherOption(string text, string names) =>
            Regex.Match(text, "--(" + names + ")(?:=|\\s+)(?:\"([^\"]+)\"|(\\S+))");

        static string OptionValue(Match m) => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;

        // Where that ComfyUI reads its models: --models-directory (or --base-directory) in a launch script beside it, else
        // its own models folder.
        string ModelsOf(string scripts, string app)
        {
            IEnumerable<string> found;
            try { found = Launchers.Select(n => Path.Combine(scripts, n)).Where(File.Exists).Concat(Directory.GetFiles(scripts, "*.bat")); }
            catch { found = Enumerable.Empty<string>(); }
            foreach (var bat in found.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string text;
                try { text = File.ReadAllText(bat, Encoding.Default); } catch { continue; }
                if (!text.Contains("main.py")) continue;
                var m = LauncherOption(text, "models-directory|base-directory");
                if (!m.Success) continue;
                var dir = OptionValue(m);
                if (!Path.IsPathRooted(dir)) dir = Path.Combine(scripts, dir);
                return m.Groups[1].Value == "base-directory" ? Path.Combine(dir, "models") : dir;
            }
            return Path.Combine(app, "models");
        }

        // Numbers are compared as digit strings: a part may be longer than any integer type (rgthree-comfy's
        // "1.0.2605082257" overflowed the int this once read into, and the update stopped).
        static bool Older(string version, string than)
        {
            string[] Parse(string s) => Regex.Matches(s ?? "", "\\d+").Cast<Match>().Select(m => m.Value.TrimStart('0')).ToArray();
            var a = Parse(version);
            var b = Parse(than);
            if (a.Length == 0 || b.Length == 0) return false;
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                string x = i < a.Length ? a[i] : "", y = i < b.Length ? b[i] : "";
                int c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
                if (c != 0) return c < 0;
            }
            return false;
        }

        // What the page shows of one: {path, kind, version, older, models, nodes, missing: [folder names], own}. own: the
        // ComfyUI an earlier package installed for the installation the setup updates.
        Dictionary<string, object> Comfy(ComfyPlace c)
        {
            var version = "";
            try
            {
                var m = Regex.Match(File.ReadAllText(Path.Combine(c.App, "comfyui_version.py")), "__version__\\s*=\\s*[\"']([^\"']+)");
                if (m.Success) version = m.Groups[1].Value;
            }
            catch { }
            var present = new HashSet<string>();
            try
            {
                foreach (var d in Directory.GetDirectories(Path.Combine(c.Home, "custom_nodes")))
                    if (!d.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) present.Add(NodeKey(Path.GetFileName(d)));
            }
            catch { }
            var wanted = NodeNames;
            var existing = Existing();
            return new Dictionary<string, object>
            {
                { "path", c.Root }, { "kind", c.Kind }, { "version", version }, { "older", Older(version, Manifest["comfyui"] as string) },
                { "models", c.Models }, { "nodes", wanted.Count }, { "missing", wanted.Where(n => !present.Contains(NodeKey(n))).ToList() },
                { "own", existing != null && OwnCopy((string)existing["install"], ReadInfo((string)existing["install"]), c.Root) },
            };
        }

        public object InspectComfy(string folder)
        {
            var place = ComfyAt(folder);
            if (place == null) throw new SetupProblem("not_comfyui", folder);
            return Comfy(place);
        }

        // ComfyUI's download page, in the default browser: the address the package names for the setup's language.
        public void OpenComfyDownload()
        {
            if (!(Product.TryGetValue("comfyui_download", out var v) && v is Dictionary<string, object> urls)) return;
            var url = (urls.TryGetValue(Lang, out var u) ? u : urls.Values.FirstOrDefault()) as string;
            if (url == null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            Log("opened " + url);
        }

        // ComfyUIs in the usual places: two levels below each fixed drive and the user's own folders, and where the
        // desktop apps keep theirs. The one the installation uses comes first (an earlier package's own copy included).
        List<Dictionary<string, object>> FindComfy(Dictionary<string, object> existing)
        {
            var found = new List<ComfyPlace>();
            void Consider(string dir)
            {
                if (string.IsNullOrEmpty(dir)) return;
                var c = ComfyAt(dir);
                if (c != null && !found.Any(f => string.Equals(Norm(f.Root), Norm(c.Root), StringComparison.OrdinalIgnoreCase))) found.Add(c);
            }
            if (existing != null) Consider((string)existing["comfy"]);
            var skip = new[] { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery" };
            IEnumerable<string> Children(string dir)
            {
                try
                {
                    return new DirectoryInfo(dir).EnumerateDirectories()
                        .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !skip.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                        .Select(d => d.FullName).Take(400).ToList();
                }
                catch { return new string[0]; }
            }
            var places = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            places.AddRange(new[] { home, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                    Native.DownloadsFolder() ?? Path.Combine(home, "Downloads") });
            foreach (var place in places.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (var child in Children(place))
                {
                    if (ComfyAt(child) != null) Consider(child);
                    else foreach (var grandchild in Children(child)) Consider(grandchild);
                }
            Consider(DesktopBase());
            foreach (var root in LauncherInstalls()) Consider(root);
            return found.Select(Comfy).ToList();
        }

        // The NVIDIA card and its driver, from nvidia-smi: {name, driver, ok, problem: "" | "no_nvidia" | "old_driver"}.
        static Dictionary<string, object> Graphics(int minDriver)
        {
            string output = "";
            try
            {
                var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,driver_version --format=csv,noheader")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                var reading = p.StandardOutput.ReadToEndAsync();
                if (reading.Wait(15000)) output = reading.Result;
                else try { p.Kill(); } catch { }
            }
            catch { }
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains(","));
            if (line == null) return new Dictionary<string, object> { { "name", "" }, { "driver", "" }, { "ok", false }, { "problem", "no_nvidia" } };
            var cells = line.Split(',').Select(c => c.Trim()).ToArray();
            int.TryParse(cells[1].Split('.')[0], out var major);
            bool ok = major >= minDriver;
            return new Dictionary<string, object> { { "name", cells[0] }, { "driver", cells[1] }, { "ok", ok }, { "problem", ok ? "" : "old_driver" } };
        }

        // The model files waiting in a folder (the one beside the setup): how many and how large.
        static Dictionary<string, object> Inbox(string folder, HashSet<string> modelExtensions)
        {
            long files = 0, bytes = 0;
            if (Directory.Exists(folder))
                foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    if (modelExtensions.Contains(Path.GetExtension(f)))
                    {
                        files++;
                        bytes += new FileInfo(f).Length;
                    }
            return new Dictionary<string, object> { { "path", folder }, { "files", files }, { "bytes", bytes } };
        }

        // ---- checking the places chosen ----------------------------------------------------------------------------------
        static string Clean(string path)
        {
            path = (path ?? "").Trim().Trim('"');
            if (path.Length == 0) return "";
            try { return Path.GetFullPath(path).TrimEnd('\\') + (path.Length == 3 && path.EndsWith(":\\") ? "\\" : ""); }
            catch { return null; }
        }

        public object Check(string install, string library, string data, string comfy)
        {
            var problems = new List<object>();
            var warnings = new List<object>();
            // a ComfyUI is needed: the package carries none
            if (ComfyAt(comfy) == null)
                problems.Add(new Dictionary<string, object> { { "field", "comfy" }, { "code", string.IsNullOrWhiteSpace(comfy) ? "no_comfyui" : "not_comfyui" } });
            var places = new Dictionary<string, string> { { "install", Clean(install) }, { "library", Clean(library) }, { "data", Clean(data) } };
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programFiles = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                       Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
            foreach (var kv in places)
            {
                var p = kv.Value;
                if (string.IsNullOrEmpty(p) || !Path.IsPathRooted(p) || p.Length < 4)
                {
                    problems.Add(new Dictionary<string, object> { { "field", kv.Key }, { "code", "bad_path" } });
                    continue;
                }
                if (p.StartsWith(windows, StringComparison.OrdinalIgnoreCase) ||
                    programFiles.Any(pf => !string.IsNullOrEmpty(pf) && p.StartsWith(pf, StringComparison.OrdinalIgnoreCase)))
                    problems.Add(new Dictionary<string, object> { { "field", kv.Key }, { "code", "protected" } });
                else if (!Writable(p))
                    problems.Add(new Dictionary<string, object> { { "field", kv.Key }, { "code", "not_writable" } });
                if (p.Any(ch => ch > 127))
                    warnings.Add(new Dictionary<string, object> { { "field", kv.Key }, { "code", "non_ascii" } });
                if (kv.Key == "install" && Taken(p))
                    problems.Add(new Dictionary<string, object> { { "field", kv.Key }, { "code", "folder_taken" } });
            }
            var installed = ReadInfo(places["install"] ?? "");
            if (installed.TryGetValue("version", out var have) && have is string haveText && Older((string)Manifest["version"], haveText))
                problems.Add(new Dictionary<string, object> { { "field", "install" }, { "code", "newer_installed" }, { "detail", haveText } });
            // the workflows go into the ComfyUI's own folder: a few hundred kilobytes, counted with the rest
            long program = BytesOf(t => true);
            var need = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            void Add(string path, long n)
            {
                if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return;
                var root = Path.GetPathRoot(path);
                need[root] = (need.TryGetValue(root, out var v) ? v : 0) + n;
            }
            Add(places["install"], program);
            long free = 0;
            foreach (var kv in need)
            {
                long room = 0;
                try { room = new DriveInfo(kv.Key).AvailableFreeSpace; } catch { }
                if (kv.Key.Equals(Path.GetPathRoot(places["install"] ?? ""), StringComparison.OrdinalIgnoreCase)) free = room;
                if (room < kv.Value + (512L << 20))
                    problems.Add(new Dictionary<string, object> { { "field", kv.Key.Equals(Path.GetPathRoot(places["install"] ?? ""), StringComparison.OrdinalIgnoreCase) ? "install" : "library" },
                                                                  { "code", "no_room" }, { "need", kv.Value }, { "free", room } });
            }
            return new Dictionary<string, object>
            {
                { "install", places["install"] }, { "library", places["library"] }, { "data", places["data"] },
                { "need", program }, { "free", free }, { "problems", problems }, { "warnings", warnings },
            };
        }

        // Can a folder be made (or written) here? The nearest folder that exists is tried.
        static bool Writable(string path)
        {
            var dir = path;
            while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(dir)) return false;
            var probe = Path.Combine(dir, ".md-setup-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        // ---- the folder picker ---------------------------------------------------------------------------------------------
        public object List(string path)
        {
            path = (path ?? "").Trim().Trim('"');
            if (path.Length == 0 || !Directory.Exists(path))
            {
                var drives = DriveInfo.GetDrives().Where(d => d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                    .Select(d => new Dictionary<string, object> { { "name", d.Name.TrimEnd('\\') }, { "path", d.RootDirectory.FullName } }).ToList();
                return new Dictionary<string, object> { { "path", "" }, { "parent", null }, { "dirs", drives } };
            }
            path = Path.GetFullPath(path);
            var dirs = new List<Dictionary<string, object>>();
            try
            {
                foreach (var d in new DirectoryInfo(path).EnumerateDirectories())
                {
                    if ((d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    dirs.Add(new Dictionary<string, object> { { "name", d.Name }, { "path", d.FullName } });
                    if (dirs.Count >= 500) break;
                }
            }
            catch { }
            var parent = Directory.GetParent(path);
            return new Dictionary<string, object>
            {
                { "path", path }, { "parent", parent?.FullName ?? "" },
                { "dirs", dirs.OrderBy(d => (string)d["name"], StringComparer.CurrentCultureIgnoreCase).ToList() },
            };
        }

        public object MakeFolder(string parent, string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == "." || name == "..")
                throw new SetupProblem("bad_name", name);
            var path = Path.Combine(parent, name);
            try { Directory.CreateDirectory(path); }
            catch (Exception ex) { throw new SetupProblem("not_writable", ex.Message); }
            return path;
        }

        // ---- installing ------------------------------------------------------------------------------------------------------
        // The workflows go into the ComfyUI's workflow list, in a folder of their own (WorkflowFolder) beside the user's;
        // the ComfyUI an earlier package installed has them at the top of its list, where that package put them.
        string Target(string target, string install, ComfyPlace comfy, bool own)
        {
            switch (target)
            {
                case "app": return Path.Combine(install, "app");
                case "python": return Path.Combine(install, "python");
                case "llm": return Path.Combine(install, "llm", "llama.cpp");
                case "workflows":
                    if (comfy == null) throw new SetupProblem("not_comfyui", "no ComfyUI for the workflows");
                    var list = Path.Combine(comfy.Home, "user", "default", "workflows");
                    return own ? list : Path.Combine(list, WorkflowFolder);
            }
            throw new SetupProblem("bad_payload", target);
        }

        // silent: no page (Program.cs, --silent); an update then leaves the shortcuts as they are, and waiting in vain for
        // the installation's programs to end fails the install before anything changes. Nothing of the ComfyUI changes
        // but the workflows added to its list.
        public void Install(string install, string library, string data, string comfy, string lang, Action<Dictionary<string, object>> report, CancellationToken token, bool silent = false)
        {
            var checkResult = (Dictionary<string, object>)Check(install, library, data, comfy);
            var problems = (List<object>)checkResult["problems"];
            if (problems.Count > 0) throw new SetupProblem("check_failed", string.Join(", ", problems.Cast<Dictionary<string, object>>().Select(p => p["field"] + ":" + p["code"])));
            install = (string)checkResult["install"];
            library = (string)checkResult["library"];
            data = (string)checkResult["data"];
            lang = lang == "en" ? "en" : "zh";
            var place = ComfyAt(comfy);
            bool own = OwnCopy(install, ReadInfo(install), place.Root);
            Log("install " + Version + " into " + install + " beside the ComfyUI in " + place.Root + " (" + place.Kind + (own ? ", the installation's own" : "") + ")" + (silent ? " (silent)" : ""));

            StopRunning(install, false, true, silent);
            var parts = Parts;
            long total = parts.Sum(p => Long(p["bytes"])), before = 0;
            var made = new List<string>();      // what this run made, to take away again if it stops
            bool installMade = !Directory.Exists(install);
            bool update = File.Exists(InfoPath(install));
            var started = DateTime.UtcNow;
            try
            {
                Directory.CreateDirectory(install);
                Mark(install);
                foreach (var part in parts)
                {
                    token.ThrowIfCancellationRequested();
                    var dest = Target((string)part["target"], install, place, own);
                    if (!Directory.Exists(dest)) made.Add(dest);
                    long size = Long(part["bytes"]);
                    long done0 = before;
                    Action<long> progress = pct => report(new Dictionary<string, object>
                    {
                        { "stage", "unpack" }, { "part", part["name"] }, { "done", done0 + size * pct / 100 }, { "total", total },
                        { "elapsed", (DateTime.UtcNow - started).TotalSeconds },
                    });
                    InstallPart(part, Path.Combine(Payload, (string)part["file"]), dest, install, token, progress);
                    before += size;
                }
                token.ThrowIfCancellationRequested();
                report(new Dictionary<string, object> { { "stage", "configure" }, { "done", total }, { "total", total }, { "elapsed", (DateTime.UtcNow - started).TotalSeconds } });
                Configure(install, library, data, lang, total, place, own, update, !(silent && update));
                Log("installed " + Version);
            }
            catch (Exception ex) when (update)
            {
                // the program files are partly replaced already; running the setup again completes them
                throw new SetupProblem("update_incomplete", ex is OperationCanceledException ? "" : (ex as SetupProblem)?.Detail ?? ex.Message);
            }
            catch (Exception)
            {
                foreach (var dir in made.AsEnumerable().Reverse()) TryDelete(dir);
                if (installMade && OnlyMark(install)) TryDelete(install);
                throw;
            }
        }

        Dictionary<string, object> workflowRecord;     // the workflow files this run wrote, with their fingerprints

        // One part's archive into its place. The workflows are merged file by file.
        void InstallPart(Dictionary<string, object> part, string archive, string dest, string install, CancellationToken token, Action<long> progress)
        {
            var target = (string)part["target"];
            Directory.CreateDirectory(dest);
            Log("part " + part["name"] + " -> " + dest);
            if (target == "workflows")
                workflowRecord = MergeWorkflows(archive, dest, ReadInfo(install), token, progress);
            else
                Unpack(archive, dest, false, token, progress);
        }

        // ---- an update in parts ----------------------------------------------------------------------------------------
        // The window downloaded the parts whose version differs from the installed-parts record, checked them, wrote
        // update.json beside them ({contract, version, installer, parts: [{part, part_version, file, size, sha256}]}) and
        // started this exe from that folder (app-base 04 section 6). Only the parts listed are installed, each checked
        // again first; the places and the choice of ComfyUI are the installation's own (install.json). Nothing changes
        // until every file is found sound and the installation's programs have ended; the record is written once, after
        // the last part. Record entries of parts this package does not have (an earlier package's ComfyUI and library)
        // stay as they are: the window fetches only what the manifest lists.
        public void InstallParts(string folder, string install, Action<Dictionary<string, object>> report)
        {
            var started = DateTime.UtcNow;
            void Stage(string stage) => report(new Dictionary<string, object> { { "stage", stage }, { "done", 0L }, { "total", 0L },
                { "elapsed", (DateTime.UtcNow - started).TotalSeconds } });
            var listPath = Path.Combine(folder, "update.json");
            Dictionary<string, object> list;
            try { list = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(listPath, Encoding.UTF8)); }
            catch (Exception ex) { throw new SetupProblem("no_payload", listPath + ": " + ex.Message); }
            if (!(list != null && list.TryGetValue("contract", out var c) && Convert.ToInt64(c, CultureInfo.InvariantCulture) == 1))
                throw new SetupProblem("bad_payload", "update.json: contract is not 1");
            var version = list.TryGetValue("version", out var v) ? v as string : null;
            if (version != Version) throw new SetupProblem("bad_payload", "update.json is for " + version + ", this setup installs " + Version);

            var info = ReadInfo(install);
            if (info.Count == 0) throw new SetupProblem("not_installed", install);
            if (info.TryGetValue("version", out var have) && have is string haveText && Older(Version, haveText))
                throw new SetupProblem("newer_installed", haveText);
            var comfyDir = info.TryGetValue("comfyui_dir", out var cd) && cd is string cds && cds.Length > 0 ? cds : Path.Combine(install, "ComfyUI");
            var place = ComfyAt(comfyDir);      // needed for the workflows only
            bool own = place != null && OwnCopy(install, info, place.Root);

            // what is listed: parts this setup knows, each once, each file there and sound
            var listed = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            var items = list.TryGetValue("parts", out var ps) && ps is System.Collections.ArrayList arr ? arr.Cast<object>().ToList() : null;
            if (items == null) throw new SetupProblem("bad_payload", "update.json: no parts");
            foreach (var item in items)
            {
                var e = item as Dictionary<string, object>;
                var name = e != null && e.TryGetValue("part", out var n) ? n as string : null;
                var file = e != null && e.TryGetValue("file", out var f) ? f as string : null;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(file) || !(e.TryGetValue("part_version", out var pv) && pv is string pvs && pvs.Length > 0)
                    || !e.ContainsKey("size") || !(e.TryGetValue("sha256", out var h) && h is string))
                    throw new SetupProblem("bad_payload", "update.json: a part without part, part_version, file, size or sha256");
                if (Parts.All(p => (string)p["name"] != name)) throw new SetupProblem("bad_payload", "update.json: unknown part " + name);
                if (listed.ContainsKey(name)) throw new SetupProblem("bad_payload", "update.json: part " + name + " listed twice");
                if (file != Path.GetFileName(file) || file == "." || file == "..") throw new SetupProblem("bad_payload", "update.json: " + file);
                listed[name] = e;
            }
            Stage("verify");
            foreach (var e in listed.Values)
            {
                var path = Path.Combine(folder, (string)e["file"]);
                if (!File.Exists(path)) throw new SetupProblem("no_payload", path);
                long size = Long(e["size"]), length = new FileInfo(path).Length;
                if (length != size) throw new SetupProblem("verify", e["file"] + ": " + length + " bytes, update.json says " + size);
                if (!string.Equals(Sha256Large(path), (string)e["sha256"], StringComparison.OrdinalIgnoreCase))
                    throw new SetupProblem("verify", e["file"] + ": the sha256 differs from update.json");
            }
            var todo = Parts.Where(p => listed.ContainsKey((string)p["name"])).ToList();
            Log("update " + (have as string ?? "?") + " -> " + Version + " in " + install + ", parts " + (todo.Count == 0 ? "none" : string.Join(", ", todo.Select(p => p["name"]))));

            // room for what is unpacked, on each drive it goes to (the workflows need their ComfyUI: none there fails here)
            var need = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in todo)
            {
                var root = Path.GetPathRoot(Target((string)p["target"], install, place, own));
                need[root] = (need.TryGetValue(root, out var b) ? b : 0) + Long(p["bytes"]);
            }
            foreach (var kv in need)
            {
                long room = 0;
                try { room = new DriveInfo(kv.Key).AvailableFreeSpace; } catch { }
                if (room < kv.Value + (512L << 20)) throw new SetupProblem("no_room", kv.Key + " " + kv.Value + " " + room);
            }

            Stage("stop");
            StopRunning(install, false, todo.Any(p => (string)p["target"] == "llm"), true);
            Mark(install);
            workflowRecord = null;
            try
            {
                long total = todo.Sum(p => Long(p["bytes"])), before = 0;
                for (int i = 0; i < todo.Count; i++)
                {
                    var part = todo[i];
                    long size = Long(part["bytes"]), done0 = before;
                    int index = i + 1;
                    Action<long> progress = pct => report(new Dictionary<string, object>
                    {
                        { "stage", "unpack" }, { "part", part["name"] }, { "done", done0 + size * pct / 100 }, { "total", total },
                        { "elapsed", (DateTime.UtcNow - started).TotalSeconds }, { "index", index }, { "count", todo.Count },
                    });
                    InstallPart(part, Path.Combine(folder, (string)listed[(string)part["name"]]["file"]),
                                Target((string)part["target"], install, place, own), install, CancellationToken.None, progress);
                    before += size;
                }
                report(new Dictionary<string, object> { { "stage", "configure" }, { "done", total }, { "total", total },
                    { "elapsed", (DateTime.UtcNow - started).TotalSeconds } });

                // the record and what the installed parts own; the rest of install.json stays as the installation has it
                var after = ReadInfo(install);
                var parts = PartsOf(after);
                foreach (var p in todo) parts[(string)p["name"]] = (string)listed[(string)p["name"]]["part_version"];
                after["version"] = Version;
                after["parts"] = parts;
                if (workflowRecord != null) after["workflow_files"] = workflowRecord;
                WriteInfo(install, after);
                Register(install);
                CopyUninstaller(install);
            }
            catch (Exception ex)
            {
                // the parts installed so far stay; running the setup again (the window fetches what the record lacks) completes them
                throw new SetupProblem("update_incomplete", (ex as SetupProblem)?.Code + " " + ((ex as SetupProblem)?.Detail ?? ex.Message));
            }
            Log("updated to " + Version);
        }

        // The "parts" of install.json, as a copy to change.
        static Dictionary<string, object> PartsOf(Dictionary<string, object> info) =>
            info.TryGetValue("parts", out var p) && p is Dictionary<string, object> d ? new Dictionary<string, object>(d, StringComparer.Ordinal)
                : new Dictionary<string, object>(StringComparer.Ordinal);

        // After a whole install: every part of the package at its version. Parts an older package had and this one does
        // not (its ComfyUI, false beside an existing one, and its library) stay as they are: the window ignores them.
        Dictionary<string, object> FullRecord(Dictionary<string, object> before)
        {
            var parts = PartsOf(before);
            foreach (var p in Parts)
            {
                var name = (string)p["name"];
                if (p.TryGetValue("part_version", out var v) && v is string s && s.Length > 0) parts[name] = s;
                else parts.Remove(name);        // a package without part versions: the window then fetches the part again
            }
            return parts;
        }

        static string InfoPath(string install) => Path.Combine(install, "app", "install.json");

        // A folder the setup installs into carries this file from the first moment on. With it, or with install.json,
        // the program folders in it are the setup's own to replace and to remove: also after an install that stopped
        // halfway, and after a removal that left files behind. Every later setup looks for this name.
        const string MarkName = "model-depot.mark";

        static string MarkPath(string install) => Path.Combine(install, MarkName);

        public static bool Ours(string install) => Installed(install) || (!string.IsNullOrEmpty(install) && File.Exists(MarkPath(install)));

        static void Mark(string install)
        {
            var path = MarkPath(install);
            if (File.Exists(path)) return;
            File.WriteAllText(path, "Model Depot\r\n", Encoding.ASCII);
            File.SetAttributes(path, FileAttributes.Hidden);
        }

        static bool OnlyMark(string install) =>
            Directory.Exists(install) && Directory.EnumerateFileSystemEntries(install).All(e => string.Equals(Path.GetFileName(e), MarkName, StringComparison.OrdinalIgnoreCase));

        // Where the program files go: replaced by an install, removed with the program.
        static string[] ProgramFolders(string install) => new[]
        {
            Path.Combine(install, "app"), Path.Combine(install, "python"), Path.Combine(install, "llm", "llama.cpp"), Path.Combine(install, "uninstall"),
        };

        // Something that is not the setup's lies where the program files go: installing would replace it, and removing
        // the program later would delete it.
        static bool Taken(string install) =>
            Directory.Exists(install) && !Ours(install) && ProgramFolders(install).Any(p => Directory.Exists(p) || File.Exists(p));

        // install.json, whole or not at all: written beside, then put in its place.
        void WriteInfo(string install, Dictionary<string, object> info)
        {
            var path = InfoPath(install);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json.Serialize(info), new UTF8Encoding(false));
            for (int i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                    return;
                }
                catch (IOException) when (i < 10) { Thread.Sleep(300); }     // a reader holds it for a moment
            }
        }

        static string Sha256Large(string path)
        {
            using (var sha = new System.Security.Cryptography.SHA256Cng())
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        // Where an installation is registered (MODEL_DEPOT_SETUP_REGISTRY in checks), or null.
        public static string RegisteredInstall()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RegKey))
            {
                var install = key?.GetValue("InstallDir") as string;
                return !string.IsNullOrEmpty(install) && Directory.Exists(install) ? install : null;
            }
        }

        // Whether a folder holds an installation (its install.json).
        public static bool Installed(string install) => !string.IsNullOrEmpty(install) && File.Exists(InfoPath(install));

        // A whole install without the page (--silent without --parts): from the package beside the exe, to the places and
        // the ComfyUI an existing installation has (install.json), or for a new one to the default places under the
        // folder given, beside the ComfyUI comfy names (a new installation needs one: no_comfyui).
        public void InstallSilent(string install, string comfy, Action<Dictionary<string, object>> report)
        {
            var info = ReadInfo(install);
            string library, data, lang;
            if (info.Count > 0)
            {
                library = info.TryGetValue("models_dir", out var l) && l is string ls && ls.Length > 0 ? ls : Path.Combine(install, LibraryUnderInstall);
                data = info.TryGetValue("data_dir", out var d) && d is string ds && ds.Length > 0 ? ds : Path.Combine(install, DataUnderInstall);
                lang = info.TryGetValue("language", out var lg) ? lg as string : Lang;
                comfy = info.TryGetValue("comfyui_dir", out var cd) && cd is string cds && cds.Length > 0 ? cds : Path.Combine(install, "ComfyUI");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(comfy)) throw new SetupProblem("no_comfyui", "a new installation needs --comfy");
                var place = ComfyAt(comfy);
                if (place == null) throw new SetupProblem("not_comfyui", comfy);
                comfy = place.Root;
                library = place.Models;
                data = Path.Combine(install, DataUnderInstall);
                lang = Lang;
            }
            Install(install, library, data, comfy, lang, report, CancellationToken.None, true);
        }

        // What the small window of a silent run shows: the installation's language and the version going in.
        public Dictionary<string, object> SilentInfo(string install)
        {
            var info = string.IsNullOrEmpty(install) ? new Dictionary<string, object>() : ReadInfo(install);
            string version;
            try { version = Version; } catch (SetupProblem) { version = ""; }
            return new Dictionary<string, object>
            {
                { "mode", "update" }, { "lang", info.TryGetValue("language", out var l) && l is string ls ? ls : Lang }, { "version", version },
            };
        }

        // The workflows: unpacked beside, then copied in file by file. A file the user has not changed since the setup
        // wrote it (its fingerprint is the one noted then) is replaced by the package's; one the user changed or made is
        // kept. So corrected workflows reach an installation, and the user's edits stay.
        Dictionary<string, object> MergeWorkflows(string archive, string dest, Dictionary<string, object> info, CancellationToken token, Action<long> progress)
        {
            var noted = info.TryGetValue("workflow_files", out var w) && w is Dictionary<string, object> d ? d : new Dictionary<string, object>();
            var temp = Path.Combine(Path.GetTempPath(), "ModelDepotSetup", "workflows-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var record = new Dictionary<string, object>();
            try
            {
                Unpack(archive, temp, false, token, progress);
                foreach (var file in Directory.GetFiles(temp, "*", SearchOption.AllDirectories))
                {
                    var rel = file.Substring(temp.Length).TrimStart('\\');
                    var to = Path.Combine(dest, rel);
                    var shipped = Sha256(file);
                    bool write = !File.Exists(to);
                    if (!write)
                    {
                        var now = Sha256(to);
                        write = now == shipped || (noted.TryGetValue(rel, out var was) ? was as string == now : EarlierWorkflow(rel, now));
                    }
                    if (write)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(file, to, true);
                        record[rel] = shipped;
                    }
                    else if (noted.TryGetValue(rel, out var keptHash)) record[rel] = keptHash;    // changed by the user: kept
                }
                // a workflow an earlier package wrote and this one no longer carries (Krea 2's FP8 template, 0.6.5) is
                // removed when the user has not changed it; a changed one stays as the user's
                var shippedNow = new HashSet<string>(Directory.GetFiles(temp, "*", SearchOption.AllDirectories)
                    .Select(f => f.Substring(temp.Length).TrimStart('\\')), StringComparer.OrdinalIgnoreCase);
                var before = noted.Keys.Concat(EarlierWorkflowNames()).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var rel in before.Where(r => !shippedNow.Contains(r)).ToList())
                {
                    var at = Path.Combine(dest, rel);
                    if (!File.Exists(at)) continue;
                    var now = Sha256(at);
                    bool untouched = noted.TryGetValue(rel, out var was) ? was as string == now : EarlierWorkflow(rel, now);
                    if (untouched) { try { File.Delete(at); } catch { } }
                }
            }
            finally { TryDelete(temp); }
            return record;
        }

        IEnumerable<string> EarlierWorkflowNames() =>
            Manifest.TryGetValue("earlier_workflow_files", out var v) && v is Dictionary<string, object> d
                ? d.Keys.Select(k => k.Replace('/', '\\')) : Enumerable.Empty<string>();

        static string Sha256(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var f = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        // One archive into a folder with 7za, reporting its percentage. Stopping kills it.
        void Unpack(string archive, string dest, bool keepExisting, CancellationToken token, Action<long> progress, List<string> except = null)
        {
            if (!File.Exists(archive)) throw new SetupProblem("no_payload", archive);
            var args = string.Format("x \"{0}\" -o\"{1}\" -y {2} -bsp1 -bso0 -bse1 -mmt=on", archive, dest, keepExisting ? "-aos" : "-aoa");
            if (except != null) args += string.Concat(except.Select(x => " \"-x!" + x + "\""));
            var p = Process.Start(new ProcessStartInfo(SevenZip, args)
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 });
            var output = new StringBuilder();
            using (token.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
            {
                var buffer = new char[256];
                var digits = new StringBuilder();
                long last = -1;
                int n;
                while ((n = p.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        var ch = buffer[i];
                        if (output.Length < 4000) output.Append(ch);
                        if (char.IsDigit(ch)) { digits.Append(ch); continue; }
                        if (ch == '%' && digits.Length > 0 && digits.Length <= 3)
                        {
                            long pct = long.Parse(digits.ToString(), CultureInfo.InvariantCulture);
                            // a report that fails must not stop the reading: 7za waits once its output is not read
                            if (pct != last) { last = pct; try { progress(pct); } catch { } }
                        }
                        digits.Clear();
                    }
                }
                p.WaitForExit();
            }
            token.ThrowIfCancellationRequested();
            if (p.ExitCode != 0)
            {
                var text = output.ToString();
                if (Regex.IsMatch(text, "not enough space|disk is full|ERROR_DISK_FULL", RegexOptions.IgnoreCase)) throw new SetupProblem("no_room", dest);
                throw new SetupProblem("unpack_failed", Path.GetFileName(archive) + ": " + Regex.Replace(text, @"[\b\r]+", " ").Trim());
            }
            progress(100);
        }

        // shortcuts: make the Model Depot shortcuts on the desktop and in the Start menu (and the ComfyUI one an earlier
        // package made for its own copy, while its launcher is there); a silent update leaves them as the user has them.
        // Nothing of the ComfyUI is changed, an earlier package's own copy included.
        void Configure(string install, string library, string data, string lang, long total, ComfyPlace place, bool own, bool update, bool shortcuts)
        {
            var comfy = place.Root;
            var before = ReadInfo(install);
            Directory.CreateDirectory(data);
            // an installation from before 0.6.2 keeps its "models" folder for files to sort: Model Depot's settings name
            // it, and a second, new folder would never be sorted
            var inbox = Path.Combine(install, InboxName);
            var oldInbox = Path.Combine(install, OldInboxName);
            if (update && !Directory.Exists(inbox) && Directory.Exists(oldInbox)) inbox = oldInbox;
            Directory.CreateDirectory(inbox);
            Directory.CreateDirectory(Path.Combine(install, "llm", "models"));
            var packageInbox = new[] { Path.Combine(exeDir, InboxName), Path.Combine(exeDir, OldInboxName) }.FirstOrDefault(Directory.Exists);

            // what Model Depot reads next to run.py (paths.install_info), and where another setup finds this one
            var info = new Dictionary<string, object>
            {
                { "version", Manifest["version"] }, { "install_dir", install }, { "data_dir", data },
                { "python", Path.Combine(install, "python", "python.exe") }, { "comfyui_dir", comfy }, { "comfyui_own", own },
                { "models_dir", library }, { "llm_dir", Path.Combine(install, "llm") }, { "inbox", new[] { inbox } },
                { "inbox_once", packageInbox != null ? new[] { packageInbox } : new string[0] },
                { "language", lang },
                // what is the setup's own, for an update and for removing: the custom nodes an earlier package brought
                // with its own ComfyUI (as it recorded them), the workflow files it wrote (with their fingerprints, so
                // that the user's edits are told apart)
                { "own_custom_nodes", own ? OwnNodes(before) : new List<string>() },
                { "workflow_files", workflowRecord ?? (before.TryGetValue("workflow_files", out var wf) ? wf : new Dictionary<string, object>()) },
                { "parts", FullRecord(before) },
            };
            WriteInfo(install, info);
            CopyUninstaller(install);

            var exe = AppExe(install);
            var comfyBat = Path.Combine(comfy, LauncherName);
            using (var key = Registry.CurrentUser.CreateSubKey(RegKey))
            {
                key.SetValue("InstallDir", install);
                key.SetValue("ComfyUIDir", comfy);
                key.SetValue("ComfyUIOwn", own ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("LibraryDir", library);
                key.SetValue("LlmDir", Path.Combine(install, "llm"));
                key.SetValue("DataDir", data);
            }
            Register(install);
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, total / 1024), RegistryValueKind.DWord);
            }
            if (!shortcuts) return;

            // a ComfyUI is started the way its owner already starts it: no shortcut of ours, but for an earlier package's
            // own copy, whose launcher that package wrote
            foreach (var folder in new[] { DesktopFolder, StartMenu })
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    Shortcut(Path.Combine(folder, "Model Depot.lnk"), exe, "", Path.GetDirectoryName(exe), exe);
                    if (own && File.Exists(comfyBat)) Shortcut(Path.Combine(folder, "ComfyUI.lnk"), comfyBat, "", comfy, Path.Combine(comfy, "python_embeded", "python.exe"));
                }
                catch (Exception) { }
            }
        }

        static string AppExe(string install) => Path.Combine(install, "app", "desktop", "app", "ModelDepot.exe");

        // The version Windows and a later setup see, and the uninstaller's entry in Windows's list of programs.
        void Register(string install)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RegKey))
                key.SetValue("Version", Version);
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", "Model Depot");
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", Publisher);
                key.SetValue("InstallLocation", install);
                key.SetValue("DisplayIcon", AppExe(install));
                key.SetValue("UninstallString", "\"" + Path.Combine(install, "uninstall", "ModelDepotSetup.exe") + "\" /uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        // The uninstaller: this exe and its page.
        void CopyUninstaller(string install)
        {
            var uninstall = Path.Combine(install, "uninstall");
            Directory.CreateDirectory(uninstall);
            File.Copy(Process.GetCurrentProcess().MainModule.FileName, Path.Combine(uninstall, "ModelDepotSetup.exe"), true);
            var ui = UiFolder;
            if (ui != null) CopyTree(ui, Path.Combine(uninstall, "ui"));
        }

        // The launcher an earlier package wrote for its own ComfyUI, which that ComfyUI's shortcut starts.
        const string LauncherName = "Start ComfyUI.cmd";

        static string StartMenu => Path.Combine(string.IsNullOrEmpty(TestShell) ? Environment.GetFolderPath(Environment.SpecialFolder.Programs) : Path.Combine(TestShell, "Start Menu"), "Model Depot");

        static void Shortcut(string path, string target, string args, string workDir, string icon)
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(shellType);
            try
            {
                dynamic link = shell.CreateShortcut(path);
                link.TargetPath = target;
                link.Arguments = args;
                link.WorkingDirectory = workDir;
                if (File.Exists(icon)) link.IconLocation = icon + ",0";
                link.Save();
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
        }

        // Model Depot and ComfyUI of this installation must not be running while their files change. The window is asked
        // to quit (--quit, which waits for it), the back end to stop (run.py --stop); then the setup waits for every
        // program started from the folders it replaces (the window and its back end, the local model's server when llm
        // changes). The bundled ComfyUI is not stopped by the setup, it may be at work for another program: when its files
        // are to change while it runs, the install stops. strict: waiting in vain fails the install before anything
        // changes (silent runs); otherwise the install goes on and a file still in use fails its part.
        void StopRunning(string install, bool comfy, bool llm, bool strict)
        {
            // first, so that an install that cannot go on leaves Model Depot running
            if (comfy)
            {
                var running = RunningUnder(new[] { Path.Combine(install, "ComfyUI") });
                if (running.Count > 0) throw new SetupProblem("comfyui_running", string.Join(", ", running));
            }
            var exe = AppExe(install);
            if (File.Exists(exe)) RunAndWait(exe, ("--quit " + AppArgs).Trim(), 40000);
            var python = Path.Combine(install, "python", "python.exe");
            var run = Path.Combine(install, "app", "run.py");
            if (File.Exists(python) && File.Exists(run)) RunAndWait(python, "\"" + run + "\" --stop", 40000);
            var watch = new List<string> { Path.Combine(install, "app"), Path.Combine(install, "python") };
            if (llm) watch.Add(Path.Combine(install, "llm", "llama.cpp"));
            if (!watch.Any(Directory.Exists)) return;       // nothing installed there yet
            // Done once nothing has run for QuietMs: a window quit while it was starting may still be starting its back
            // end. One still running, or starting, when it was asked (it answers only once it is up) is asked again.
            var clock = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            long asked = 0;
            List<string> left;
            while (true)
            {
                left = RunningUnder(watch);
                if (left.Count == 0 && quiet.ElapsedMilliseconds >= QuietMs) return;
                if (clock.ElapsedMilliseconds >= StopWaitMs) break;
                if (left.Count > 0)
                {
                    quiet.Restart();
                    if (clock.ElapsedMilliseconds - asked >= StopAgainMs && File.Exists(python) && File.Exists(run))
                    {
                        asked = clock.ElapsedMilliseconds;
                        RunAndWait(python, "\"" + run + "\" --stop", 40000);
                        continue;
                    }
                }
                Thread.Sleep(250);
            }
            if (left.Count == 0) return;
            Log("still running after " + StopWaitMs + " ms: " + string.Join(", ", left));
            if (strict) throw new SetupProblem("app_running", string.Join(", ", left));
        }

        static void RunAndWait(string exe, string args, int ms)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) }))
                    p?.WaitForExit(ms);
            }
            catch { }
        }

        // Programs started from inside these folders (the window, Python, ComfyUI's Python), by the file they run from.
        static List<string> RunningUnder(IEnumerable<string> folders)
        {
            var found = new List<string>();
            var prefixes = folders.Where(Directory.Exists).Select(f => Path.GetFullPath(f).TrimEnd('\\') + "\\").ToArray();
            if (prefixes.Length == 0) return found;
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    if (p.Id == self) continue;
                    var file = Native.ImagePath(p.Id);
                    if (file != null && prefixes.Any(x => file.StartsWith(x, StringComparison.OrdinalIgnoreCase)))
                        found.Add(Path.GetFileName(file) + " (" + p.Id + ")");
                }
            return found;
        }

        public void OpenModelDepot(string install)
        {
            var exe = AppExe(install);
            if (!File.Exists(exe)) return;
            Process.Start(new ProcessStartInfo(exe, AppArgs) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
            Log("opened " + exe + (AppArgs.Length > 0 ? " " + AppArgs : ""));
        }

        // ---- removing --------------------------------------------------------------------------------------------------------
        public object UninstallInfo(string install)
        {
            var info = ReadInfo(install);
            bool own = OwnComfyInfo(info);
            var kept = new Dictionary<string, object>
            {
                { "library", info.TryGetValue("models_dir", out var l) ? l : Path.Combine(install, LibraryUnderInstall) },
                { "data", info.TryGetValue("data_dir", out var d) ? d : Path.Combine(install, DataUnderInstall) },
                // the folder for files to sort the installation made, as install.json names it
                { "inbox", info.TryGetValue("inbox", out var i) && i is System.Collections.ArrayList inboxes && inboxes.Count > 0 && inboxes[0] is string inbox
                    ? inbox : Path.Combine(install, OldInboxName) },
            };
            if (own)
            {
                kept["comfy_user"] = Path.Combine(install, "ComfyUI", "ComfyUI");
                var others = ForeignNodes(install, info);
                if (others.Count > 0) kept["comfy_plugins"] = others;
            }
            else kept["comfy_external"] = info["comfyui_dir"];
            return new Dictionary<string, object>
            {
                { "mode", "uninstall" }, { "lang", Lang }, { "version", info.TryGetValue("version", out var v) ? v : "" },
                { "install", install }, { "kept", kept },
            };
        }

        // The custom nodes of the installation's ComfyUI that are not the setup's own: other programs' or the user's.
        static List<string> OwnNodes(Dictionary<string, object> info) =>
            info.TryGetValue("own_custom_nodes", out var v) && v is System.Collections.ArrayList list
                ? list.Cast<object>().Select(o => o.ToString()).ToList() : OldOwnNodes.ToList();

        static List<string> ForeignNodes(string install, Dictionary<string, object> info)
        {
            var nodes = Path.Combine(install, "ComfyUI", "ComfyUI", "custom_nodes");
            if (!Directory.Exists(nodes)) return new List<string>();
            var own = new HashSet<string>(OwnNodes(info).Select(NodeKey));
            return Directory.GetDirectories(nodes).Select(Path.GetFileName)
                .Where(n => !n.StartsWith(".") && !n.StartsWith("__") && !own.Contains(NodeKey(n.Replace(".disabled", "")))).ToList();
        }

        // An installation from before the choice of ComfyUI always has its own.
        static bool OwnComfyInfo(Dictionary<string, object> info) =>
            !(info.TryGetValue("comfyui_own", out var own) && own is bool b && !b && info.TryGetValue("comfyui_dir", out var dir) && dir is string);

        Dictionary<string, object> ReadInfo(string install)
        {
            try { return json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(install, "app", "install.json"), Encoding.UTF8)); }
            catch { return new Dictionary<string, object>(); }
        }

        public void Uninstall(string install, Action<Dictionary<string, object>> report, CancellationToken token)
        {
            if (string.IsNullOrEmpty(install) || !Directory.Exists(install) || !Ours(install)) throw new SetupProblem("not_installed", install);
            // only <install>\ComfyUI is ever removed below, and only where the record says an earlier package put it
            // there: an existing ComfyUI the installation used stays as it is, and so does one in a folder without record
            var info = ReadInfo(install);
            bool ownComfy = info.Count > 0 && OwnComfyInfo(info);
            StopRunning(install, true, true, false);
            var comfy = Path.Combine(install, "ComfyUI");
            var app = Path.Combine(comfy, "ComfyUI");
            var doomed = ProgramFolders(install).Where(p => !p.EndsWith("uninstall", StringComparison.OrdinalIgnoreCase)).ToList();
            if (ownComfy) doomed.AddRange(new[] { Path.Combine(comfy, "python_embeded"), Path.Combine(comfy, "update"), Path.Combine(comfy, "advanced") });
            if (ownComfy && Directory.Exists(app))
            {
                doomed.AddRange(Directory.GetDirectories(app).Where(d => !ComfyKept.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)));
                doomed.AddRange(Directory.GetFiles(app));
                // the custom nodes the setup brought; other programs' and the user's stay
                var nodes = Path.Combine(app, "custom_nodes");
                if (Directory.Exists(nodes))
                {
                    var own = new HashSet<string>(OwnNodes(info).Select(NodeKey));
                    doomed.AddRange(Directory.GetDirectories(nodes).Where(d => own.Contains(NodeKey(Path.GetFileName(d).Replace(".disabled", ""))) ||
                                                                               Path.GetFileName(d) == "__pycache__"));
                    doomed.AddRange(Directory.GetFiles(nodes));
                }
            }
            if (ownComfy && Directory.Exists(comfy)) doomed.AddRange(Directory.GetFiles(comfy));
            int done = 0;
            foreach (var path in doomed)
            {
                report(new Dictionary<string, object> { { "stage", "remove" }, { "done", done }, { "total", doomed.Count } });
                TryDelete(path);
                done++;
            }
            foreach (var folder in new[] { DesktopFolder, StartMenu })
                foreach (var name in ownComfy ? new[] { "Model Depot.lnk", "ComfyUI.lnk" } : new[] { "Model Depot.lnk" })
                    TryDelete(Path.Combine(folder, name));
            TryDelete(StartMenu);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(RegKey, false);
            TryDelete(Path.Combine(install, "uninstall"));
            foreach (var empty in new[] { Path.Combine(app, "custom_nodes"), Path.Combine(install, "llm", "models"), Path.Combine(install, "llm") })
                if (Directory.Exists(empty) && !Directory.EnumerateFileSystemEntries(empty).Any()) TryDelete(empty);
            // what stays (the data, the models) keeps the mark: a later setup may install here again
            if (OnlyMark(install)) TryDelete(MarkPath(install));
            report(new Dictionary<string, object> { { "stage", "remove" }, { "done", doomed.Count }, { "total", doomed.Count } });
        }

        // ---- files ---------------------------------------------------------------------------------------------------------
        public static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            foreach (var dir in Directory.GetDirectories(from)) CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
        }

        static void TryDelete(string path)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                        Directory.Delete(path, true);
                    }
                    else if (File.Exists(path))
                    {
                        File.SetAttributes(path, FileAttributes.Normal);
                        File.Delete(path);
                    }
                    return;
                }
                catch { Thread.Sleep(300); }
            }
        }
    }
}
