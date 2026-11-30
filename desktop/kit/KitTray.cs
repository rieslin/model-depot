#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AppBase.Kit
{
    // One entry of the kernel's tray menu as KitProduct.OnTrayMenuOpening sees it: built from shell.tray.menu, or added by
    // the product (new KitTrayItem(text, onClick), KitTrayItem.CreateSeparator()).
    public sealed class KitTrayItem
    {
        public string Id { get; }           // the entry's id in shell.tray.menu; null when it has none
        public string Action { get; }       // open, quit, command or product; null for the product's own entries and separators
        public string Method { get; }       // the command of a command entry
        public string Label { get; }        // the text key; null for the product's own entries
        public string Text { get; set; }
        public bool Enabled { get; set; } = true;
        public bool Checked { get; set; }
        public bool Visible { get; set; } = true;
        public bool Bold { get; set; }
        public bool Separator { get; }

        internal readonly KitJsonObject Spec;           // null for the product's own entries
        internal readonly Action<KitContext> OnClick;

        public KitTrayItem(string text, Action<KitContext> onClick, string id = null)
        {
            Text = text;
            OnClick = onClick;
            Id = id;
        }

        KitTrayItem(KitJsonObject spec, KitStrings strings)
        {
            Spec = spec;
            if (spec == null || spec.ContainsKey("separator")) { Separator = true; return; }
            Id = Field(spec, "id");
            Action = Field(spec, "action");
            Method = Field(spec, "method");
            Label = Field(spec, "label");
            Text = strings.T(Label);
            Bold = spec.TryGetValue("bold", out var b) && b is bool on && on;
        }

        public static KitTrayItem CreateSeparator() => new KitTrayItem((KitJsonObject)null, null);

        internal static KitTrayItem FromConfig(KitJsonObject spec, KitStrings strings) => new KitTrayItem(spec, strings);

        static string Field(KitJsonObject spec, string name) => spec.TryGetValue(name, out var v) ? v as string : null;
    }

    // The notification-area icon (design 6.2 Tray): the menu of shell.tray.menu, built as it opens in the language of the
    // moment; the left-click action; the hint the first time the window hides; balloon notifications, which Windows 10
    // and 11 show as system notifications with the app's name, no buttons. Product code may set the hover text and the
    // icon (KitContext), change the menu (KitProduct.OnTrayMenuOpening) and take clicks (KitProduct.OnTrayClick).
    sealed class KitTray : IDisposable
    {
        const int TooltipShellMax = 127;        // NOTIFYICONDATA.szTip
        const int TooltipFrameworkMax = 63;     // NotifyIcon.Text limit on .NET Framework
        static readonly string[] BalloonIcons = { "none", "info", "warning", "error" };
        readonly KitApp app;
        readonly NotifyIcon icon = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly List<object> items;
        readonly string tooltip, hint;
        readonly int balloonMs;
        readonly bool openOnClick;
        readonly Icon factoryIcon;
        readonly bool ownsFactoryIcon;      // false for the system's shared icon, which is never disposed
        Icon productIcon;                   // from KitContext.SetTrayIcon; disposed when replaced
        Tuple<string> iconApplied;          // the last KitApp.TrayIconRequest acted on
        int tooltipMax = TooltipShellMax;
        string cutLogged;
        Font bold;
        bool disposed;
        string balloonTag;                  // the tag of the shown shell.notify balloon; null for the kernel's own
        bool balloonOpen = true;

        // What the conformance host reads.
        internal string Tooltip => icon.Text;
        internal string IconFile { get; private set; }     // the product's icon in use; null for shell.icon
        internal string BalloonIcon { get; private set; } = "none";
        internal bool BalloonOpen => balloonOpen;
        internal ToolStripItemCollection MenuItems => menu.Items;

        public KitTray(KitApp app, string iconPath)
        {
            this.app = app;
            var c = app.Config;
            items = c.Arr("shell.tray.menu");
            tooltip = c.Str("shell.tray.tooltip");
            hint = c.Get("shell.tray.hidden_hint", "string", true) as string;
            balloonMs = (int)c.Int("shell.tray.balloon_ms");
            openOnClick = c.Str("shell.tray.left_click") == "open";
            try
            {
                factoryIcon = new Icon(iconPath, SystemInformation.SmallIconSize);
                ownsFactoryIcon = true;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException)
            {
                app.Log.Write("tray icon not loaded: " + e.Message);
                factoryIcon = SystemIcons.Application;      // an icon to come back by
            }
            icon.Icon = factoryIcon;
            menu.Opening += OnOpening;
            icon.ContextMenuStrip = menu;
            icon.MouseClick += (s, e) => Click(e.Button, false);
            icon.MouseDoubleClick += (s, e) => Click(e.Button, true);
            icon.BalloonTipClicked += (s, e) =>
            {
                if (balloonOpen) app.Window.ShowFromOutside();
                if (balloonTag != null) app.Bridge.Emit("shell.notificationClicked", new KitJsonObject { ["tag"] = balloonTag });
            };
            Refresh();
            icon.Visible = !app.Switches.Offscreen;
        }

        // After a change of language, when the window's handle is made, and when product code sets the hover text or the
        // icon. On the window's thread.
        public void Refresh()
        {
            if (disposed) return;
            SetTooltip(app.TrayTooltip ?? app.Strings.T(tooltip));
            var request = app.TrayIconRequest;
            if (request == iconApplied) return;
            iconApplied = request;
            ApplyIcon(request.Item1);
        }

        void SetTooltip(string text)
        {
            var shown = Cut(text, tooltipMax);
            try { icon.Text = shown; }
            catch (ArgumentOutOfRangeException)
            {
                tooltipMax = TooltipFrameworkMax;
                shown = Cut(text, tooltipMax);
                icon.Text = shown;
            }
            if (shown.Length < text.Length && cutLogged != text)
            {
                cutLogged = text;
                app.Log.Write("tray tooltip cut to " + shown.Length + " characters: " + text);
            }
        }

        static string Cut(string text, int max)
        {
            if (text.Length <= max) return text;
            return text.Substring(0, char.IsHighSurrogate(text[max - 1]) ? max - 1 : max);
        }

        // null: shell.icon again. A file that does not load leaves the icon as it is.
        void ApplyIcon(string path)
        {
            if (path == null)
            {
                icon.Icon = factoryIcon;
                productIcon?.Dispose();
                productIcon = null;
                IconFile = null;
                return;
            }
            string full;
            Icon loaded;
            try
            {
                full = Path.GetFullPath(Path.Combine(app.Root, path));
                loaded = new Icon(full, SystemInformation.SmallIconSize);
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException || e is NotSupportedException
                                      || e is Win32Exception)
            {
                app.Log.Write("tray icon not changed: " + path + ": " + e.Message);
                return;
            }
            var old = productIcon;
            icon.Icon = loaded;
            productIcon = loaded;
            old?.Dispose();
            IconFile = full;
        }

        // A click on the icon; the right button also opens the menu, by itself.
        internal void Click(MouseButtons button, bool doubleClick)
        {
            if (disposed || app.Product.OnTrayClick(app.Context, button, doubleClick)) return;
            if (button == MouseButtons.Left && !doubleClick && openOnClick) app.Window.ShowFromOutside();
        }

        void OnOpening(object sender, CancelEventArgs e)
        {
            if (app.Product.ShowTrayMenu(app.Context, Cursor.Position)) { e.Cancel = true; return; }
            BuildMenu();
            e.Cancel = menu.Items.Count == 0;
        }

        // The kernel's menu: the entries of shell.tray.menu as OnTrayMenuOpening leaves them. Separators are tidied only
        // when the product hid, added or removed entries, so an untouched menu shows exactly as configured.
        internal void BuildMenu()
        {
            var list = new List<KitTrayItem>();
            foreach (KitJsonObject spec in items) list.Add(KitTrayItem.FromConfig(spec, app.Strings));
            var configured = new List<KitTrayItem>(list);
            app.Product.OnTrayMenuOpening(app.Context, list);
            var tidy = list.Count != configured.Count;
            for (int i = 0; i < list.Count && !tidy; i++) tidy = list[i] != configured[i] || list[i] == null || !list[i].Visible;
            var old = new List<ToolStripItem>();
            foreach (ToolStripItem item in menu.Items) old.Add(item);
            menu.Items.Clear();
            foreach (var item in old) item.Dispose();
            foreach (var item in list)
            {
                if (item == null || !item.Visible) continue;
                if (item.Separator)
                {
                    if (!tidy || menu.Items.Count > 0 && !(menu.Items[menu.Items.Count - 1] is ToolStripSeparator)) menu.Items.Add(new ToolStripSeparator());
                    continue;
                }
                var entry = new ToolStripMenuItem(item.Text ?? "") { Enabled = item.Enabled, Checked = item.Checked };
                if (item.Bold) entry.Font = bold ?? (bold = new Font(menu.Font, FontStyle.Bold));
                var chosen = item;
                entry.Click += (s, a) => Act(chosen);
                menu.Items.Add(entry);
            }
            while (tidy && menu.Items.Count > 0 && menu.Items[menu.Items.Count - 1] is ToolStripSeparator)
            {
                var last = menu.Items[menu.Items.Count - 1];
                menu.Items.Remove(last);
                last.Dispose();
            }
        }

        void Act(KitTrayItem item)
        {
            if (item.OnClick != null) { item.OnClick(app.Context); return; }
            if (item.Spec == null) return;
            switch (item.Action)
            {
                case "open": app.Window.ShowFromOutside(); break;
                case "quit": app.Window.Quit("user"); break;
                case "command": app.Bridge.CallFromHost(item.Method); break;
                case "product":
                    if (item.Id != null && app.Builder.TrayActions.TryGetValue(item.Id, out var action)) action(app.Context);
                    else app.Log.Write("tray: no product action " + item.Id);
                    break;
            }
        }

        public static bool IsBalloonIcon(string name) => Array.IndexOf(BalloonIcons, name) >= 0;

        static ToolTipIcon BalloonIconOf(string name)
        {
            switch (name)
            {
                case "info": return ToolTipIcon.Info;
                case "warning": return ToolTipIcon.Warning;
                case "error": return ToolTipIcon.Error;
                default: return ToolTipIcon.None;
            }
        }

        // shell.notify and KitContext.Notify (tag not null), the kernel's own notices (tag null). icon: none, info, warning,
        // error; open: a click on the notification opens the window. Off screen only logged.
        public void Notify(string title, string body, string tag, string iconName = "none", bool open = true)
        {
            balloonTag = tag;
            balloonOpen = open;
            BalloonIcon = iconName ?? "none";
            if (app.Switches.Offscreen)
            {
                app.Log.Write("notify (off screen, not shown): " + title + " | " + body + " | icon " + BalloonIcon + (open ? "" : ", does not open the window"));
                return;
            }
            icon.ShowBalloonTip(balloonMs, title ?? "", string.IsNullOrEmpty(body) ? " " : body, BalloonIconOf(BalloonIcon));
        }

        public void NotifyKernel(string textKey) => Notify(app.Strings.T(app.Config.Str("shell.window.title")), app.Strings.T(textKey), null);

        // The first time the window goes to the notification area, say where it went; kept in state.json.
        public void HiddenHint()
        {
            if (hint == null || app.State.TryGetValue("tray_hint", out var shown) && shown is bool told && told) return;
            NotifyKernel(hint);
            app.State["tray_hint"] = true;
            app.SaveState();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            bold?.Dispose();
            productIcon?.Dispose();
            if (ownsFactoryIcon) factoryIcon.Dispose();
        }
    }

    // Sign-in start (design 6.2 Autostart): the current user's Run entry, "<exe>" --autostart; nothing system-wide is
    // touched; applied at start and on change.
    static class KitAutostart
    {
        // Off screen, without shell.autostart.available or the setting general.autostart, or when settings.json could not
        // be read, the entry is left as it is.
        public static void Sync(KitApp app)
        {
            if (app.Switches.Offscreen || !app.Config.Bool("shell.autostart.available") || !app.Settings.IsDeclared("general.autostart") || !app.Settings.Writable) return;
            Apply(KitData.AutostartKey, KitApp.ProductName, app.Settings.Get("general.autostart") is bool on && on, "\"" + KitApp.ExePath + "\" --autostart", app.Log);
        }

        internal static void Apply(string keyPath, string name, bool on, string command, KitLog log)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (on) { if (key.GetValue(name) as string != command) key.SetValue(name, command); }
                    else if (key.GetValue(name) != null) key.DeleteValue(name);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException)
            {
                log?.Write("autostart entry not changed: " + e.Message);
            }
        }
    }
}
