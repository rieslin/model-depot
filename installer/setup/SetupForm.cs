// The setup's window: Windows's own frame without its title bar (as the Model Depot window), a fixed size, and the
// setup's page in WebView2. The page asks for what it needs with postMessage ({id, cmd, ...}); the answer comes back
// with the same id, and the work under way reports with events ({event, ...}).
//
// For a silent run (Program.cs, --silent) the same window is small (600 x 206) and shows only the progress (the page's
// ?update view): it opens without taking the focus, cannot be closed, starts the work once the page asks for it (or after
// PageWaitMs without a page), and closes itself when the work ends. Without WebView2 the work runs with no window.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ModelDepotSetup
{
    // A silent run's work, for the small window: it reports progress and returns the exit code.
    sealed class SilentRun
    {
        public Func<Action<Dictionary<string, object>>, int> Work;
        public Dictionary<string, object> Info;     // what the page shows: lang, version
        public int Code = 1;
        public bool Started;
    }

    sealed class SetupForm : Form
    {
        const int PageWaitMs = 20000;
        // the window's ground before the page paints: the page's ground in Windows' light or dark setting (app.css)
        static readonly Color Paper = AppsDark() ? Color.FromArgb(0x22, 0x22, 0x22) : Color.FromArgb(0xd8, 0xd8, 0xd8);
        static bool AppsDark()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
        // the system's language, for the message boxes shown when the page cannot be (the page itself follows Engine's Lang)
        static bool Chinese => System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        const string Host = "setup.model-depot";

        readonly WebView2 web = new WebView2();
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 << 20 };
        readonly Engine engine;
        readonly string uninstallTarget;     // the installation to remove; null when installing
        readonly string temp;                // WebView2's loader and profile, and the resources the exe carries
        readonly SilentRun silent;           // a silent run's work; null for the setup's own steps
        readonly Size pageDip;
        CancellationTokenSource work;        // the install or removal under way
        bool closing;                        // the page agreed to close (or, silent, the work ended)

        public SetupForm(string exeDir, string uninstallTarget, string temp, SilentRun silent = null)
        {
            this.uninstallTarget = uninstallTarget;
            this.temp = temp;
            this.silent = silent;
            pageDip = silent == null ? new Size(900, 720) : new Size(600, 206);
            engine = new Engine(exeDir, temp) { Log = Program.Log };
            Text = uninstallTarget == null && silent == null ? "Model Depot Setup" : "Model Depot";
            using (var res = typeof(SetupForm).Assembly.GetManifestResourceStream("ModelDepot.ico"))
                if (res != null) Icon = new Icon(res);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Paper;
            StartPosition = Hidden ? FormStartPosition.Manual : FormStartPosition.CenterScreen;
            ShowInTaskbar = !Hidden;        // set before the window exists: changing it later makes the window again
            web.Dock = DockStyle.Fill;
            web.DefaultBackgroundColor = Paper;
            web.Visible = false;
            Controls.Add(web);
        }

        int Dpi => IsHandleCreated ? (int)Native.GetDpiForWindow(Handle) : 96;

        // For checks run while someone uses the computer (MODEL_DEPOT_SETUP_HIDDEN=1): the window opens beyond every
        // screen, without taking the focus or a taskbar button; the page is driven over WebView2's debugging port.
        static readonly bool Hidden = Environment.GetEnvironmentVariable("MODEL_DEPOT_SETUP_HIDDEN") == "1";

        protected override bool ShowWithoutActivation => Hidden || silent != null;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ClientSize = new Size(pageDip.Width * Dpi / 96, pageDip.Height * Dpi / 96);
            if (Hidden)
            {
                var all = SystemInformation.VirtualScreen;
                Location = new Point(all.Left - Width - 200, all.Top);
                return;
            }
            var area = Screen.FromHandle(Handle).WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCCALCSIZE = 0x0083, WM_NCACTIVATE = 0x0086, WM_DPICHANGED = 0x02E0;
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                // the title bar is given to the page; the thin frame and the system's corners and shadow stay
                var before = (Native.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(Native.NCCALCSIZE_PARAMS));
                base.WndProc(ref m);
                var after = (Native.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(Native.NCCALCSIZE_PARAMS));
                after.rgrc0.Top = before.rgrc0.Top;
                Marshal.StructureToPtr(after, m.LParam, false);
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_NCACTIVATE)
            {
                m.LParam = new IntPtr(-1);
                base.WndProc(ref m);
                return;
            }
            if (m.Msg == WM_DPICHANGED)
            {
                base.WndProc(ref m);
                ClientSize = new Size(pageDip.Width * Dpi / 96, pageDip.Height * Dpi / 96);
                return;
            }
            base.WndProc(ref m);
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var ui = engine.UiFolder;
            try
            {
                if (ui == null) throw new DirectoryNotFoundException("setup\\ui");
                CoreWebView2Environment.SetLoaderDllFolderPath(temp);
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(temp, "WebView2"));
                await web.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex) when (silent != null)
            {
                // a silent run goes on without its window
                Program.Log("no progress window: " + ex.Message);
                Hide();
                StartSilent();
                return;
            }
            catch (WebView2RuntimeNotFoundException)
            {
                // Windows 11 has it; an older Windows 10 may not
                var answer = MessageBox.Show(this, Chinese
                    ? "Model Depot 安装程序需要 Microsoft Edge WebView2 运行时才能显示界面。安装后请重新运行本安装程序。是否打开 Microsoft 的下载页面？"
                    : "Model Depot Setup needs the Microsoft Edge WebView2 Runtime to show its window. After installing it, run Setup again. Open Microsoft's download page?",
                    "Model Depot", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                    try { System.Diagnostics.Process.Start("https://go.microsoft.com/fwlink/p/?LinkId=2124703"); } catch { }
                Close();
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, (Chinese ? "Model Depot 安装程序无法打开窗口。" : "Model Depot Setup could not open its window.") + "\n\n" + ex.Message, "Model Depot");
                Close();
                return;
            }
            var core = web.CoreWebView2;
            core.Settings.IsNonClientRegionSupportEnabled = true;       // the page's top bar moves the window
            core.Settings.AreDevToolsEnabled = Environment.GetEnvironmentVariable("MODEL_DEPOT_DEVTOOLS") == "1";
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.SetVirtualHostNameToFolderMapping(Host, ui, CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived += OnMessage;
            core.NavigationCompleted += (s, a) => web.Visible = true;
            core.NewWindowRequested += (s, a) => a.Handled = true;
            core.Navigate("https://" + Host + "/index.html" + (silent != null ? "?update=1" : uninstallTarget == null ? "" : "?uninstall=1"));
            if (silent != null)
            {
                // a page that never asks still gets the work done
                var wait = new System.Windows.Forms.Timer { Interval = PageWaitMs };
                wait.Tick += (s, a) => { wait.Stop(); wait.Dispose(); if (!silent.Started) Program.Log("no page in the progress window"); StartSilent(); };
                wait.Start();
            }
        }

        // The silent work, once: on its own thread, its progress to the page; the window closes when it ends.
        void StartSilent()
        {
            if (silent == null || silent.Started) return;
            silent.Started = true;
            Task.Run(() =>
            {
                try { silent.Code = silent.Work(Report); }
                finally
                {
                    try { BeginInvoke((Action)(() => { closing = true; Close(); })); }
                    catch (InvalidOperationException) { }
                }
            });
        }

        // The close button, Alt+F4: the page decides (it asks before stopping an installation under way). A silent run's
        // window stays until its work ends (Windows shutting down ends it all the same).
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (silent != null && !closing && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                return;
            }
            if (!closing && e.CloseReason == CloseReason.UserClosing && web.CoreWebView2 != null)
            {
                e.Cancel = true;
                Post(new Dictionary<string, object> { { "event", "close-request" } });
                return;
            }
            work?.Cancel();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            web.Dispose();
            // What the setup put in the temporary folder (WebView2's loader and the browser's profile) and, for the
            // uninstaller, its copy of itself (Program.cs) are removed a few seconds after it has exited.
            // WebView2's browser processes can hold the profile for some seconds after the window is gone: tried again
            // every second for half a minute.
            var folders = new List<string> { temp };
            var exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (uninstallTarget != null && string.Equals(Path.GetFileName(exeDir), "ModelDepotUninstall", StringComparison.OrdinalIgnoreCase))
                folders.Add(exeDir);
            var removal = string.Join(" & ", folders.Select(f => "(if exist \"" + f + "\" rmdir /s /q \"" + f + "\" 2>nul)"));
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                    "/c for /l %i in (1,1,30) do @(ping -n 2 127.0.0.1 >nul & " + removal + ")")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
            }
            catch { }
        }

        // WebView2 may be touched on the window's own thread only: the work's reports are handed over to it.
        void Post(Dictionary<string, object> message)
        {
            var text = json.Serialize(message);
            void Send()
            {
                if (!IsDisposed && web.CoreWebView2 != null) web.CoreWebView2.PostWebMessageAsJson(text);
            }
            if (!InvokeRequired) { Send(); return; }
            try { BeginInvoke((Action)Send); }
            catch (InvalidOperationException) { }       // the window is closing
        }

        async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            object id = msg.TryGetValue("id", out var i) ? i : null;
            string cmd = msg.TryGetValue("cmd", out var c) ? c as string : null;
            var reply = new Dictionary<string, object> { { "id", id } };
            try
            {
                reply["result"] = await Run(cmd, msg);
                reply["ok"] = true;
            }
            catch (SetupProblem p)
            {
                reply["ok"] = false;
                reply["code"] = p.Code;
                reply["detail"] = p.Detail;
            }
            catch (Exception ex)
            {
                reply["ok"] = false;
                reply["code"] = "failed";
                reply["detail"] = ex.Message;
            }
            Post(reply);
        }

        static string Arg(Dictionary<string, object> msg, string key) => msg.TryGetValue(key, out var v) ? v as string ?? "" : "";

        async Task<object> Run(string cmd, Dictionary<string, object> msg)
        {
            switch (cmd)
            {
                case "info":
                    if (silent != null) return silent.Info;
                    return await Task.Run(() => uninstallTarget == null ? engine.Info() : engine.UninstallInfo(uninstallTarget));
                case "run":
                    if (silent != null && !silent.Started) Program.Log("progress window shown");
                    StartSilent();
                    return true;
                case "check":
                    return await Task.Run(() => engine.Check(Arg(msg, "install"), Arg(msg, "library"), Arg(msg, "data"), Arg(msg, "comfy")));
                case "comfy":
                    return await Task.Run(() => engine.InspectComfy(Arg(msg, "path")));
                case "list":
                    return engine.List(Arg(msg, "path"));
                case "mkdir":
                    return engine.MakeFolder(Arg(msg, "path"), Arg(msg, "name"));
                case "install":
                    return Start(t => engine.Install(Arg(msg, "install"), Arg(msg, "library"), Arg(msg, "data"), Arg(msg, "comfy"), Arg(msg, "lang"), Report, t));
                case "uninstall":
                    return Start(t => engine.Uninstall(uninstallTarget, Report, t));
                case "cancel":
                    work?.Cancel();
                    return true;
                case "open":
                    engine.OpenModelDepot(Arg(msg, "install"));
                    return true;
                case "download":
                    engine.OpenComfyDownload();
                    return true;
                case "window":
                    var action = Arg(msg, "action");
                    if (action == "min") WindowState = FormWindowState.Minimized;
                    else if (action == "close") { closing = true; Close(); }
                    return true;
            }
            throw new SetupProblem("bad_request", cmd ?? "");
        }

        // The install or removal runs on its own; its progress and its end arrive as events.
        object Start(Action<CancellationToken> job)
        {
            if (work != null) throw new SetupProblem("busy");
            work = new CancellationTokenSource();
            var token = work.Token;
            Task.Run(() =>
            {
                try
                {
                    job(token);
                    Post(new Dictionary<string, object> { { "event", "done" } });
                }
                catch (OperationCanceledException)
                {
                    Post(new Dictionary<string, object> { { "event", "cancelled" } });
                }
                catch (SetupProblem p)
                {
                    Post(new Dictionary<string, object> { { "event", "failed" }, { "code", p.Code }, { "detail", p.Detail } });
                }
                catch (Exception ex)
                {
                    Post(new Dictionary<string, object> { { "event", "failed" }, { "code", "failed" }, { "detail", ex.Message } });
                }
                finally
                {
                    work = null;
                }
            });
            return true;
        }

        void Report(Dictionary<string, object> progress)
        {
            progress["event"] = "progress";
            Post(progress);
        }
    }
}
