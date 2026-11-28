#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace AppBase.Kit
{
    // The app's command list (03 section 1.5): its own commands and events, and the reserved ones it enables.
    sealed class KitCommands
    {
        static readonly KitJsonObject reserved = KitJson.ParseObject(KitData.ReservedJson);
        readonly Dictionary<string, KitJsonObject> commands = new Dictionary<string, KitJsonObject>(StringComparer.Ordinal);
        readonly HashSet<string> own = new HashSet<string>(StringComparer.Ordinal);
        public readonly HashSet<string> Events = new HashSet<string>(StringComparer.Ordinal);

        public static KitCommands Load(string path)
        {
            var list = KitJson.ParseObject(KitJson.ReadFileText(path));
            var result = new KitCommands();
            if (!(list.TryGetValue("contract", out var c) && c is long n && n == 1)) throw new KitError("internal", path + ": contract 1 expected");
            var reservedCommands = (KitJsonObject)reserved["commands"];
            var reservedEvents = (KitJsonObject)reserved["events"];
            if (list.TryGetValue("commands", out var cs) && cs is KitJsonObject mine)
                foreach (var pair in mine)
                {
                    if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    if (IsReservedDomain(pair.Key)) throw new KitError("internal", path + ": " + pair.Key + " belongs to a reserved domain; list it under reserved");
                    result.commands[pair.Key] = (KitJsonObject)pair.Value;
                    result.own.Add(pair.Key);
                }
            if (list.TryGetValue("events", out var es) && es is KitJsonObject events)
                foreach (var pair in events)
                {
                    if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    if (IsReservedDomain(pair.Key)) throw new KitError("internal", path + ": " + pair.Key + " belongs to a reserved domain; list it under reserved");
                    result.Events.Add(pair.Key);
                }
            if (list.TryGetValue("reserved", out var rs) && rs is List<object> names)
                foreach (string name in names)
                {
                    if (reservedCommands.TryGetValue(name, out var spec)) result.commands[name] = (KitJsonObject)spec;
                    else if (reservedEvents.ContainsKey(name)) result.Events.Add(name);
                    else throw new KitError("internal", path + ": " + name + " is not a reserved command or event");
                }
            return result;
        }

        public static bool IsReservedDomain(string name) => Array.IndexOf(KitData.ReservedDomains, name.Split('.')[0]) >= 0;

        public KitJsonObject Find(string method) => method != null && commands.TryGetValue(method, out var spec) ? spec : null;

        public bool IsOwn(string method) => own.Contains(method);

        // The app's side: host commands without a handler; the start stops on them.
        public List<string> MissingHandlers(Dictionary<string, Func<KitCall, Task<object>>> handlers)
        {
            var missing = new List<string>();
            foreach (var name in own)
                if (Side(commands[name]) == "host" && !handlers.ContainsKey(name)) missing.Add(name);
            return missing;
        }

        public IEnumerable<string> Describe(Dictionary<string, Func<KitCall, Task<object>>> handlers)
        {
            foreach (var pair in commands)
            {
                var side = Side(pair.Value);
                var source = handlers.ContainsKey(pair.Key) ? "product" : !own.Contains(pair.Key) ? "kernel" : side == "engine" ? "engine" : "MISSING";
                yield return pair.Key + "\t" + side + "\t" + source;
            }
        }

        public static string Side(KitJsonObject spec) => spec.TryGetValue("side", out var s) ? s as string : null;
    }

    // Messages between the page and the host (03 section 1.2, design 3.4): requests are checked against the list and
    // answered; events wait until the page's bridge.js has said hello. Everything here runs on the window's thread.
    sealed class KitBridge
    {
        readonly KitApp app;
        readonly LinkedList<string> queue = new LinkedList<string>();
        int generation;
        bool connected, loaded = true, attachedBefore;

        public KitBridge(KitApp app) { this.app = app; }

        public bool Connected => connected;

        CoreWebView2 Web => app.Window.Web.CoreWebView2;

        // A navigation the host lets through has started: events wait from now on, since the old page is leaving.
        public void NavigationStarting()
        {
            connected = false;
            loaded = false;
        }

        // A new document is loading (ContentLoading): answers to the old one are dropped, events wait for its hello.
        public void PageLoading()
        {
            generation++;
            connected = false;
            loaded = true;
        }

        // A navigation that ended without a new document (cancelled, a download) leaves the old page in place.
        public void NavigationCompleted()
        {
            if (loaded || connected) return;
            Connect();
        }

        void Connect()
        {
            connected = true;
            var waiting = new List<string>(queue);
            queue.Clear();
            foreach (var text in waiting) Post(text);
        }

        public void Receive(CoreWebView2WebMessageReceivedEventArgs e)
        {
            KitJsonObject message;
            try { message = KitJson.Parse(e.WebMessageAsJson) as KitJsonObject; }
            catch (FormatException) { message = null; }
            if (message == null) { app.Log.Write("bridge: dropped a message that is not a JSON object"); return; }
            if (message.TryGetValue("hello", out var hello))
            {
                var contract = (hello as KitJsonObject) != null && ((KitJsonObject)hello).TryGetValue("contract", out var c) ? c : null;
                if (!(contract is long n && n == 1)) app.Log.Write("bridge: the page speaks contract " + KitJson.Write(contract) + ", this host 1");
                loaded = true;
                Connect();
                // a page that replaces an earlier one (a reload, a change of language) learns the state it missed
                if (attachedBefore) { app.Window?.EmitWindowState(); app.Update?.EmitState(); }
                attachedBefore = true;
                app.Product.OnPageAttached(app.Context);
                return;
            }
            if (!message.TryGetValue("id", out var id) || !(id is long || id is double))
            {
                app.Log.Write("bridge: dropped a message without an id");
                return;
            }
            var files = new List<string>();
            if (e.AdditionalObjects != null)
                foreach (var item in e.AdditionalObjects)
                    if (item is CoreWebView2File file) files.Add(file.Path);
            message.TryGetValue("params", out var parameters);
            _ = Answer(id, message.TryGetValue("method", out var m) ? m as string : null, parameters, files, generation);
        }

        async Task Answer(object id, string method, object parameters, List<string> files, int asked)
        {
            var reply = new KitJsonObject { ["id"] = id };
            try
            {
                reply["result"] = await Call(method, parameters, files);
            }
            catch (KitError e)
            {
                reply["error"] = Error(e.Code, e.Message, e.ErrorData);
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                app.Log.Write("bridge: " + method + " failed: " + e);
                reply["error"] = Error("internal", e.Message, null);
            }
            if (asked != generation) { app.Log.Write("bridge: answer to " + method + " dropped, the page has changed"); return; }
            Post(KitJson.Write(reply));
        }

        static KitJsonObject Error(string code, string detail, object data)
        {
            var error = new KitJsonObject { ["code"] = code, ["detail"] = detail ?? "" };
            if (data != null) error["data"] = data;
            return error;
        }

        async Task<object> Call(string method, object raw, List<string> files)
        {
            var spec = app.Commands.Find(method);
            if (spec == null) throw new KitError("bad_request", "not on the command list: " + method);
            if (raw != null && !(raw is KitJsonObject)) throw new KitError("bad_request", "params must be an object");
            var parameters = (KitJsonObject)raw ?? new KitJsonObject();
            // files come from the transport only (design 7 item 28): what the page wrote there itself is not used
            if (parameters.Remove("files")) app.Log.Write("bridge: params.files from the page dropped (" + method + ")");
            var declared = spec.TryGetValue("params", out var p) ? p as KitJsonObject : null;
            if (files.Count > 0)
            {
                if (declared == null || !declared.ContainsKey("files")) throw new KitError("bad_request", method + " takes no files");
                foreach (var f in files) app.AllowPath(f);
                parameters["files"] = files.ConvertAll(f => (object)f);
            }
            if (declared != null) Check(declared, parameters);
            var call = new KitCall { Method = method, Params = parameters, Context = app.Context };
            if (app.Builder.Handlers.TryGetValue(method, out var handler)) return await handler(call) ?? new KitJsonObject();
            if (!app.Commands.IsOwn(method)) return await KitReserved.Call(app, call);
            if (app.Engine == null) throw new KitError("unavailable", method + " is an engine command and shell.engine is null");
            return await app.Engine.CallAsync(method, parameters);
        }

        // Host code calling a command through the same checks as the page (the tray's command entries).
        public async void CallFromHost(string method)
        {
            try { await Call(method, null, new List<string>()); }
            catch (Exception e) when (!(e is OutOfMemoryException)) { app.Log.Write("tray: " + method + " failed: " + e.Message); }
        }

        void Check(KitJsonObject declared, KitJsonObject parameters)
        {
            foreach (var pair in declared)
            {
                if (pair.Key.StartsWith("_", StringComparison.Ordinal) || pair.Key == "files") continue;
                var rule = (KitJsonObject)pair.Value;
                if (!parameters.TryGetValue(pair.Key, out var value))
                {
                    if (rule.TryGetValue("required", out var r) && r is bool req && req) throw new KitError("bad_request", "missing parameter " + pair.Key);
                    continue;
                }
                var type = rule.TryGetValue("type", out var t) ? t as string : "any";
                if (!Fits(type, value)) throw new KitError("bad_request", "parameter " + pair.Key + " should be " + type);
                if (rule.TryGetValue("enum", out var e) && e is List<object> allowed && !allowed.Exists(a => KitSettings.JsonEquals(a, value)))
                    throw new KitError("bad_request", "parameter " + pair.Key + " is not one of its values");
                if (rule.TryGetValue("kind", out var k) && (string)k == "path")
                {
                    var paths = value is List<object> list ? list : new List<object> { value };
                    foreach (var item in paths)
                        if (!(item is string path) || !app.IsAllowed(path)) throw new KitError("denied", "path outside the allowed places: " + item);
                }
            }
        }

        static bool Fits(string type, object value)
        {
            switch (type)
            {
                case "string": return value is string;
                case "integer": return value is long;
                case "number": return value is long || value is double;
                case "boolean": return value is bool;
                case "object": return value is KitJsonObject;
                case "array": return value is List<object>;
                default: return true;
            }
        }

        // From any thread. Events not on the list are dropped; before hello they wait, the oldest going first when the
        // queue is full.
        public void Emit(string name, object data)
        {
            var window = app.Window;
            if (window == null || window.IsDisposed) return;
            if (window.InvokeRequired) { window.BeginInvoke((Action)(() => Emit(name, data))); return; }
            if (!app.Commands.Events.Contains(name))
            {
                // a reserved event the app did not enable is simply not sent; an app event off the list is a mistake
                if (!KitCommands.IsReservedDomain(name)) app.Log.Write("bridge: event " + name + " is not on the list");
                return;
            }
            var text = KitJson.Write(new KitJsonObject { ["event"] = name, ["data"] = data ?? new KitJsonObject() });
            if (connected) { Post(text); return; }
            queue.AddLast(text);
            if (queue.Count > KitData.EventQueueLimit)
            {
                queue.RemoveFirst();
                app.Log.Write("bridge: event queue full, the oldest event dropped");
            }
        }

        void Post(string json)
        {
            try { Web?.PostWebMessageAsJson(json); }
            catch (InvalidOperationException) { }      // the browser is going away
            catch (System.Runtime.InteropServices.COMException e) { app.Log.Write("bridge: post failed: " + e.Message); }
        }
    }
}
