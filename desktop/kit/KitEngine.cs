#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AppBase.Kit
{
    // The engine child process (design 6.9, 03 section 1.8): one JSON request a line on its standard input, one answer or
    // event a line on its standard output, UTF-8 both ways. The host passes side: engine commands on without reading them.
    // Requests carry the kernel's own ids, so the page, host code and the tray never collide. The process runs hidden in
    // a job that ends with the host.
    public sealed class KitEngine
    {
        static readonly string[] engineEvents = { "task.progress", "task.done", "task.failed" };
        static readonly UTF8Encoding utf8 = new UTF8Encoding(false);
        readonly KitApp app;
        readonly string command, cwd;
        readonly List<object> args;
        readonly KitJsonObject env;
        readonly int graceMs;
        internal readonly bool Eager;
        readonly IntPtr job = KitNative.NewKillOnCloseJob();
        readonly object gate = new object();
        readonly Dictionary<long, TaskCompletionSource<object>> pending = new Dictionary<long, TaskCompletionSource<object>>();
        Process process;
        Stream input;
        Task writes = Task.CompletedTask;   // requests go out one after another, off the window's thread
        long next;

        // Every key is read at start, so a missing one stops the start (shell.schema.json).
        internal KitEngine(KitApp app)
        {
            this.app = app;
            var c = app.Config;
            command = c.Str("shell.engine.command");
            args = c.Arr("shell.engine.args");
            cwd = c.Str("shell.engine.cwd");
            env = c.Obj("shell.engine.env");
            Eager = c.Str("shell.engine.start") == "eager";
            graceMs = (int)c.Int("shell.engine.stop_grace_ms");
        }

        internal bool Running { get { lock (gate) return process != null; } }

        // The result object, or a KitError with the engine's code. Starts the engine when it is not running.
        public Task<object> CallAsync(string method, KitJsonObject parameters)
        {
            var done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (process == null) Start();
                var id = ++next;
                pending[id] = done;
                var bytes = utf8.GetBytes(KitJson.Write(new KitJsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new KitJsonObject() }) + "\n");
                var stream = input;
                // an engine busy with one request stops reading; a write that waits must not hold the window or the answers
                writes = writes.ContinueWith(_ => Send(stream, bytes, id, done), TaskScheduler.Default);
            }
            return done.Task;
        }

        void Send(Stream stream, byte[] bytes, long id, TaskCompletionSource<object> done)
        {
            try
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException)
            {
                lock (gate) pending.Remove(id);
                done.TrySetException(new KitError("internal", "the engine is not taking requests: " + e.Message));
            }
        }

        // start: eager.
        internal void StartNow()
        {
            try { lock (gate) if (process == null) Start(); }
            catch (KitError e) { app.Log.Write(e.Message); }
        }

        void Start()
        {
            Func<string, string> fill = s => s.Replace("{root}", app.Root).Replace("{data}", app.DataDir).Replace("{app}", AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'));
            var start = new ProcessStartInfo(fill(command), CommandLine(args.ConvertAll(a => fill((string)a))))
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = cwd.Length == 0 ? app.Root : fill(cwd),
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
            };
            foreach (var pair in env)
                if (!pair.Key.StartsWith("_", StringComparison.Ordinal) && pair.Value is string value) start.EnvironmentVariables[pair.Key] = fill(value);
            Process p;
            try { p = Process.Start(start); }
            catch (Exception e) when (e is Win32Exception || e is InvalidOperationException || e is IOException)
            {
                throw new KitError("unavailable", "the engine did not start: " + start.FileName + ": " + e.Message);
            }
            KitNative.AddToJob(job, p.Handle);
            process = p;
            input = p.StandardInput.BaseStream;     // UTF-8 without a byte order mark, written directly
            app.Log.Write("engine started, process " + p.Id);
            // the readers are taken here, once: the output thread disposes the process when it ends
            var output = p.StandardOutput;
            var errors = p.StandardError;
            new Thread(() => ReadOutput(p, output)) { IsBackground = true, Name = "kit-engine-out" }.Start();
            new Thread(() => ReadErrors(errors)) { IsBackground = true, Name = "kit-engine-err" }.Start();
        }

        void ReadErrors(StreamReader errors)
        {
            try
            {
                string line;
                while ((line = errors.ReadLine()) != null) app.Log.Write("engine: " + line);
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException) { }
        }

        // Until the engine ends; then the requests it left unanswered fail with internal, and the next call starts it again.
        void ReadOutput(Process p, StreamReader output)
        {
            try
            {
                string line;
                while ((line = output.ReadLine()) != null) Line(line);
            }
            catch (IOException) { }
            p.WaitForExit();
            var code = p.ExitCode;
            List<TaskCompletionSource<object>> left;
            lock (gate)
            {
                process = null;
                input = null;
                left = new List<TaskCompletionSource<object>>(pending.Values);
                pending.Clear();
            }
            app.Log.Write("engine ended, exit code " + code);
            foreach (var request in left) request.TrySetException(new KitError("internal", "the engine ended with exit code " + code + " before answering"));
            p.Dispose();
        }

        void Line(string line)
        {
            KitJsonObject message;
            try { message = KitJson.Parse(line) as KitJsonObject; }
            catch (FormatException) { message = null; }
            if (message == null) { app.Log.Write("engine output (not a message): " + line); return; }
            if (message.TryGetValue("event", out var e) && e is string name)
            {
                // of the reserved events an engine sends only those of tasks it started (kit/README.md)
                if (KitCommands.IsReservedDomain(name) && Array.IndexOf(engineEvents, name) < 0) { app.Log.Write("engine: reserved event " + name + " dropped"); return; }
                app.Bridge.Emit(name, message.TryGetValue("data", out var data) ? data : null);
                return;
            }
            TaskCompletionSource<object> done = null;
            if (message.TryGetValue("id", out var id) && id is long n)
                lock (gate) if (pending.TryGetValue(n, out done)) pending.Remove(n);
            if (done == null) { app.Log.Write("engine: answer to no request dropped: " + line); return; }
            if (message.TryGetValue("error", out var err) && err is KitJsonObject error)
                done.TrySetException(new KitError(error.TryGetValue("code", out var code) && code is string s ? s : "internal",
                    error.TryGetValue("detail", out var detail) ? detail as string : null, error.TryGetValue("data", out var d) ? d : null));
            else done.TrySetResult(message.TryGetValue("result", out var result) && result != null ? result : new KitJsonObject());
        }

        // At exit: standard input closes, the engine has stop_grace_ms to finish; the job ends whatever is left with the host.
        internal void Stop()
        {
            Process p;
            Stream i;
            lock (gate) { p = process; i = input; }
            if (p == null) return;
            try { i.Close(); }
            catch (IOException) { }
            try
            {
                if (!p.WaitForExit(graceMs)) app.Log.Write("engine still running after stop_grace_ms; it ends with the host");
            }
            catch (InvalidOperationException) { }   // it ended meanwhile
        }

        // A Windows command line from separate arguments (quotes and the backslashes before them escaped).
        internal static string CommandLine(IEnumerable<string> args)
        {
            var line = new StringBuilder();
            foreach (var a in args)
            {
                if (line.Length > 0) line.Append(' ');
                if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) { line.Append(a); continue; }
                line.Append('"');
                int slashes = 0;
                foreach (var ch in a)
                {
                    if (ch == '\\') { slashes++; continue; }
                    line.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch);
                    slashes = 0;
                }
                line.Append('\\', slashes * 2).Append('"');
            }
            return line.ToString();
        }
    }
}
