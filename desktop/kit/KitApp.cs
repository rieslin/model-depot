#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;

namespace AppBase.Kit
{
    // The state of one run: where things are, the configuration, settings, strings, command list and allowed paths.
    sealed class KitApp
    {
        public KitSwitches Switches;
        public KitProduct Product;
        public KitBuilder Builder = new KitBuilder();
        public KitContext Context;
        public string Root, DataDir, InstanceName;
        public KitConfig Config;
        public KitCommands Commands;
        public KitLog Log;
        public KitSettings Settings;
        public KitStrings Strings;
        public KitJsonObject State;
        public KitJsonObject Themes;        // config/themes.json, or null
        public KitWindow Window;
        public KitBridge Bridge;
        public KitEngine Engine;            // null when shell.engine is null
        public KitTray Tray;                // null when shell.tray.enabled is false
        // KitContext.SetTrayTooltip and SetTrayIcon, kept here so they also apply to a tray made later; a new request
        // object for every call, so setting the same file again retries it
        public volatile string TrayTooltip;
        public volatile Tuple<string> TrayIconRequest;
        public KitUpdate Update;            // null when shell.update is null
        public int ExitCode;
        public bool Guarded, Relaunch;      // a guard watches this run; app.relaunch asked for a new instance
        public bool Primary = true;         // holds the instance lock; false for a further instance when shell.single_instance is false
        public string BackdropRequest;      // KitContext.SetWindowBackdrop before the window exists; null: shell.window.backdrop

        // The app's name (app.info, the Run entry): the assembly's product, else its name.
        public static string ProductName
        {
            get
            {
                var assembly = Assembly.GetEntryAssembly();
                return assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? assembly.GetName().Name;
            }
        }

        // The app's version (app.info, updates): the assembly's informational version without a build suffix, else its version.
        public static string Version
        {
            get
            {
                var assembly = Assembly.GetEntryAssembly();
                var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version.ToString();
                var plus = version.IndexOf('+');
                return plus > 0 ? version.Substring(0, plus) : version;
            }
        }

        // The program file itself (on current .NET the entry assembly is a .dll beside it).
        public static string ExePath => System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
        bool temporaryData;
        readonly List<string> allowed = new List<string>();

        // Before the instance lock: configuration, data folder, command list. Nothing is written yet.
        public static KitApp Configure(KitSwitches switches, KitProduct product)
        {
            var app = new KitApp { Switches = switches, Product = product };
            app.Context = new KitContext(app);
            app.Root = Path.GetFullPath(product.ResolveRoot(AppDomain.CurrentDomain.BaseDirectory));
            var defaults = Path.Combine(app.Root, "config", "defaults.json");
            var develop = Path.Combine(app.Root, "config.local.json");
            // the data folder comes from the factory file, the development layer and the environment only: the data
            // folder's own config.json cannot move the folder it lives in
            var reference = KitJson.ParseObject(KitData.ReferenceJson);
            var first = Reading(defaults, () => KitConfig.LoadFiles(defaults, new[] { develop }, Environment.GetEnvironmentVariable, reference));
            var data = switches.Data ?? Environment.ExpandEnvironmentVariables(first.Str("shell.data_dir"));
            if (switches.Offscreen && switches.Data == null)
            {
                data = Path.Combine(data, KitData.OffscreenDataFolder,
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
                app.temporaryData = true;
            }
            app.DataDir = Path.GetFullPath(data);
            app.Config = KitConfig.LoadFiles(defaults, new[] { develop, Path.Combine(app.DataDir, KitData.LocalConfigFile) }, Environment.GetEnvironmentVariable, reference);
            ((KitJsonObject)app.Config.Data["shell"])["data_dir"] = app.DataDir;
            app.CheckRules();
            app.InstanceName = @"Local\AppBase-" + Assembly.GetEntryAssembly().GetName().Name + "-" + Hash(app.DataDir.ToLowerInvariant());
            product.Configure(app.Builder);
            var commands = Path.Combine(app.Root, "config", "commands.json");
            app.Commands = Reading(commands, () => KitCommands.Load(commands));
            return app;
        }

        // After the instance lock: log, settings, state, strings, themes.
        public void Open()
        {
            Directory.CreateDirectory(DataDir);
            Log = new KitLog(Path.Combine(DataDir, KitData.LogsFolder), (int)Config.Int("shell.log_days"));
            Log.Write("start " + string.Join(" ", Switches.All) + " data " + DataDir);
            foreach (var w in Config.Warnings) Log.Write("config: " + w);
            foreach (var s in refusedSchemes) Log.Write("config: shell.external_schemes: " + s + " is never handed to the system, left out");
            if (!KitNative.IsPerMonitorV2()) Log.Write("warning: the process is not per-monitor DPI aware (V2); check app.manifest");
            var missing = Commands.MissingHandlers(Builder.Handlers);
            if (missing.Count > 0) throw new KitError("internal", "commands without a handler: " + string.Join(", ", missing));
            var themesPath = Path.Combine(Root, "config", "themes.json");
            Themes = File.Exists(themesPath) ? Reading(themesPath, () => KitJson.ParseObject(KitJson.ReadFileText(themesPath))) : null;
            Settings = KitSettings.Load(Config, Path.Combine(DataDir, KitData.SettingsFile));
            foreach (var w in Settings.Warnings) Log.Write("settings: " + w);
            var warnings = new List<string>();
            State = KitStore.Read(Path.Combine(DataDir, KitData.StateFile), warnings, out _);
            foreach (var w in warnings) Log.Write("state: " + w);
            LoadStrings();
            AddSettingRules();
            AllowPath(DataDir);
            if (Config.Obj("shell.engine", true) != null) Engine = new KitEngine(this);
            Update = KitUpdate.Create(this);
            KitAutostart.Sync(this);
        }

        public void LoadStrings()
        {
            Strings = KitStrings.Load(Path.Combine(Root, "strings"), SettingOr("general.language", "system") as string, CultureInfo.CurrentUICulture.Name);
            foreach (var w in Strings.Warnings) Log.Write("strings: " + w);
        }

        public object SettingOr(string key, object fallback) => Settings.IsDeclared(key) ? Settings.Get(key) : fallback;

        // The settings the kernel acts on accept only what it can apply.
        void AddSettingRules()
        {
            if (Settings.IsDeclared("appearance.scale"))
            {
                var scales = Config.Arr("interface.scales");
                Settings.AddRule("appearance.scale", v => scales.Exists(x => KitSettings.JsonEquals(x, v)));
            }
            if (Settings.IsDeclared("appearance.theme") && Themes != null)
                Settings.AddRule("appearance.theme", v => (string)v == "system" || ThemeScheme((string)v) != null);
            if (Settings.IsDeclared("update.mode"))
                Settings.AddRule("update.mode", v => Array.IndexOf(new[] { "auto", "notify", "off" }, v as string) >= 0);
            if (Settings.IsDeclared("general.language"))
                Settings.AddRule("general.language", v => (string)v == "system" || ((List<string>)Strings.Codes).Exists(c => string.Equals(c, (string)v, StringComparison.OrdinalIgnoreCase)));
        }

        // The rules across keys the kernel checks itself: a window that hides on closing needs the tray to come back; the
        // tray, the guard and starting at sign-in need their other keys only when they are on, so those are checked at the
        // start rather than when first used. The other rules across keys are check.py's (design 12.1).
        void CheckRules()
        {
            var tray = Config.Bool("shell.tray.enabled");
            if (Config.Str("shell.close") == "hide" && !tray)
                throw new KitConfigException("type", "shell.close", "hide needs shell.tray.enabled");
            if (tray)
            {
                Config.Str("shell.tray.tooltip"); Config.Str("shell.tray.left_click"); Config.Get("shell.tray.hidden_hint", "string", true);
                Config.Int("shell.tray.balloon_ms"); Config.Arr("shell.tray.menu");
            }
            if (Config.Bool("shell.guard.enabled"))
            {
                Config.Int("shell.guard.max_restarts"); Config.Int("shell.guard.window_minutes"); Config.Bool("shell.guard.relaunch_hidden");
            }
            if (Config.Bool("shell.autostart.available")) Config.Bool("shell.autostart.hidden");
            var schemes = new List<string>();
            foreach (var s in Config.Optional("shell.external_schemes", "array", new List<object>(KitData.ExternalSchemes)) as List<object>)
            {
                if (!(s is string scheme) || scheme.Length == 0) throw new KitConfigException("type", "shell.external_schemes", "expected scheme names");
                scheme = scheme.ToLowerInvariant();
                if (Array.IndexOf(KitData.ExternalSchemesRefused, scheme) >= 0) refusedSchemes.Add(scheme);
                else if (!schemes.Contains(scheme)) schemes.Add(scheme);
            }
            ExternalSchemes = schemes.ToArray();
            SingleInstance = Config.OptBool("shell.single_instance", KitData.DefaultSingleInstance);
            Config.OptBool("shell.window.resizable", KitData.DefaultWindowResizable);
            foreach (var key in new[] { "browser_keys", "autofill", "password_save", "pinch_zoom", "swipe_navigation" }) Config.Optional("shell.webview." + key, "boolean", null);
            Config.OptInt("shell.shutdown_exit_ms", KitData.ShutdownExitMs);
            QuitWaitMs = (int)Config.OptInt("shell.quit_wait_ms", KitData.DefaultQuitWaitMs);
            if (QuitWaitMs < 0) throw new KitConfigException("type", "shell.quit_wait_ms", "expected 0 or more");
            Config.OptInt("shell.window.top_grip_dip", KitData.DefaultWindowTopGripDip);
            if (!System.Text.RegularExpressions.Regex.IsMatch((string)Config.Optional("shell.window.fallback_dark_ground", "string", KitData.DefaultWindowFallbackDarkGround), @"\A#[0-9A-Fa-f]{6}\z"))
                throw new KitConfigException("type", "shell.window.fallback_dark_ground", "expected #rrggbb");
            if (Array.IndexOf(KitWindow.Backdrops, Config.Str("shell.window.backdrop")) < 0)
                throw new KitConfigException("type", "shell.window.backdrop", "expected none, mica, acrylic or tabbed");
            MediaTypes = new Dictionary<string, string>(KitData.MediaTypes, StringComparer.OrdinalIgnoreCase);
            if (Config.Optional("shell.media_types", "object", null) is KitJsonObject types)
                foreach (var pair in types)
                {
                    if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    if (!(pair.Value is string type) || type.Length == 0 || type.IndexOfAny(new[] { '\r', '\n' }) >= 0 || pair.Key.Length == 0 || pair.Key.IndexOfAny(new[] { '.', '/', '\\' }) >= 0)
                        throw new KitConfigException("type", "shell.media_types." + pair.Key, "expected an extension without the dot and a content type");
                    MediaTypes["." + pair.Key] = type;
                }
        }

        // Content types of shell.mediaUrl by extension: the kernel's table with shell.media_types added or replacing.
        public Dictionary<string, string> MediaTypes;

        // What shell.openExternal and links to other sites may hand to the system (shell.external_schemes, without the refused ones).
        public string[] ExternalSchemes;
        public bool SingleInstance;
        public int QuitWaitMs;
        readonly List<string> refusedSchemes = new List<string>();

        public bool OpensOutside(Uri uri) => Array.IndexOf(ExternalSchemes, uri.Scheme.ToLowerInvariant()) >= 0;

        // ---- themes (01 section 2) ------------------------------------------------------------------------------------
        public string ThemeScheme(string id)
        {
            if (Themes == null || !(Themes.TryGetValue("themes", out var t) && t is List<object> list)) return null;
            foreach (var item in list)
                if (item is KitJsonObject theme && theme.TryGetValue("id", out var tid) && (string)tid == id)
                    return theme.TryGetValue("scheme", out var s) ? s as string : null;
            return null;
        }

        public KitJsonObject ThemeWindow(string id)
        {
            if (Themes == null || !(Themes.TryGetValue("themes", out var t) && t is List<object> list)) return null;
            foreach (var item in list)
                if (item is KitJsonObject theme && theme.TryGetValue("id", out var tid) && (string)tid == id)
                    return theme.TryGetValue("window", out var w) ? w as KitJsonObject : null;
            return null;
        }

        // The theme in effect: the setting, or under "system" the theme follow_system names for the system's scheme.
        public string EffectiveTheme(string systemScheme)
        {
            var chosen = SettingOr("appearance.theme", "system") as string ?? "system";
            if (chosen != "system") return chosen;
            if (Themes != null)
            {
                if (Themes.TryGetValue("follow_system", out var f) && f is KitJsonObject follow && follow.TryGetValue(systemScheme, out var id) && id is string s) return s;
                if (Themes.TryGetValue("default", out var d) && d is string def && def != "system") return def;
            }
            return systemScheme;
        }

        // ---- allowed paths (03 section 1.6) ----------------------------------------------------------------------------
        public void AllowPath(string path)
        {
            var full = Normal(path);
            if (full == null) return;
            lock (allowed) if (!allowed.Contains(full)) allowed.Add(full);
        }

        // Literal checks before any file is touched: a full path inside the data folder, a place chosen in a dialog or
        // dropped in this run, or a folder an allowed_roots key names. Network share paths (\\server\share\...) pass only
        // inside such a place (the owner, 2026-11-27): opening one sends the user's sign-in to that machine, so a page
        // cannot name one itself. Device paths (\\?\, \\.\) never pass.
        public bool IsAllowed(string path)
        {
            var roots = new List<string>();
            lock (allowed) roots.AddRange(allowed);
            foreach (var key in Config.Arr("shell.allowed_roots"))
            {
                var name = (string)key;
                var value = name.StartsWith("settings:", StringComparison.Ordinal) ? SettingOr(name.Substring(9), null)
                    : Config.Has(name.Substring(7)) ? Config.Get(name.Substring(7), "string", true) : null;
                if (value is string folder && folder.Length > 0) { var n = Normal(Environment.ExpandEnvironmentVariables(folder)); if (n != null) roots.Add(n); }
            }
            // a share is decided on the text first: normalising its path can already reach the machine (a ~ asks for short names)
            if (IsSharePath(path) && !roots.Exists(r => string.Equals(ShareRoot(r), ShareRoot(path), StringComparison.OrdinalIgnoreCase))) return false;
            var full = Normal(path);
            if (full == null) return false;
            foreach (var root in roots)
            {
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
                var withSeparator = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
                if (full.StartsWith(withSeparator, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // settings.set from the page: a setting that allowed_roots names as a folder takes a network share path only when
        // that path is already allowed in this run, so the page cannot make a share of its own choosing an allowed place.
        public void CheckRootSettings(KitJsonObject values)
        {
            foreach (var pair in values)
            {
                if (!(pair.Value is string folder) || !Config.Arr("shell.allowed_roots").Exists(k => (string)k == "settings:" + pair.Key)) continue;
                var expanded = Environment.ExpandEnvironmentVariables(folder);
                var device = expanded.Length > 1 && Separator(expanded[0]) && Separator(expanded[1]) && !IsSharePath(expanded);
                if (device || IsSharePath(expanded) && !IsAllowed(expanded)) throw new KitError("denied", pair.Key + ": a network share the user has not chosen, or a device path: " + folder);
            }
        }

        // \\server\share... with a server name and a share name; \\?\ and \\.\ are device paths, not shares.
        public static bool IsSharePath(string p)
        {
            if (p == null || p.Length < 5 || !Separator(p[0]) || !Separator(p[1])) return false;
            int end = 2;
            while (end < p.Length && !Separator(p[end])) end++;
            var server = p.Substring(2, end - 2);
            if (server.Length == 0 || server == "?" || server == "." || end >= p.Length) return false;
            int share = end + 1, shareEnd = share;
            while (shareEnd < p.Length && !Separator(p[shareEnd])) shareEnd++;
            return shareEnd > share;
        }

        static bool Separator(char c) => c == '\\' || c == '/';

        // \\server\share of a share path, by its text alone; null for anything else.
        static string ShareRoot(string p)
        {
            if (!IsSharePath(p)) return null;
            var parts = p.Substring(2).Split(new[] { '\\', '/' }, 3);
            return @"\\" + parts[0] + @"\" + parts[1];
        }

        static string Normal(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var share = IsSharePath(path);
            if (!share && (path.Length < 3 || path[1] != ':' || !Separator(path[2]))) return null;
            try
            {
                var full = Path.GetFullPath(path);
                if (share) return IsSharePath(full) && full.StartsWith(@"\\", StringComparison.Ordinal) ? full.TrimEnd('\\') : null;
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException) { return null; }
        }

        // ---- the rest ----------------------------------------------------------------------------------------------
        public int ListCommands()
        {
            foreach (var line in Commands.Describe(Builder.Handlers)) Console.Out.WriteLine(line);
            return Commands.MissingHandlers(Builder.Handlers).Count == 0 ? 0 : 1;
        }

        public void SaveState()
        {
            // with more than one instance only the one holding the lock writes the run record, so a further instance's older copy
            // does not undo what the first wrote (the update record)
            if (!Primary) { Log.Write("state not saved: a further instance (shell.single_instance false)"); return; }
            try { KitStore.Write(Path.Combine(DataDir, KitData.StateFile), State); }
            // a value product code put in State that JSON cannot hold must not take the kernel's own writes down with it
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is KitJsonException) { Log.Write("state not saved: " + e.Message); }
        }

        // An off-screen run without --data used a folder of its own; it goes once the browser has let go of it.
        public void RemoveTemporaryData()
        {
            if (!temporaryData) return;
            for (int attempt = 0; attempt < 20 && Directory.Exists(DataDir); attempt++)
            {
                try { Directory.Delete(DataDir, true); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Thread.Sleep(250); }
            }
        }

        // A file that does not read stops the start with its name in the message.
        static T Reading<T>(string path, Func<T> read)
        {
            try { return read(); }
            catch (Exception e) when (e is FormatException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidCastException)
            {
                throw new KitError("internal", path + ": " + e.Message);
            }
        }

        static string Hash(string text)
        {
            uint h = 2166136261;
            foreach (char c in text) { h ^= c; h *= 16777619; }
            return h.ToString("x8", CultureInfo.InvariantCulture);
        }
    }
}
