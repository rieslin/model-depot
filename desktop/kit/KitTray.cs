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
    // The notification-area icon (design 6.2 Tray): the menu of shell.tray.menu, built as it opens in the language of the
    // moment; the left-click action; the hint the first time the window hides; balloon notifications, which Windows 10
    // and 11 show as system notifications with the app's name, no buttons.
    sealed class KitTray : IDisposable
    {
        const int TooltipMax = 63;      // NotifyIcon.Text limit on .NET Framework
        readonly KitApp app;
        readonly NotifyIcon icon = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly List<object> items;
        readonly string tooltip, hint;
        readonly int balloonMs;
        string balloonTag;              // the tag of the shown shell.notify balloon; null for the kernel's own

        public KitTray(KitApp app, string iconPath)
        {
            this.app = app;
            var c = app.Config;
            items = c.Arr("shell.tray.menu");
            tooltip = c.Str("shell.tray.tooltip");
            hint = c.Get("shell.tray.hidden_hint", "string", true) as string;
            balloonMs = (int)c.Int("shell.tray.balloon_ms");
            var open = c.Str("shell.tray.left_click") == "open";
            try { icon.Icon = new Icon(iconPath, SystemInformation.SmallIconSize); }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException)
            {
                app.Log.Write("tray icon not loaded: " + e.Message);
                icon.Icon = SystemIcons.Application;    // an icon to come back by
            }
            menu.Opening += OnOpening;
            icon.ContextMenuStrip = menu;
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left && open) app.Window.ShowFromOutside(); };
            icon.BalloonTipClicked += (s, e) =>
            {
                app.Window.ShowFromOutside();
                if (balloonTag != null) app.Bridge.Emit("shell.notificationClicked", new KitJsonObject { ["tag"] = balloonTag });
            };
            Refresh();
            icon.Visible = !app.Switches.Offscreen;
        }

        // After a change of language.
        public void Refresh()
        {
            var text = app.Strings.T(tooltip);
            icon.Text = text.Length > TooltipMax ? text.Substring(0, TooltipMax) : text;
        }

        void OnOpening(object sender, CancelEventArgs e)
        {
            if (app.Product.ShowTrayMenu(app.Context, Cursor.Position)) { e.Cancel = true; return; }
            var old = new List<ToolStripItem>();
            foreach (ToolStripItem item in menu.Items) old.Add(item);
            menu.Items.Clear();
            foreach (var item in old) item.Dispose();
            foreach (KitJsonObject spec in items)
            {
                if (spec.ContainsKey("separator")) { menu.Items.Add(new ToolStripSeparator()); continue; }
                var entry = new ToolStripMenuItem(app.Strings.T((string)spec["label"]));
                if (spec.TryGetValue("bold", out var b) && b is bool bold && bold) entry.Font = new Font(menu.Font, FontStyle.Bold);
                entry.Click += (s, a) => Act(spec);
                menu.Items.Add(entry);
            }
            e.Cancel = menu.Items.Count == 0;
        }

        void Act(KitJsonObject spec)
        {
            switch ((string)spec["action"])
            {
                case "open": app.Window.ShowFromOutside(); break;
                case "quit": app.Window.Quit("user"); break;
                case "command": app.Bridge.CallFromHost(spec.TryGetValue("method", out var m) ? m as string : null); break;
                case "product":
                    var id = spec.TryGetValue("id", out var i) ? i as string : null;
                    if (id != null && app.Builder.TrayActions.TryGetValue(id, out var action)) action(app.Context);
                    else app.Log.Write("tray: no product action " + id);
                    break;
            }
        }

        // shell.notify and KitContext.Notify (tag not null), the kernel's own notices (tag null). Off screen only logged.
        public void Notify(string title, string body, string tag)
        {
            balloonTag = tag;
            if (app.Switches.Offscreen) { app.Log.Write("notify (off screen, not shown): " + title + " | " + body); return; }
            icon.ShowBalloonTip(balloonMs, title ?? "", string.IsNullOrEmpty(body) ? " " : body, ToolTipIcon.None);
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
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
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
