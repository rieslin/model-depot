#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace AppBase.Kit
{
    // The reserved commands the kernel answers (design 6.8). Those this kit version does not implement answer unavailable.
    static class KitReserved
    {
        public static Task<object> Call(KitApp app, KitCall call)
        {
            var p = call.Params;
            var window = app.Window;
            switch (call.Method)
            {
                case "app.info": return Done(Info(app));
                case "app.ready": window.PageReady(); return Done(new KitJsonObject());
                case "app.quit": window.BeginInvoke((Action)(() => window.Quit("page"))); return Done(new KitJsonObject());
                case "app.relaunch": window.BeginInvoke((Action)(() => window.Quit("page", true))); return Done(new KitJsonObject());
                case "app.closeAck": window.CloseAcked(); return Done(new KitJsonObject());
                case "config.get":
                    if (!p.TryGetValue("key", out var key)) return Done(new KitJsonObject { ["config"] = KitJson.Clone(app.Config.Data) });
                    if (!KitConfig.Find(app.Config.Data, (string)key, out var section)) throw new KitError("not_found", "no configuration key " + key);
                    return Done(new KitJsonObject { ["config"] = KitJson.Clone(section) });
                case "settings.get": return Done(new KitJsonObject { ["settings"] = app.Settings.All() });
                case "settings.set":
                    app.CheckRootSettings((KitJsonObject)p["values"]);
                    window.ChangeSettings((KitJsonObject)p["values"]);
                    return Done(new KitJsonObject { ["settings"] = app.Settings.All() });
                case "shell.setChrome":
                    var backdrop = p.TryGetValue("backdrop", out var bd) ? KitWindow.CheckBackdrop(bd as string) : null;
                    window.SetChrome((string)p["scheme"], Colour(p, "ground"), Colour(p, "chrome"), Colour(p, "text"), true, backdrop);
                    return Done(new KitJsonObject { ["backdrop"] = window.Backdrop });
                case "shell.setInterfaceScale":
                    var percent = (long)p["percent"];
                    if (!app.Config.Arr("interface.scales").Exists(s => s is long l && l == percent)) throw new KitError("bad_request", "not one of interface.scales: " + percent);
                    if (app.Settings.IsDeclared("appearance.scale")) window.ChangeSettings(new KitJsonObject { ["appearance.scale"] = percent });
                    else window.ApplyScale((int)percent);
                    return Done(new KitJsonObject { ["percent"] = percent });
                case "shell.window": return Done(new KitJsonObject { ["maximized"] = window.WindowAction((string)p["action"]) });
                case "shell.openExternal": OpenExternal(app, (string)p["url"]); return Done(new KitJsonObject());
                case "shell.revealPath": RevealPath(app, (string)p["path"]); return Done(new KitJsonObject());
                case "shell.pickFolder":
                    var folder = Dialog(app, () => KitDialogs.PickFolder(window, Text(p, "title"), Start(app, p)));
                    app.AllowPath(folder);
                    return Done(new KitJsonObject { ["path"] = folder });
                case "shell.pickFile":
                    var multiple = p.TryGetValue("multiple", out var m) && m is bool b && b;
                    var files = Dialog(app, () => KitDialogs.PickFiles(window, Text(p, "title"), Start(app, p), p.TryGetValue("filters", out var f) ? f as List<object> : null, multiple));
                    foreach (var file in files) app.AllowPath(file);
                    return Done(new KitJsonObject { ["paths"] = files.ConvertAll(x => (object)x) });
                case "shell.saveFile":
                    var target = Dialog(app, () => KitDialogs.SaveFile(window, Text(p, "title"), Start(app, p), Text(p, "name"), p.TryGetValue("filters", out var sf) ? sf as List<object> : null));
                    app.AllowPath(target);
                    return Done(new KitJsonObject { ["path"] = target });
                case "shell.mediaUrl":
                    var media = (string)p["path"];
                    if (!File.Exists(media)) throw new KitError("not_found", "no file " + media);
                    return Done(new KitJsonObject { ["url"] = window.Media.Register(Path.GetFullPath(media)) });
                case "shell.notify":
                    if (app.Tray == null) throw new KitError("unavailable", "notifications need shell.tray.enabled");
                    app.Tray.Notify((string)p["title"], Text(p, "body"), Text(p, "tag") ?? "", Text(p, "icon") ?? "none", OpensWindow(p));
                    return Done(new KitJsonObject());
                case "update.check": return Updates(app).CheckAsync();
                case "update.download": return Updates(app).Download();
                case "update.apply": Updates(app).Apply(); return Done(new KitJsonObject());
                case "task.cancel":
                    // tasks the product runs itself are cancelled by its own task.cancel handler, which replaces this one
                    if (app.Engine == null || !app.Engine.Running) throw new KitError("not_found", "no task " + p["task"]);
                    return app.Engine.CallAsync("task.cancel", p);
            }
            throw new KitError("unavailable", call.Method + " is not available in this kit version");
        }

        static Task<object> Done(object result) => Task.FromResult(result);

        static KitUpdate Updates(KitApp app)
        {
            var u = app.Update ?? throw new KitError("unavailable", "this app has no updates (shell.update is null)");
            if (!u.Installed) throw new KitError("unavailable", "this copy was not installed by its installer (no installed-parts record)");
            return u;
        }

        static string Text(KitJsonObject p, string name) => p.TryGetValue(name, out var v) ? v as string : null;

        static bool OpensWindow(KitJsonObject p) => !(p.TryGetValue("open", out var v) && v is bool open && !open);

        // Where a dialog opens: the dialog looks the folder up, so a network share or device path the page names itself is
        // left out (the owner, 2026-11-27) unless it is already allowed.
        static string Start(KitApp app, KitJsonObject p)
        {
            var start = Text(p, "start");
            if (string.IsNullOrEmpty(start) || start.Length < 2 || !(start[0] == '\\' || start[0] == '/') || !(start[1] == '\\' || start[1] == '/')) return start;
            return KitApp.IsSharePath(start) && app.IsAllowed(start) ? start : null;
        }

        static KitJsonObject Info(KitApp app)
        {
            var buildPath = Path.Combine(app.Root, "build-info.json");
            var build = File.Exists(buildPath) ? KitJson.ParseObject(KitJson.ReadFileText(buildPath)) : new KitJsonObject();
            return new KitJsonObject
            {
                ["name"] = KitApp.ProductName, ["version"] = KitApp.Version, ["build"] = build, ["platform"] = "windows",
                ["locale"] = CultureInfo.CurrentUICulture.Name, ["scheme"] = KitWindow.SystemScheme(), ["dataDir"] = app.DataDir,
                ["contract"] = 1L, ["relaunched"] = app.Switches.Relaunched, ["backdrop"] = app.Window?.Backdrop ?? "none",
            };
        }

        // "#rgb" or "#rrggbb"; a missing optional colour is null.
        static Color? Colour(KitJsonObject p, string name)
        {
            if (!p.TryGetValue(name, out var v)) return null;
            var text = v as string ?? "";
            if (text.Length == 4 && text[0] == '#') text = "#" + text[1] + text[1] + text[2] + text[2] + text[3] + text[3];
            if (text.Length != 7 || text[0] != '#' || !int.TryParse(text.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                throw new KitError("bad_request", name + " is not a colour like #1a2b3c: " + v);
            return Color.FromArgb(rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, rgb & 0xFF);
        }

        // Off screen nothing opens: the action is logged (design 11, off-screen mode).
        static void OpenExternal(KitApp app, string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !app.OpensOutside(uri))
                throw new KitError("denied", "only " + string.Join(", ", app.ExternalSchemes) + " addresses open outside: " + url);
            if (app.Switches.Offscreen) { app.Log.Write("open external (off screen, not opened): " + uri.AbsoluteUri); return; }
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }

        static void RevealPath(KitApp app, string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full)) throw new KitError("not_found", "nothing at " + full);
            if (app.Switches.Offscreen) { app.Log.Write("reveal (off screen, not shown): " + full); return; }
            Process.Start("explorer.exe", "/select,\"" + full + "\"");
        }

        static T Dialog<T>(KitApp app, Func<T> show) where T : class
        {
            if (app.Switches.Offscreen) { app.Log.Write("dialog (off screen, not shown)"); throw new KitError("cancelled", "no dialogs off screen"); }
            var result = show();
            if (result == null || (result is List<string> list && list.Count == 0)) throw new KitError("cancelled", "the dialog was closed without a choice");
            return result;
        }
    }
}
