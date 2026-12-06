#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace AppBase.Kit
{
    // The window and its browser (design 6.2: HostWindow, PageFrame, WindowPlace, WebSetup, Chrome, Scale, CloseFlow).
    sealed class KitWindow : Form
    {

        readonly KitApp app;
        internal readonly WebView2 Web = new WebView2();
        internal KitMedia Media;
        internal bool ReadyFromPage;    // app.ready came (the conformance host reads it)
        readonly bool offscreen, pageFrame, resizable;
        Size minimum;       // the least window size, in pixels (WM_GETMINMAXINFO)
        Rectangle? offscreenNormal;     // off screen and maximized: the bounds to restore
        bool offscreenMinimized;        // off screen and minimized (reported only)
        internal Size LeastSize => minimum;
        readonly Size sizeDip, leastDip;
        readonly List<Uri> origins = new List<Uri>();
        Size pageDip;
        double zoom;
        string scheme, initScript;
        Action<string> hostPage;
        bool hidden, quitting, exiting, closeAcked, navigated, firstLoad = true, initStarted, restoring;
        readonly HashSet<ulong> cancelled = new HashSet<ulong>();
        int lastSizeType;
        FormWindowState shownState = FormWindowState.Normal, lastState = FormWindowState.Normal;
        KitJsonObject chrome;
        // shell.window.backdrop: asked for (the configured value, or one set for this run) and in effect
        string backdropWanted, backdropApplied = "none";
        bool backdropNoted;

        // The values of shell.window.backdrop, in the order of the DWM_SYSTEMBACKDROP_TYPE each stands for; none stands for
        // DWMSBT_AUTO, the value of a window that never set one.
        internal static readonly string[] Backdrops = { "none", "mica", "acrylic", "tabbed" };
        static readonly int[] BackdropTypes = { 0, 2, 3, 4 };

        // Set by a host to behave as on a system without system backdrops.
        internal static bool BackdropUnavailable;

        public KitWindow(KitApp app)
        {
            this.app = app;
            app.Window = this;
            app.Bridge = new KitBridge(app);
            var c = app.Config;
            offscreen = app.Switches.Offscreen;
            pageFrame = c.Str("shell.titlebar") == "page";
            sizeDip = SizeOf(c.Arr("shell.window.size"));
            leastDip = SizeOf(c.Arr("shell.window.min_size"));
            pageDip = sizeDip;
            if (c.Bool("shell.tray.enabled")) app.Tray = new KitTray(app, Path.Combine(app.Root, c.Str("shell.icon")));
            // starting in the notification area needs an icon there to come back by
            hidden = (app.Switches.Tray || app.Switches.Autostart && c.OptBool("shell.autostart.hidden", false)) && app.Tray != null;
            zoom = ScalePercent() / 100.0;
            scheme = SystemScheme();
            origins.Add(new Uri("https://" + c.Str("shell.page.host") + "/"));
            foreach (var o in c.Arr("shell.page.origins"))
                if (o is string text && Uri.TryCreate(text, UriKind.Absolute, out var u)) origins.Add(u);

            AutoScaleMode = AutoScaleMode.None;     // the kernel scales by the screen itself (design 6.11)
            Text = app.Strings.T(c.Str("shell.window.title"));
            Icon = LoadIcon(Path.Combine(app.Root, c.Str("shell.icon")));
            // a window of fixed size keeps the sizing frame when the page draws the title bar (the frame code needs it)
            // and takes no sizing from it (FrameMessage)
            resizable = c.OptBool("shell.window.resizable", KitData.DefaultWindowResizable);
            FormBorderStyle = resizable || pageFrame ? FormBorderStyle.Sizable : FormBorderStyle.FixedSingle;
            MaximizeBox = c.Bool("shell.window.maximizable");
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = !offscreen;
            // the window shows at once in the ground colour; the browser, which paints black while it starts, only
            // once the first page has loaded
            Web.Visible = false;
            Web.Dock = DockStyle.Fill;
            Controls.Add(Web);
            backdropWanted = app.BackdropRequest ?? c.Str("shell.window.backdrop");
            chrome = InitialChrome();
            ApplyChrome();
            SystemEvents.UserPreferenceChanged += OnPreference;
        }

        // ---- showing -----------------------------------------------------------------------------------------------
        protected override void SetVisibleCore(bool value)
        {
            // with --tray the first Show from Application.Run is held back until the window is asked for
            if (value && hidden)
            {
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        protected override bool ShowWithoutActivation => offscreen;

        internal void ShowFromOutside()
        {
            hidden = false;
            if (!Visible) Show();
            if (offscreen) return;
            if (WindowState == FormWindowState.Minimized) WindowState = shownState;
            Activate();
        }

        internal void PageReady() => ReadyFromPage = true;

        // ---- size and place (96-dpi units, by the screen's real scale) ---------------------------------------------
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var at = offscreen ? Screen.PrimaryScreen.Bounds.Location : Cursor.Position;
            int dpi = KitNative.DpiAt(at);
            ApplyMinimum(dpi);
            if (!(app.Config.Bool("shell.window.remember") && RestorePlace())) PlaceFirstTime(dpi, Screen.FromPoint(at).WorkingArea);
            if (!resizable && WindowState == FormWindowState.Normal) Size = FixedSize(dpi);       // a remembered size does not apply
            if (offscreen) Location = new Point(SystemInformation.VirtualScreen.Right + KitData.OffscreenGapPx, SystemInformation.VirtualScreen.Top);
            ApplyChrome();
            app.Tray?.Refresh();        // hover text or icon product code set from another thread before the handle existed
            if (initStarted) return;    // the handle can be made again; the browser is set up once
            initStarted = true;
            BeginInvoke((Action)(async () => await InitAsync()));
        }

        int Dpi => IsHandleCreated ? (int)KitNative.GetDpiForWindow(Handle) : 96;

        int TopGrip => (int)app.Config.OptInt("shell.window.top_grip_dip", KitData.DefaultWindowTopGripDip) * Dpi / 96;    // the strip above a page-drawn title bar to resize by

        static Size SizeOf(List<object> pair) => new Size((int)(long)pair[0], (int)(long)pair[1]);

        Size FrameAt(int dpi)
        {
            int padded = KitNative.GetSystemMetricsForDpi(92 /* SM_CXPADDEDBORDER */, (uint)dpi);
            return new Size(KitNative.GetSystemMetricsForDpi(32 /* SM_CXFRAME */, (uint)dpi) + padded, KitNative.GetSystemMetricsForDpi(33 /* SM_CYFRAME */, (uint)dpi) + padded);
        }

        Size WindowSizeFor(Size dip, int dpi)
        {
            int w = (int)Math.Round(dip.Width * dpi / 96.0), h = (int)Math.Round(dip.Height * dpi / 96.0);
            if (pageFrame)
            {
                var frame = FrameAt(dpi);
                return new Size(w + 2 * frame.Width, h + frame.Height);
            }
            var r = new KitNative.RECT { Right = w, Bottom = h };
            KitNative.AdjustWindowRectExForDpi(ref r, (uint)CreateParams.Style, false, (uint)CreateParams.ExStyle, (uint)dpi);
            return new Size(r.Right - r.Left, r.Bottom - r.Top);
        }

        Size PageDipNow => new Size((int)Math.Round(ClientSize.Width * 96.0 / Dpi), (int)Math.Round(ClientSize.Height * 96.0 / Dpi));

        // shell.window.resizable false: the configured size, grown to the least size at the interface scale; it shrinks back
        // when the scale goes down, since the user cannot make the window smaller.
        Size FixedSize(int dpi)
        {
            var least = new Size((int)Math.Round(leastDip.Width * zoom), (int)Math.Round(leastDip.Height * zoom));
            return WindowSizeFor(new Size(Math.Max(sizeDip.Width, least.Width), Math.Max(sizeDip.Height, least.Height)), dpi);
        }

        // The least size grows with the interface scale (01 section 4).
        void ApplyMinimum(int dpi)
        {
            var wa = IsHandleCreated ? Screen.FromHandle(Handle).WorkingArea : Screen.PrimaryScreen.WorkingArea;
            var least = WindowSizeFor(new Size((int)Math.Round(leastDip.Width * zoom), (int)Math.Round(leastDip.Height * zoom)), dpi);
            // Not Form.MinimumSize: its setter moves the window without SWP_NOACTIVATE, which makes even a hidden or off-screen
            // window the active one and so interrupts whoever types in another program (an input method's half-typed word).
            minimum = new Size(Math.Min(least.Width, wa.Width), Math.Min(least.Height, wa.Height));
            if (Width < minimum.Width || Height < minimum.Height) Size = new Size(Math.Max(Width, minimum.Width), Math.Max(Height, minimum.Height));
        }

        static Rectangle Within(Rectangle r, Rectangle wa)
        {
            int w = Math.Min(r.Width, wa.Width), h = Math.Min(r.Height, wa.Height);
            return new Rectangle(Math.Max(wa.Left, Math.Min(r.Left, wa.Right - w)), Math.Max(wa.Top, Math.Min(r.Top, wa.Bottom - h)), w, h);
        }

        // The first start: the configured size in the middle of the screen; where it takes more than max_screen_share
        // of the screen, smaller or maximized (too_small).
        void PlaceFirstTime(int dpi, Rectangle wa)
        {
            var share = app.Config.Num("shell.window.max_screen_share");
            var room = new Size((int)(wa.Width * share), (int)(wa.Height * share));
            var size = WindowSizeFor(sizeDip, dpi);
            bool fits = size.Width <= room.Width && size.Height <= room.Height;
            bool maximize = !fits && app.Config.Str("shell.window.too_small") == "maximize";
            if (!fits) size = new Size(Math.Min(size.Width, room.Width), Math.Min(size.Height, room.Height));
            Bounds = Within(new Rectangle(wa.Left + (wa.Width - size.Width) / 2, wa.Top + (wa.Height - size.Height) / 2, size.Width, size.Height), wa);
            pageDip = PageDipNow;
            if (maximize) SetMaximized(true);
        }

        // state.json "window": the place in screen pixels and the page's size in 96-dpi units, so a change of scale while
        // the app was closed does not shrink it.
        bool RestorePlace()
        {
            if (!(app.State.TryGetValue("window", out var w) && w is KitJsonObject o)) return false;
            if (!(o.TryGetValue("x", out var x) && x is long && o.TryGetValue("y", out var y) && y is long && o.TryGetValue("width", out var wd) && wd is long
                  && o.TryGetValue("height", out var ht) && ht is long)) return false;
            var dip = new Size(Math.Max((int)(long)wd, leastDip.Width), Math.Max((int)(long)ht, leastDip.Height));
            var at = new Point((int)(long)x, (int)(long)y);
            var r = new Rectangle(at, WindowSizeFor(dip, KitNative.DpiAt(at)));
            Screen screen = null;
            foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r)) { screen = s; break; }
            if (screen == null) return false;
            pageDip = dip;
            Bounds = Within(r, screen.WorkingArea);
            if (o.TryGetValue("maximized", out var m) && m is bool max && max) WindowState = FormWindowState.Maximized;
            return true;
        }

        void SavePlace()
        {
            if (!app.Config.Bool("shell.window.remember") || offscreen) return;
            if (WindowState == FormWindowState.Normal) pageDip = PageDipNow;
            var place = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            var state = WindowState == FormWindowState.Minimized ? shownState : WindowState;
            app.State["window"] = new KitJsonObject { ["x"] = (long)place.X, ["y"] = (long)place.Y, ["width"] = (long)pageDip.Width, ["height"] = (long)pageDip.Height, ["maximized"] = state == FormWindowState.Maximized };
            app.SaveState();
        }

        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            // coming back from maximized, Windows has already set the size; WinForms would add a title bar the window lacks
            if (restoring && KitNative.GetWindowRect(Handle, out var r)) { width = r.Right - r.Left; height = r.Bottom - r.Top; }
            base.SetBoundsCore(x, y, width, height, specified);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            if (pageFrame)
            {
                var top = resizable && WindowState == FormWindowState.Normal ? TopGrip : 0;     // the strip along the top sizes the window
                if (Padding.Top != top) Padding = new Padding(0, top, 0, 0);
            }
            if (WindowState != FormWindowState.Minimized) shownState = WindowState;
            base.OnSizeChanged(e);
            if (WindowState == lastState) return;
            lastState = WindowState;
            EmitWindowState();
        }

        internal void EmitWindowState() =>
            app.Bridge.Emit("shell.windowChanged", new KitJsonObject { ["maximized"] = Maximized, ["minimized"] = Minimized });

        bool Maximized => offscreen ? offscreenNormal.HasValue : WindowState == FormWindowState.Maximized;

        // Off screen a minimize is only reported: a minimized window without a taskbar button lies on the screen's bottom
        // edge, and minimizing passes the activation on.
        bool Minimized => offscreen ? offscreenMinimized : WindowState == FormWindowState.Minimized;

        // When Windows does not say which window lost the activation: the first visible window of another program below
        // this one that is on the screen, which is the one that had it. Not a window of WebView2's own processes (they
        // belong to this program), nor a cloaked or empty one.
        IntPtr NextOnScreen()
        {
            var screen = SystemInformation.VirtualScreen;
            var self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            for (var h = KitNative.GetWindow(Handle, KitNative.GW_HWNDNEXT); h != IntPtr.Zero; h = KitNative.GetWindow(h, KitNative.GW_HWNDNEXT))
            {
                if (!KitNative.IsWindowVisible(h) || (KitNative.GetWindowLong(h, KitNative.GWL_EXSTYLE) & KitNative.WS_EX_TOOLWINDOW) != 0) continue;
                KitNative.GetWindowThreadProcessId(h, out var pid);
                if (pid == self || !KitNative.GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) continue;
                if (KitNative.DwmGetWindowAttribute(h, KitNative.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                if (IsBrowserProcess(pid)) continue;
                if (Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).IntersectsWith(screen)) return h;
            }
            return IntPtr.Zero;
        }

        static bool IsBrowserProcess(uint pid)
        {
            try { using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) return string.Equals(p.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { return false; }
        }

        // Off screen no ShowWindow(SW_MAXIMIZE) or SW_RESTORE, which make the window the active one: the window takes the
        // size of a maximized window and stays off screen; the state is reported as usual.
        void SetMaximized(bool on)
        {
            if (!offscreen) { WindowState = on ? FormWindowState.Maximized : FormWindowState.Normal; return; }
            offscreenMinimized = false;
            if (WindowState == FormWindowState.Minimized) KitNative.ShowWindow(Handle, KitNative.SW_SHOWNOACTIVATE);
            if (on != offscreenNormal.HasValue)
            {
                if (on)
                {
                    offscreenNormal = Bounds;
                    var wa = Screen.PrimaryScreen.WorkingArea;
                    Bounds = new Rectangle(Left, Top, wa.Width, wa.Height);
                }
                else
                {
                    Bounds = offscreenNormal.Value;
                    offscreenNormal = null;
                }
            }
            if (IsHandleCreated) EmitWindowState();
        }

        protected override void WndProc(ref Message m)
        {
            // Off screen the window never keeps the activation: should anything still make it active, the foreground goes
            // straight back to the window that had it, so typing there is not interrupted.
            if (offscreen && m.Msg == KitNative.WM_ACTIVATE && ((long)m.WParam & 0xFFFF) != 0)
            {
                KitNative.SetForegroundWindow(m.LParam != IntPtr.Zero ? m.LParam : NextOnScreen());
                app.Log.Write("off screen: the window was made active; the foreground went back");
            }
            if (m.Msg == KitNative.WM_GETMINMAXINFO)
            {
                base.WndProc(ref m);
                // MINMAXINFO.ptMinTrackSize; Windows applies it to dragging and to programmatic sizes alike
                Marshal.WriteInt32(m.LParam, 24, Math.Max(Marshal.ReadInt32(m.LParam, 24), minimum.Width));
                Marshal.WriteInt32(m.LParam, 28, Math.Max(Marshal.ReadInt32(m.LParam, 28), minimum.Height));
                // off screen a maximized window stays off screen too (ptMaxPosition, relative to the monitor it maximizes on)
                if (offscreen) Marshal.WriteInt32(m.LParam, 16, SystemInformation.VirtualScreen.Width + KitData.OffscreenGapPx);
                return;
            }
            if (m.Msg == KitNative.WM_DPICHANGED)
            {
                // another screen scale: take the size Windows proposes, which keeps the page's layout
                int dpi = (int)((long)m.WParam & 0xFFFF);
                var r = (KitNative.RECT)Marshal.PtrToStructure(m.LParam, typeof(KitNative.RECT));
                ApplyMinimum(dpi);
                SetBounds(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                return;
            }
            if (m.Msg == KitNative.WM_DWMCOMPOSITIONCHANGED && backdropWanted != "none")
            {
                base.WndProc(ref m);
                ApplyChrome();      // the frame extension has to be made again
                return;
            }
            if (!resizable && m.Msg == KitNative.WM_SYSCOMMAND && ((long)m.WParam & 0xFFF0) == KitNative.SC_SIZE) return;
            if (pageFrame && FrameMessage(ref m)) return;
            base.WndProc(ref m);
        }

        // titlebar "page": Windows's frame stays for resizing, its title bar goes to the page.
        bool FrameMessage(ref Message m)
        {
            switch (m.Msg)
            {
                case KitNative.WM_WINDOWPOSCHANGED:
                    var was = restoring;
                    restoring = lastSizeType != 0 && !KitNative.IsZoomed(Handle) && !KitNative.IsIconic(Handle);
                    try { base.WndProc(ref m); } finally { restoring = was; }
                    return true;
                case KitNative.WM_SIZE:
                    base.WndProc(ref m);
                    lastSizeType = m.WParam.ToInt32();
                    return true;
                case KitNative.WM_NCCALCSIZE when m.WParam != IntPtr.Zero:
                    var before = (KitNative.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(KitNative.NCCALCSIZE_PARAMS));
                    base.WndProc(ref m);
                    var after = (KitNative.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(KitNative.NCCALCSIZE_PARAMS));
                    after.rgrc0.Top = before.rgrc0.Top + (KitNative.IsZoomed(Handle) ? after.rgrc0.Left - before.rgrc0.Left : 0);
                    Marshal.StructureToPtr(after, m.LParam, false);
                    m.Result = IntPtr.Zero;
                    return true;
                case KitNative.WM_NCHITTEST:
                    base.WndProc(ref m);
                    if (!resizable)
                    {
                        var hit = m.Result.ToInt64();
                        if (hit >= KitNative.HTLEFT && hit <= KitNative.HTBOTTOMRIGHT) m.Result = (IntPtr)KitNative.HTBORDER;
                        return true;
                    }
                    if (m.Result.ToInt64() == KitNative.HTCLIENT && WindowState == FormWindowState.Normal)
                    {
                        var lp = m.LParam.ToInt64();
                        var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                        int corner = TopGrip * 4;
                        if (p.Y < TopGrip) m.Result = (IntPtr)(p.X < corner ? KitNative.HTTOPLEFT : p.X >= ClientSize.Width - corner ? KitNative.HTTOPRIGHT : KitNative.HTTOP);
                    }
                    return true;
                case KitNative.WM_NCACTIVATE:
                    m.LParam = new IntPtr(-1);      // no title bar to paint as active or inactive
                    base.WndProc(ref m);
                    return true;
                case KitNative.WM_EXITSIZEMOVE:
                    base.WndProc(ref m);
                    if (WindowState == FormWindowState.Normal) pageDip = PageDipNow;
                    return true;
            }
            return false;
        }

        // Off screen a download goes to the data folder, without the browser's download box (it comes onto the screen and
        // takes the foreground) and without anything written to the user's own Downloads folder.
        // Each download its own name in that folder: the browser makes names unique against the user's Downloads, not here.
        void OnOffscreenDownload(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            var folder = Path.Combine(app.DataDir, KitData.OffscreenDownloadsFolder);
            Directory.CreateDirectory(folder);
            var name = Path.GetFileName(e.ResultFilePath);
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            var target = Path.Combine(folder, name);
            for (int n = 1; File.Exists(target) || offscreenDownloads.Contains(target); n++)
                target = Path.Combine(folder, stem + " (" + n.ToString(CultureInfo.InvariantCulture) + ")" + extension);
            offscreenDownloads.Add(target);
            e.ResultFilePath = target;
            e.Handled = true;
            app.Log.Write("download (off screen): " + target);
        }

        readonly HashSet<string> offscreenDownloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Off screen the browser asks nobody (its question would come onto the screen): several downloads from one page
        // are allowed, any other permission (camera, notifications and the like) is refused.
        void OnOffscreenPermission(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            e.State = e.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            app.Log.Write("permission (off screen): " + e.PermissionKind + " " + e.State);
        }

        internal bool WindowAction(string action)
        {
            switch (action)
            {
                case "minimize":
                    if (!offscreen) WindowState = FormWindowState.Minimized;
                    else if (!offscreenMinimized) { offscreenMinimized = true; EmitWindowState(); }
                    break;
                case "maximize": if (MaximizeBox) SetMaximized(true); break;
                case "restore":
                    if (offscreen && offscreenMinimized) { offscreenMinimized = false; EmitWindowState(); }
                    else SetMaximized(false);
                    break;
                case "toggleMaximize":
                    if (Maximized) SetMaximized(false);
                    else if (MaximizeBox) SetMaximized(true);
                    break;
                case "close": BeginInvoke((Action)Close); break;
                default: throw new KitError("unavailable", "shell.window " + action + " is not available in this kit version");
            }
            return Maximized;
        }

        // ---- scheme, colours and scale ------------------------------------------------------------------------------
        internal static string SystemScheme()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return key?.GetValue("AppsUseLightTheme") is int v && v == 0 ? "dark" : "light";
            }
            catch (System.Security.SecurityException) { return "light"; }
        }

        // The last shell.setChrome kept in state.json, else the window colours of the theme in effect (01 section 2.4).
        KitJsonObject InitialChrome()
        {
            if (app.State.TryGetValue("chrome", out var saved) && saved is KitJsonObject kept) return kept;
            var theme = app.EffectiveTheme(scheme);
            var w = app.ThemeWindow(theme);
            var result = new KitJsonObject { ["scheme"] = app.ThemeScheme(theme) ?? scheme };
            if (w != null)
            {
                if (w.TryGetValue("ground", out var g)) result["ground"] = g;
                if (w.TryGetValue("chrome", out var ch)) result["chrome"] = ch;
                if (w.TryGetValue("chrome_text", out var t)) result["text"] = t;
            }
            return result;
        }

        Color FallbackDarkGround() =>
            Parse(new KitJsonObject { ["g"] = app.Config.Optional("shell.window.fallback_dark_ground", "string", KitData.DefaultWindowFallbackDarkGround) }, "g").Value;    // checked at start

        static Color? Parse(KitJsonObject o, string key)
        {
            if (!(o.TryGetValue(key, out var v) && v is string s && s.Length == 7 && s[0] == '#')) return null;
            return int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb) ? Color.FromArgb(rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, rgb & 0xFF) : (Color?)null;
        }

        static string Hex(Color c) => "#" + c.R.ToString("x2", CultureInfo.InvariantCulture) + c.G.ToString("x2", CultureInfo.InvariantCulture) + c.B.ToString("x2", CultureInfo.InvariantCulture);

        // backdrop: one of Backdrops for this run, null leaves it as it is (it is not kept for the next start).
        internal void SetChrome(string newScheme, Color? ground, Color? caption, Color? text, bool keep, string backdrop = null)
        {
            if (backdrop != null) backdropWanted = CheckBackdrop(backdrop);
            chrome = new KitJsonObject { ["scheme"] = newScheme };
            if (ground.HasValue) chrome["ground"] = Hex(ground.Value);
            if (caption.HasValue) chrome["chrome"] = Hex(caption.Value);
            if (text.HasValue) chrome["text"] = Hex(text.Value);
            ApplyChrome();
            if (!keep) return;
            app.State["chrome"] = KitJson.Clone(chrome);
            app.SaveState();
        }

        // The backdrop in effect: the one asked for, or none where the system has none.
        internal string Backdrop => backdropApplied;

        // KitContext.SetWindowBackdrop: for this run; null returns to shell.window.backdrop.
        internal void SetBackdrop(string kind)
        {
            backdropWanted = kind == null ? app.Config.Str("shell.window.backdrop") : CheckBackdrop(kind);
            ApplyChrome();
        }

        internal static string CheckBackdrop(string kind)
        {
            if (Array.IndexOf(Backdrops, kind) < 0) throw new KitError("bad_request", "backdrop is none, mica, acrylic or tabbed: " + kind);
            return kind;
        }

        // System backdrops need Windows 11 build 22621 and desktop composition.
        static bool BackdropPossible() =>
            !BackdropUnavailable && KitNative.WindowsBuild() >= KitNative.BackdropBuild && KitNative.DwmIsCompositionEnabled(out var on) == 0 && on != 0;

        void NoteBackdrop(string text)
        {
            if (backdropNoted) return;
            backdropNoted = true;
            app.Log.Write("backdrop: " + text + "; the window keeps its ground colour");
        }

        // The material behind the whole window, and the frame extended over the client area so that client pixels of alpha 0
        // (black, as GDI paints it) show it. none undoes both. Returns what is in effect.
        string ApplyBackdrop(string kind)
        {
            int type = BackdropTypes[Array.IndexOf(Backdrops, kind)];
            var margins = kind == "none" ? new KitNative.MARGINS() : new KitNative.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            int extended = KitNative.DwmExtendFrameIntoClientArea(Handle, ref margins);
            int set = KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
            if (kind != "none" && (extended != 0 || set != 0))
            {
                NoteBackdrop(kind + " not applied (0x" + (set != 0 ? set : extended).ToString("x8", CultureInfo.InvariantCulture) + ")");
                return ApplyBackdrop("none");
            }
            backdropApplied = kind;
            return kind;
        }

        // Ground of the window and the browser's first frame; dark mode and, with the system title bar, its colours. With a
        // backdrop in effect the window paints black and the browser is transparent, so the material shows wherever the page
        // leaves it; the ground colour stays the one used without a backdrop. Until the first page is shown the window keeps
        // its ground: an empty material, and with a page-drawn title bar the system's caption buttons, would show otherwise.
        void ApplyChrome()
        {
            var dark = (chrome["scheme"] as string) == "dark";
            var ground = Parse(chrome, "ground") ?? (dark ? FallbackDarkGround() : SystemColors.Window);
            var material = "none";
            if (backdropWanted != "none" && !firstLoad)
            {
                if (BackdropPossible()) material = backdropWanted;
                else NoteBackdrop(backdropWanted + " is not available on this system (Windows build " + KitNative.WindowsBuild().ToString(CultureInfo.InvariantCulture) + ")");
            }
            if (IsHandleCreated && (material != "none" || backdropApplied != "none"))
            {
                int dm = dark ? 1 : 0;      // the material takes its light or dark variant from this
                KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dm, sizeof(int));
                material = ApplyBackdrop(material);
            }
            var through = material != "none";
            BackColor = through ? Color.Black : ground;
            Web.DefaultBackgroundColor = through ? Color.Transparent : ground;
            if (!IsHandleCreated) return;
            int on = dark ? 1 : 0;
            KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
            if (pageFrame) return;
            if (through)
            {
                // the system title bar over the material in the scheme's colours, not in the theme's opaque ones
                int system = KitNative.DWMWA_COLOR_DEFAULT;
                KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_CAPTION_COLOR, ref system, sizeof(int));
                KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_TEXT_COLOR, ref system, sizeof(int));
                return;
            }
            var caption = Parse(chrome, "chrome") ?? Parse(chrome, "ground");
            if (caption.HasValue) { int c = ColorTranslator.ToWin32(caption.Value); KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_CAPTION_COLOR, ref c, sizeof(int)); }
            var text = Parse(chrome, "text");
            if (text.HasValue) { int c = ColorTranslator.ToWin32(text.Value); KitNative.DwmSetWindowAttribute(Handle, KitNative.DWMWA_TEXT_COLOR, ref c, sizeof(int)); }
        }

        int ScalePercent() => (int)(long)(app.SettingOr("appearance.scale", app.Config.Int("interface.scale_default")));

        internal void ApplyScale(int percent)
        {
            zoom = percent / 100.0;
            if (Web.CoreWebView2 != null) Web.ZoomFactor = zoom;
            if (!IsHandleCreated) return;
            ApplyMinimum(Dpi);
            if (!resizable && WindowState == FormWindowState.Normal) Size = FixedSize(Dpi);
            // a larger least size grows the window down and right; bring it back onto the screen (not off screen, on purpose)
            if (!offscreen && WindowState == FormWindowState.Normal) Bounds = Within(Bounds, Screen.FromHandle(Handle).WorkingArea);
        }

        void OnPreference(object sender, UserPreferenceChangedEventArgs e)
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke((Action)(() =>
            {
                var now = SystemScheme();
                if (now == scheme) return;
                scheme = now;
                _ = RegisterInitScript();
                app.Bridge.Emit("system.scheme", new KitJsonObject { ["scheme"] = scheme, ["theme"] = app.EffectiveTheme(scheme) });
            }));
        }

        // settings.set and the scale command: the kernel applies the settings it owns, then announces the change.
        internal void ChangeSettings(KitJsonObject values)
        {
            IList<string> changed;
            try { changed = app.Settings.Set(values); }
            catch (KitSettingsException e) { throw new KitError(e.Key != null ? "bad_request" : "unavailable", e.Message); }
            if (changed.Count == 0) return;
            if (changed.Contains("appearance.scale")) ApplyScale(ScalePercent());
            if (changed.Contains("general.language"))
            {
                app.LoadStrings();
                if (!app.Config.Bool("shell.window.title_from_document")) Text = app.Strings.T(app.Config.Str("shell.window.title"));
                app.Tray?.Refresh();
            }
            if (changed.Contains("general.autostart")) KitAutostart.Sync(app);
            if (changed.Contains("appearance.theme") || changed.Contains("general.language")) _ = RegisterInitScript();
            app.Bridge.Emit("settings.changed", new KitJsonObject { ["settings"] = app.Settings.All(), ["changed"] = new List<object>(changed) });
            app.Product.OnSettingsChanged(app.Context, new List<string>(changed).AsReadOnly());
        }

        // ---- the browser --------------------------------------------------------------------------------------------
        async Task InitAsync()
        {
            var c = app.Config;
            var arguments = c.Str("shell.webview.arguments");
            if (offscreen) arguments = (arguments + " " + KitData.OffscreenBrowserArguments).Trim();
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(app.DataDir, KitData.WebViewProfileFolder), new CoreWebView2EnvironmentOptions(arguments));
                await Web.EnsureCoreWebView2Async(env);
                Media = new KitMedia(app, env, Web.CoreWebView2, c.Str("shell.page.host"));
            }
            catch (WebView2RuntimeNotFoundException) { StartFailed(app.Strings.T(KitData.TextWebViewMissing), true); return; }
            catch (Exception e) when (e is COMException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException)
            {
                StartFailed(e.Message, false);
                return;
            }
            // the guard starts once the browser is up, so a start that fails is never started again; off screen only on request
            if (c.Bool("shell.guard.enabled") && !offscreen) KitGuard.Start(app);
            KitGuard.NoticeIfStopped(app);
            app.Update?.Start();
            // with more than one instance only the one holding the lock checks, downloads and installs by itself
            if (!offscreen && app.Primary) app.Update?.StartAutomatic();
            var core = Web.CoreWebView2;
            var devtools = c.Bool("shell.devtools");
            var s = core.Settings;
            s.AreDevToolsEnabled = devtools;
            // the reference values make a program, not a browser tab: no F5, Ctrl+F, Ctrl+P, autofill or pinch zoom
            s.AreBrowserAcceleratorKeysEnabled = c.OptBool("shell.webview.browser_keys", devtools);
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;     // the interface scale is the kernel's (01 section 4)
            s.IsPinchZoomEnabled = c.OptBool("shell.webview.pinch_zoom", KitData.DefaultWebViewPinchZoom);
            s.IsSwipeNavigationEnabled = c.OptBool("shell.webview.swipe_navigation", KitData.DefaultWebViewSwipeNavigation);
            s.IsGeneralAutofillEnabled = c.OptBool("shell.webview.autofill", KitData.DefaultWebViewAutofill);
            s.IsPasswordAutosaveEnabled = c.OptBool("shell.webview.password_save", KitData.DefaultWebViewPasswordSave);
            if (pageFrame) s.IsNonClientRegionSupportEnabled = true;    // the page's title bar moves the window (CSS app-region)
            core.ContextMenuRequested += OnContextMenu;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += (o, a) => { a.Handled = true; OpenOutside(a.Uri); };
            core.ContentLoading += (o, a) => app.Bridge.PageLoading();
            core.NavigationCompleted += OnNavigationCompleted;
            core.WebMessageReceived += OnMessage;
            if (offscreen)
            {
                core.DownloadStarting += OnOffscreenDownload;
                // should the browser's download box open all the same, it closes at once
                core.IsDefaultDownloadDialogOpenChanged += (o, a) => { if (core.IsDefaultDownloadDialogOpen) core.CloseDefaultDownloadDialog(); };
                core.PermissionRequested += OnOffscreenPermission;
            }
            if (c.Bool("shell.window.title_from_document"))
                core.DocumentTitleChanged += (o, a) => { if (!string.IsNullOrEmpty(core.DocumentTitle)) Text = core.DocumentTitle; };
            core.SetVirtualHostNameToFolderMapping(c.Str("shell.page.host"), Path.Combine(app.Root, c.Str("shell.page.dir")), CoreWebView2HostResourceAccessKind.Deny);
            await RegisterInitScript();     // before the first navigation, so the first page already has it
            Web.ZoomFactor = zoom;
            if (app.Engine != null && app.Engine.Eager) app.Engine.StartNow();
            await app.Product.OnStartedAsync(app.Context);
            if (!navigated) Navigate("https://" + c.Str("shell.page.host") + "/" + c.Str("shell.page.entry").TrimStart('/'));
        }

        void StartFailed(string text, bool offerRuntime)
        {
            app.Log.Write("start failed: " + text);
            if (!offscreen)
            {
                MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (offerRuntime) OpenOutside(app.Config.Str("shell.webview.runtime_download"));
            }
            app.ExitCode = KitHost.ExitStartFailed;
            exiting = true;
            Close();
        }

        // The initial values (design 3.5): window.__abHost before any page script, data-theme and lang on the root
        // element as soon as it exists.
        async Task RegisterInitScript()
        {
            var core = Web.CoreWebView2;
            if (core == null) return;
            if (initScript != null) core.RemoveScriptToExecuteOnDocumentCreated(initScript);
            var host = new KitJsonObject { ["transport"] = "webview2", ["contract"] = 1L, ["theme"] = app.EffectiveTheme(scheme), ["lang"] = app.Strings.Language };
            initScript = await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.__abHost=Object.freeze(" + KitJson.Write(host) + ");(function(){function put(){var r=document.documentElement;if(!r)return false;" +
                "r.setAttribute('data-theme',window.__abHost.theme);r.setAttribute('lang',window.__abHost.lang);return true;}" +
                "if(!put())new MutationObserver(function(_,o){if(put())o.disconnect();}).observe(document,{childList:true});})();");
        }

        bool IsAllowedOrigin(string address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
            foreach (var o in origins)
                if (string.Equals(o.Scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase) && string.Equals(o.Host, uri.Host, StringComparison.OrdinalIgnoreCase) && o.Port == uri.Port) return true;
            return false;
        }

        internal void Navigate(string url)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => Navigate(url))); return; }
            var uri = new Uri(url);
            if (!IsAllowedOrigin(url)) origins.Add(uri);
            navigated = true;
            Web.CoreWebView2.Navigate(uri.AbsoluteUri);
        }

        internal void ShowHtml(string html, Action<string> onMessage)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => ShowHtml(html, onMessage))); return; }
            hostPage = onMessage;
            navigated = true;
            Web.CoreWebView2.NavigateToString(html);
        }

        void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? "";
            if (uri == "about:blank" || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) { app.Bridge.NavigationStarting(); return; }
            if (IsAllowedOrigin(uri)) { hostPage = null; app.Bridge.NavigationStarting(); return; }
            e.Cancel = true;
            cancelled.Add(e.NavigationId);     // its completion is not a failure of the page
            OpenOutside(uri);   // links to other sites open in the system browser
        }

        void OpenOutside(string uri)
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !app.OpensOutside(u)) return;
            if (offscreen) { app.Log.Write("open external (off screen, not opened): " + u.AbsoluteUri); return; }
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception ex) { app.Log.Write("open external failed: " + ex.Message); }
        }

        void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            app.Bridge.NavigationCompleted();
            if (cancelled.Remove(e.NavigationId)) return;
            if (!e.IsSuccess && !app.Product.OnNavigationFailed(app.Context, Web.CoreWebView2.Source, e.WebErrorStatus.ToString()))
                app.Log.Write("navigation failed: " + Web.CoreWebView2.Source + " " + e.WebErrorStatus);
            if (!firstLoad) return;
            firstLoad = false;
            if (backdropWanted != "none") ApplyChrome();
            Web.Visible = true;
            if (!offscreen) Web.Focus();    // keys go to the page straight away
        }

        // The right-click menu keeps the editing entries only; with the developer tools on, all.
        void OnContextMenu(object sender, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            if (app.Config.Bool("shell.devtools")) return;
            var items = e.MenuItems;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i].Kind == CoreWebView2ContextMenuItemKind.Separator || Array.IndexOf(KitData.ContextMenuKept, items[i].Name) < 0) items.RemoveAt(i);
            if (items.Count == 0) e.Handled = true;
        }

        // Messages from the page's origins go to the bridge; those of a page the product showed itself go to the
        // product; the rest are dropped and logged.
        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            var source = e.Source ?? "";
            if (source == "about:blank" || source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (hostPage != null) hostPage(e.WebMessageAsJson);
                else app.Log.Write("bridge: message from about:blank dropped, not a registered origin");
                return;
            }
            if (!IsAllowedOrigin(source)) { app.Log.Write("bridge: message from " + source + " dropped, not a registered origin"); return; }
            app.Bridge.Receive(e);
        }

        // ---- closing (design 6.2 CloseFlow) --------------------------------------------------------------------------
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                CloseRequested();
                return;
            }
            if (!exiting)
            {
                // Windows is shutting down or signing out: the product still finishes its work, for a bounded time
                exiting = true;
                KitGuard.WriteExit(app, "shutdown");
                var hook = app.Product.OnExitAsync(app.Context);
                var until = DateTime.UtcNow.AddMilliseconds(ShutdownExitMs);
                while (!hook.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                if (hook.IsFaulted) app.Log.Write("exit hook failed: " + hook.Exception.GetBaseException().Message);
            }
            SavePlace();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.UserPreferenceChanged -= OnPreference;
            app.Tray?.Dispose();
            base.OnFormClosed(e);
        }

        internal void CloseAcked() => closeAcked = true;

        // When Windows shuts down or signs out, how long the product's exit hook may run (shell.shutdown_exit_ms).
        internal int ShutdownExitMs => (int)app.Config.OptInt("shell.shutdown_exit_ms", KitData.ShutdownExitMs);

        async void CloseRequested()
        {
            switch (app.Config.Str("shell.close"))
            {
                case "hide":
                    SavePlace();
                    Hide();
                    app.Tray.HiddenHint();
                    return;
                case "page":
                    // a page that is not connected cannot answer: ask at once
                    if (!app.Bridge.Connected) { if (!ConfirmClose()) return; break; }
                    closeAcked = false;
                    app.Bridge.Emit("app.closeRequested", new KitJsonObject { ["reason"] = "user" });
                    await Task.Delay((int)app.Config.Int("shell.close_ack_ms"));
                    if (closeAcked || quitting || IsDisposed) return;
                    if (!ConfirmClose()) return;
                    break;
            }
            Quit("user");
        }

        bool ConfirmClose()
        {
            if (offscreen) { app.Log.Write("close: the page did not answer; off screen the window closes without asking"); return true; }
            return MessageBox.Show(this, app.Strings.T(KitData.TextCloseConfirm), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        }

        // The one way out: the product may keep the window open (except on the --quit signal), then finishes its work.
        // A deliberate exit, so the guard does not start the app again.
        internal async void Quit(string reason, bool relaunch = false)
        {
            if (quitting) return;
            quitting = true;
            if (reason != "signal" && !await app.Product.OnClosingAsync(app.Context, reason)) { quitting = false; return; }
            app.Relaunch = relaunch;
            if (!relaunch) app.Update?.Leaving(reason);
            KitGuard.WriteExit(app, relaunch ? "relaunch" : reason);
            try { await app.Product.OnExitAsync(app.Context); }
            catch (Exception e) when (!(e is OutOfMemoryException)) { app.Log.Write("exit hook failed: " + e.Message); }
            exiting = true;
            Close();
        }

        Icon LoadIcon(string path)
        {
            try { return new Icon(path); }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException)
            {
                app.Log.Write("icon not loaded: " + path + ": " + e.Message);
                return null;
            }
        }
    }
}
