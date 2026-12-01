#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AppBase.Kit
{
    // An error with a code the page receives as it is (03 section 1.4): common codes, or app codes with a domain prefix.
    public sealed class KitError : Exception
    {
        public readonly string Code;
        public readonly object ErrorData;

        public KitError(string code, string detail = null, object data = null) : base(detail ?? code)
        {
            Code = code;
            ErrorData = data;
        }
    }

    // One command call as a handler sees it.
    public sealed class KitCall
    {
        public string Method { get; internal set; }
        public KitJsonObject Params { get; internal set; }
        public KitContext Context { get; internal set; }

        public object Param(string name) => Params.TryGetValue(name, out var v) ? v : null;
    }

    // What the product registers at start: handlers of its side: host commands. A handler for a reserved command
    // replaces the kernel's (the conformance host does so for actions with outside effects).
    public sealed class KitBuilder
    {
        internal readonly Dictionary<string, Func<KitCall, Task<object>>> Handlers = new Dictionary<string, Func<KitCall, Task<object>>>(StringComparer.Ordinal);

        public void Handle(string method, Func<KitCall, object> handler) => Handlers[method] = c => Task.FromResult(handler(c));

        public void HandleAsync(string method, Func<KitCall, Task<object>> handler) => Handlers[method] = handler;

        // A tray menu entry { "action": "product", "id": … }.
        internal readonly Dictionary<string, Action<KitContext>> TrayActions = new Dictionary<string, Action<KitContext>>(StringComparer.Ordinal);

        public void TrayAction(string id, Action<KitContext> action) => TrayActions[id] = action;
    }

    // The app's own code (design 6.4). Every hook has an empty default, so a kit version that adds one breaks no app.
    public abstract class KitProduct
    {
        // The folder holding config/, strings/ and the page; the program's folder unless the product says otherwise.
        public virtual string ResolveRoot(string exeDir) => exeDir;

        public virtual void Configure(KitBuilder builder) { }

        // The window and browser are ready, before the first navigation. The kernel then opens the page entry unless
        // the product navigated or showed a page of its own.
        public virtual Task OnStartedAsync(KitContext context) => Task.CompletedTask;

        public virtual void OnPageAttached(KitContext context) { }

        // True when the product handled the failure (showed its own page, or the navigation was a download).
        public virtual bool OnNavigationFailed(KitContext context, string uri, string status) => false;

        // reason: user (the window or the tray), page (app.quit), product (KitContext.Quit), update (update.apply: the product
        // may ask its own question before installing). False keeps the window open.
        public virtual Task<bool> OnClosingAsync(KitContext context, string reason) => Task.FromResult(true);

        public virtual Task OnExitAsync(KitContext context) => Task.CompletedTask;

        // Started at sign-in (--autostart): once settings, log and engine are there, before the window. False ends the run
        // at once.
        public virtual bool OnAutostart(KitContext context) => true;

        // True when the product shows a tray menu of its own at this point; the kernel's menu then stays closed.
        public virtual bool ShowTrayMenu(KitContext context, System.Drawing.Point at) => false;

        // The kernel's tray menu is opening (ShowTrayMenu returned false) with the entries of shell.tray.menu in the
        // language of the moment. Change them or add the product's own; hidden entries are left out, and separators left
        // at an end or next to each other are dropped.
        public virtual void OnTrayMenuOpening(KitContext context, IList<KitTrayItem> items) { }

        // A click on the tray icon; a double click arrives after its single click. True when the product handled it: the
        // kernel then skips shell.tray.left_click. The right button opens the menu either way.
        public virtual bool OnTrayClick(KitContext context, MouseButtons button, bool doubleClick) => false;

        // Settings were changed and applied (settings.set, shell.setInterfaceScale, KitContext.SetSettings): on the window's
        // thread, right after settings.changed. Before the window exists (SetSettings in OnAutostart) on the calling thread.
        public virtual void OnSettingsChanged(KitContext context, IList<string> changed) { }
    }

    public static class KitHost
    {
        public const int ExitStartFailed = 2, ExitCrashed = 3;

        [STAThread]
        public static int Run(string[] args, KitProduct product)
        {
#if NETCOREAPP
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
#endif
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var switches = new KitSwitches(args);
            KitApp app;
            try { app = KitApp.Configure(switches, product); }
            catch (Exception e) when (e is KitConfigException || e is KitStringsException || e is KitSettingsException || e is IOException
                                      || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException || e is KitError)
            {
                Report(switches, null, e.Message);
                return ExitStartFailed;
            }
            if (switches.ListCommands) return app.ListCommands();
            if (switches.GuardPid != 0) return KitGuard.Watch(app);

            var single = app.SingleInstance;
            using (var mutex = new Mutex(true, app.InstanceName, out bool first))
            {
                if (switches.Quit && !single)
                {
                    // shell.single_instance false: every running instance holds the quit signal open until it has ended
                    if (first) mutex.ReleaseMutex();
                    QuitAll(app.InstanceName + ".quit", app.QuitWaitMs);
                    return 0;
                }
                if (!first && single)
                {
                    if (switches.Quit)
                    {
                        Signal(app.InstanceName + ".quit");
                        try { mutex.WaitOne(app.QuitWaitMs); } catch (AbandonedMutexException) { }
                    }
                    else Signal(app.InstanceName + ".show");
                    return 0;
                }
                if (switches.Quit) return 0;
                app.Primary = first;
                try { app.Open(); }
                catch (Exception e) when (e is KitConfigException || e is KitStringsException || e is KitSettingsException || e is IOException
                                          || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException || e is KitError)
                {
                    Report(switches, app.Log, e.Message);
                    return ExitStartFailed;
                }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Crash(app, e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash(app, e.ExceptionObject as Exception);
                if (switches.Autostart && !product.OnAutostart(app.Context))
                {
                    app.Log.Write("autostart: the product ends this run");
                    return 0;
                }
                using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, app.InstanceName + ".show"))
                using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, app.InstanceName + ".quit"))
                {
                    var window = new KitWindow(app);
                    new Thread(() => Listen(window, show, quit)) { IsBackground = true, Name = "kit-signals" }.Start();
                    Application.Run(window);
                }
                app.Engine?.Stop();
                app.Log.Write("exit " + app.ExitCode);
                GC.KeepAlive(mutex);
            }
            // app.relaunch and an installer: the lock is free now, so neither takes this one for a running copy
            if (app.Relaunch) KitGuard.Spawn(app.Log, switches.Carried());
            else if (app.Update != null && app.Update.Installing) app.Update.Launch();
            app.RemoveTemporaryData();
            return app.ExitCode;
        }

        // A start error: a dialog for the user; off screen nothing appears, the text goes to the log and standard error.
        static void Report(KitSwitches switches, KitLog log, string text)
        {
            log?.Write("start failed: " + text);
            if (switches.Offscreen)
            {
                try { Console.Error.WriteLine("start failed: " + text); } catch (IOException) { }
                return;
            }
            MessageBox.Show(text, AppDomain.CurrentDomain.FriendlyName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        static void Crash(KitApp app, Exception e)
        {
            app.Log.Write("crash: " + e);
            Environment.Exit(ExitCrashed);
        }

        static void Signal(string name)
        {
            KitNative.AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            try
            {
                using (var signal = EventWaitHandle.OpenExisting(name)) signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }   // the other one is just starting or closing
        }

        // Each set wakes one instance; one that has taken it holds the signal open until it ends, so the loop stops once no
        // instance is left, or after shell.quit_wait_ms as a single --quit does.
        static void QuitAll(string name, int waitMs)
        {
            var until = DateTime.UtcNow.AddMilliseconds(waitMs);
            while (DateTime.UtcNow < until)
            {
                try
                {
                    using (var signal = EventWaitHandle.OpenExisting(name)) signal.Set();
                }
                catch (WaitHandleCannotBeOpenedException) { return; }
                Thread.Sleep(200);
            }
        }

        static void Listen(KitWindow window, WaitHandle show, WaitHandle quit)
        {
            var handles = new[] { show, quit };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles);
                try
                {
                    if (which == 0) window.BeginInvoke((Action)(() => window.ShowFromOutside()));
                    else { window.BeginInvoke((Action)(() => window.Quit("signal"))); return; }
                }
                catch (InvalidOperationException) { return; }   // the window is gone
            }
        }
    }

    // The kernel's switches (design 6.3); any other argument is the product's.
    sealed class KitSwitches
    {
        public readonly string[] All;
        public readonly bool Tray, Autostart, Offscreen, Quit, ListCommands, Relaunched;
        public readonly string Data;
        public readonly int GuardPid;       // --guard <pid>:<start time>: this process is the guard of that host
        public readonly long GuardStarted;

        public KitSwitches(string[] args)
        {
            All = args ?? new string[0];
            for (int i = 0; i < All.Length; i++)
            {
                switch (All[i].ToLowerInvariant())
                {
                    case "--tray": Tray = true; break;
                    case "--autostart": Autostart = true; break;
                    case "--offscreen": Offscreen = true; break;
                    case "--quit": Quit = true; break;
                    case "--list-commands": ListCommands = true; break;
                    case "--relaunched": Relaunched = true; break;
                    case "--data": if (i + 1 < All.Length) Data = All[++i]; break;
                    case "--guard":
                        var parts = i + 1 < All.Length ? All[++i].Split(':') : new string[0];
                        if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out GuardStarted))
                            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out GuardPid);
                        break;
                }
            }
        }

        // The switches a new instance gets: these, without those that only said how this run began (design 11).
        public List<string> Carried()
        {
            var kept = new List<string>();
            for (int i = 0; i < All.Length; i++)
            {
                var a = All[i].ToLowerInvariant();
                if (a == "--guard") i++;
                else if (a != "--tray" && a != "--autostart" && a != "--relaunched") kept.Add(All[i]);
            }
            return kept;
        }
    }

    // What the product's code may use (design 6.4).
    public sealed class KitContext
    {
        readonly KitApp app;

        internal KitContext(KitApp app) { this.app = app; }

        internal KitApp App => app;

        public KitConfig Config => app.Config;
        public KitSettings Settings => app.Settings;
        public KitStrings Strings => app.Strings;
        public KitLog Log => app.Log;
        public string Root => app.Root;
        public string DataDir => app.DataDir;
        public IReadOnlyList<string> Args => app.Switches.All;
        public bool Offscreen => app.Switches.Offscreen;
        public Form Window => app.Window;
        public Microsoft.Web.WebView2.Core.CoreWebView2 Web => app.Window?.Web.CoreWebView2;

        // Host code calling the engine (a scheduled job, for example); null when shell.engine is null.
        public KitEngine Engine => app.Engine;

        public void Emit(string eventName, object data) => app.Bridge.Emit(eventName, data);
        public void ShowWindow() => app.Window.BeginInvoke((Action)(() => app.Window.ShowFromOutside()));

        // A system notification (a tray balloon) with icon none, info, warning or error. Clicking it sends
        // shell.notificationClicked with tag, and opens the window unless open is false.
        public void Notify(string title, string body, string tag = "", string icon = "none", bool open = true)
        {
            var kind = icon ?? "none";
            if (!KitTray.IsBalloonIcon(kind)) throw new KitError("bad_request", "icon is none, info, warning or error: " + icon);
            app.Window.BeginInvoke((Action)(() =>
            {
                if (app.Tray != null) app.Tray.Notify(title, body, tag ?? "", kind, open);
                else app.Log.Write("notify without a tray (shell.tray.enabled is false): " + title);
            }));
        }

        // The tray icon's hover text, plain text; null or empty: shell.tray.tooltip in the language of the moment again.
        // Text longer than the system shows is cut (127 characters, 63 where the framework takes no more). From any
        // thread, also before the window exists.
        public void SetTrayTooltip(string text)
        {
            if (!TrayEnabled("tooltip")) return;
            app.TrayTooltip = string.IsNullOrEmpty(text) ? null : text;
            OnTray();
        }

        // The tray icon: a .ico file, absolute or relative to Root; null or empty: shell.icon again. A file that does not
        // load is logged and the icon stays. Threads as SetTrayTooltip.
        public void SetTrayIcon(string path)
        {
            if (!TrayEnabled("icon")) return;
            app.TrayIconRequest = Tuple.Create(string.IsNullOrEmpty(path) ? null : path);
            OnTray();
        }

        bool TrayEnabled(string what)
        {
            if (app.Config.Bool("shell.tray.enabled")) return true;
            app.Log?.Write("tray " + what + " not set: shell.tray.enabled is false");
            return false;
        }

        // Without a window handle yet the tray picks the values up when the handle is made (KitWindow.OnHandleCreated).
        void OnTray()
        {
            var window = app.Window;
            if (window == null || window.IsDisposed || !window.IsHandleCreated) return;
            if (!window.InvokeRequired) { app.Tray?.Refresh(); return; }
            try { window.BeginInvoke((Action)(() => app.Tray?.Refresh())); }
            catch (InvalidOperationException) { }   // the window is closing
        }

        public void Quit() => app.Window.BeginInvoke((Action)(() => app.Window.Quit("product")));

        // The system material behind the window for this run, as shell.window.backdrop: none, mica, acrylic or tabbed; null
        // returns to the configured value. Another value throws KitError. From another thread it waits until the window's
        // thread has applied it; before the window exists it applies when the window is made.
        public void SetWindowBackdrop(string kind)
        {
            if (kind != null) KitWindow.CheckBackdrop(kind);
            var window = app.Window;
            if (window == null) app.BackdropRequest = kind;
            else if (window.InvokeRequired) window.Invoke((Action)(() => window.SetBackdrop(kind)));
            else window.SetBackdrop(kind);
        }

        // The backdrop in effect: none where the system has none, and until the window exists.
        public string WindowBackdrop => app.Window?.Backdrop ?? "none";

        // Opens an address and lets its origin call the host (a local back end, for example).
        public void Navigate(string url) => app.Window.Navigate(url);

        // A page of the host's own (loading, start, failure). Its messages go to onMessage, not to the commands.
        public void ShowHtml(string html, Action<string> onMessage) => app.Window.ShowHtml(html, onMessage);

        public Task<string> ExecuteScriptAsync(string script) => app.Window.Web.CoreWebView2.ExecuteScriptAsync(script);

        public async Task CaptureAsync(string pngPath)
        {
            using (var file = File.Create(pngPath))
                await app.Window.Web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, file);
        }

        // A path the page may name from now on (03 section 1.6); dialogs and dropped files call this themselves.
        public void AllowPath(string path) => app.AllowPath(path);

        // The kernel's run record (state.json), for migrating an older version's records; the kernel's own keys are listed
        // in kit/README.md. Use it on the window's thread; SaveState writes it now (the kernel also writes it on exit).
        public KitJsonObject State => app.State;
        public void SaveState() => app.SaveState();

        // Changes settings as the page's settings.set does: checked against the declarations, applied (scale, language,
        // theme, autostart) and announced with settings.changed. A value that does not fit throws KitError. From another
        // thread it waits until the window's thread has applied it. Before the window exists (OnAutostart) the language
        // and the Run entry are applied here; scale and theme are read when the window is built; OnSettingsChanged runs
        // on the calling thread.
        public void SetSettings(KitJsonObject values)
        {
            var window = app.Window;
            if (window == null)
            {
                IList<string> changed;
                try { changed = app.Settings.Set(values); }
                catch (KitSettingsException e) { throw new KitError(e.Key != null ? "bad_request" : "unavailable", e.Message); }
                if (changed.Contains("general.language")) app.LoadStrings();
                if (changed.Contains("general.autostart")) KitAutostart.Sync(app);
                if (changed.Count > 0) app.Product.OnSettingsChanged(this, new List<string>(changed).AsReadOnly());
            }
            else if (window.InvokeRequired) window.Invoke((Action)(() => window.ChangeSettings(values)));
            else window.ChangeSettings(values);
        }
    }
}
