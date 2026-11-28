#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace AppBase.Kit
{
    // Starting again after an abnormal end (design 6.10); off unless the app turns it on. A second
    // process of the same program (--guard <pid>) waits for the host to end. Before every deliberate exit (quit, relaunch,
    // Windows signing out) the host writes run/exit.json with its process id and start time. When the host ends without
    // it (a crash, ended in Task Manager), the guard starts a new instance with the same switches plus --relaunched, and
    // --tray when relaunch_hidden; not while Windows is shutting down, and not once window_minutes hold max_restarts
    // relaunches already: then run/guard.json says so and the next start by hand shows a notice. Windows's own restart
    // (RegisterApplicationRestart) needs 60 seconds of running, goes through the error-report prompt and does not cover
    // ending in Task Manager (learn.microsoft.com, "Registering for Application Restart").
    static class KitGuard
    {
        // The host, once its browser is up.
        public static void Start(KitApp app)
        {
            var self = Process.GetCurrentProcess();
            var args = new List<string> { "--guard", self.Id.ToString(CultureInfo.InvariantCulture) + ":" + self.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture) };
            args.AddRange(app.Switches.All);
            if (Spawn(app.Log, args)) app.Guarded = true;
        }

        public static void WriteExit(KitApp app, string reason)
        {
            if (!app.Guarded) return;
            var self = Process.GetCurrentProcess();
            try { KitStore.Write(ExitRecord(app, self.Id), new KitJsonObject { ["pid"] = (long)self.Id, ["started"] = self.StartTime.ToFileTimeUtc(), ["reason"] = reason }); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { app.Log.Write("exit record not written: " + e.Message); }
        }

        // run/exit.json; with more than one instance (shell.single_instance false) one per process, run/exit-<pid>.json, so
        // instances ending together do not overwrite each other's record.
        static string ExitRecord(KitApp app, int pid)
        {
            var path = Path.Combine(app.DataDir, KitData.GuardExitRecord);
            if (app.SingleInstance) return path;
            return Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "-" + pid.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(path));
        }

        // A start by hand after the guard gave up: say why the app had not come back.
        public static void NoticeIfStopped(KitApp app)
        {
            if (app.Switches.Relaunched || app.Tray == null) return;
            var path = Path.Combine(app.DataDir, KitData.GuardBudgetRecord);
            var budget = KitStore.Read(path, null, out _);
            if (!budget.Remove("stopped")) return;
            try { KitStore.Write(path, budget); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { app.Log.Write("guard record not written: " + e.Message); }
            app.Log.Write("guard: stopped earlier after too many restarts; notice shown");
            app.Tray.NotifyKernel(KitData.TextGuardStopped);
        }

        internal static bool Spawn(KitLog log, IEnumerable<string> args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(KitApp.ExePath, KitEngine.CommandLine(args)) { UseShellExecute = false })?.Dispose();
                return true;
            }
            catch (Exception e) when (e is Win32Exception || e is InvalidOperationException)
            {
                log?.Write("could not start " + KitApp.ExePath + ": " + e.Message);
                return false;
            }
        }

        // The guard process: no window, no browser, outside the host's job.
        public static int Watch(KitApp app)
        {
            var c = app.Config;
            var log = new KitLog(Path.Combine(app.DataDir, KitData.LogsFolder), (int)c.Int("shell.log_days"));
            var pid = app.Switches.GuardPid;
            var started = app.Switches.GuardStarted;
            var code = "unknown (it had ended before the guard started)";
            Process host = null;
            try
            {
                host = Process.GetProcessById(pid);
                _ = host.Handle;        // kept open, so the exit code can still be read once it has ended
                if (host.StartTime.ToFileTimeUtc() != started) { host.Dispose(); host = null; }     // the id went to another process
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is Win32Exception) { host = null; }
            if (host != null)
                using (host)
                {
                    host.WaitForExit();
                    code = host.ExitCode.ToString(CultureInfo.InvariantCulture);
                }
            var exitPath = ExitRecord(app, pid);
            var record = KitStore.Read(exitPath, null, out _);
            if (record.TryGetValue("pid", out var p) && p is long rp && rp == pid && record.TryGetValue("started", out var s) && s is long rs && rs == started)
            {
                try { File.Delete(Path.GetFullPath(exitPath)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                log.Write("guard: process " + pid + " ended, exit code " + code + ", deliberate exit (" + record["reason"] + "); not started again");
                return 0;
            }
            if (KitNative.GetSystemMetrics(KitNative.SM_SHUTTINGDOWN) != 0)
            {
                log.Write("guard: process " + pid + " ended, exit code " + code + ", while Windows is shutting down; not started again");
                return 0;
            }
            var budgetPath = Path.Combine(app.DataDir, KitData.GuardBudgetRecord);
            var budget = KitStore.Read(budgetPath, null, out _);
            var now = DateTime.UtcNow;
            var recent = new List<object>();
            if (budget.TryGetValue("relaunches", out var r) && r is List<object> times)
                foreach (var t in times)
                    if (t is long ticks && now - DateTime.FromFileTimeUtc(ticks) < TimeSpan.FromMinutes(c.Int("shell.guard.window_minutes"))) recent.Add(t);
            var stop = recent.Count >= c.Int("shell.guard.max_restarts");
            if (stop) budget["stopped"] = now.ToFileTimeUtc();
            else recent.Add(now.ToFileTimeUtc());
            budget["relaunches"] = recent;
            try { KitStore.Write(budgetPath, budget); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { log.Write("guard record not written: " + e.Message); }
            if (stop)
            {
                log.Write("guard: process " + pid + " ended, exit code " + code + "; " + recent.Count + " starts within shell.guard.window_minutes already, not started again");
                return 0;
            }
            var args = app.Switches.Carried();
            if (c.Bool("shell.guard.relaunch_hidden")) args.Add("--tray");
            args.Add("--relaunched");
            Spawn(log, args);
            log.Write("guard: process " + pid + " ended, exit code " + code + ", without a deliberate exit; started again");
            return 0;
        }
    }
}
