// The Model Depot setup: a window showing the setup's own page (setup\ui, in the program's own design) over WebView2,
// and the work behind it (Engine.cs). One exe for both directions:
//
//   ModelDepotSetup.exe                         installs, from the package folder it sits in (setup\ beside it)
//   ModelDepotSetup.exe /uninstall              run from <install>\uninstall: copies itself out and starts again
//   ModelDepotSetup.exe /uninstall "<install>"  removes the program files of that installation
//
// Without a window (the window's updates, app-base 04 section 4.4; shell.update.installer_args in config\defaults.json):
//
//   ModelDepotSetup.exe --silent [--open] [--parts <folder>] [--dir <install>] [--comfy <portable ComfyUI>]
//
//   --parts   install only the parts the window downloaded into this folder, as its update.json lists them; the exe
//             runs from that folder to the end (the window knows by it that the install is under way)
//   --open    open Model Depot afterwards, also when the install did not complete (the earlier version then)
//   --dir     the installation; the registered one when not given. Without --parts and with no installation there, a new
//             one goes there, beside the ComfyUI --comfy names (required then: the package carries none)
//
// Nothing is asked. A small window shows the progress without taking the focus and closes itself (SetupForm.cs; none
// when WebView2 is missing); the result is the exit code (0 done, 1 failed, 3 wrong arguments) and the log in the
// temporary folder (LogFile).
//
// The two WebView2 assemblies and its native loader are inside the exe (resources), so the package folder holds
// nothing but the setup, its data and the models folder.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace ModelDepotSetup
{
    static class Program
    {
        public static readonly string Temp = Path.Combine(Path.GetTempPath(), "ModelDepotSetup");
        static readonly string LogFile = Path.Combine(Path.GetTempPath(), "model-depot-setup.log");
        const long LogLimit = 1 << 20;      // the log is cut to its newer half beyond this

        public static void Log(string line)
        {
            try
            {
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > LogLimit)
                {
                    var text = File.ReadAllText(LogFile, Encoding.UTF8);
                    File.WriteAllText(LogFile, text.Substring(text.Length / 2), new UTF8Encoding(false));
                }
                File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " [" +
                                   Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "] " + line + "\r\n", new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [STAThread]
        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var name = new AssemblyName(e.Name).Name + ".dll";
                using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                {
                    if (res == null) return null;
                    var bytes = new byte[res.Length];
                    res.Read(bytes, 0, bytes.Length);
                    return Assembly.Load(bytes);
                }
            };

            var exe = Application.ExecutablePath;
            var exeDir = Path.GetDirectoryName(exe);
            if (Array.Exists(args, a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase))) return Silent(exeDir, args);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool uninstall = args.Length > 0 && string.Equals(args[0], "/uninstall", StringComparison.OrdinalIgnoreCase);
            string target = uninstall && args.Length > 1 ? args[1] : null;

            if (uninstall && target == null)
            {
                // run from <install>\uninstall, which is about to be removed: a copy elsewhere does the work
                var install = Path.GetDirectoryName(exeDir);
                var away = Path.Combine(Path.GetTempPath(), "ModelDepotUninstall");
                try
                {
                    if (Directory.Exists(away)) Directory.Delete(away, true);
                    Engine.CopyTree(exeDir, away);
                    Process.Start(new ProcessStartInfo(Path.Combine(away, Path.GetFileName(exe)), "/uninstall \"" + install + "\"")
                    { UseShellExecute = false, WorkingDirectory = away });
                    return 0;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Model Depot");
                    return 1;
                }
            }

            try
            {
                Directory.CreateDirectory(Temp);
                using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("WebView2Loader.dll"))
                using (var file = File.Create(Path.Combine(Temp, "WebView2Loader.dll")))
                    res.CopyTo(file);
            }
            catch (IOException) { }     // another setup window has it open: the copy there is the same

            Application.Run(new SetupForm(exeDir, target, Temp));
            return 0;
        }

        const int Done = 0, Failed = 1, WrongArguments = 3;

        static int Silent(string exeDir, string[] args)
        {
            Log("start " + string.Join(" ", args) + " from " + exeDir);
            bool open = false;
            string parts = null, dir = null, comfy = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--silent": break;
                    case "--open": open = true; break;
                    case "--parts": parts = i + 1 < args.Length ? args[++i] : ""; break;
                    case "--dir": dir = i + 1 < args.Length ? args[++i] : ""; break;
                    case "--comfy": comfy = i + 1 < args.Length ? args[++i] : ""; break;
                    default:
                        Log("unknown argument " + args[i]);
                        return WrongArguments;
                }
            }
            if (parts == "" || dir == "" || comfy == "")
            {
                Log("an argument without its value");
                return WrongArguments;
            }

            // the resources the exe carries, WebView2's loader and profile go to a folder of this run's own, never into the
            // window's updates folder
            var scratch = Path.Combine(Path.GetTempPath(), "ModelDepotSetup-" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
            var engine = new Engine(exeDir, scratch) { Log = Log };
            string install = null;
            try { install = string.IsNullOrEmpty(dir) ? Engine.RegisteredInstall() : Path.GetFullPath(dir.Trim().Trim('"')); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { Log("--dir: " + ex.Message); }
            // the package carries no ComfyUI: a new installation names the one it works with
            if (parts == null && comfy == null && install != null && !Engine.Installed(install))
            {
                Log("a new installation needs --comfy");
                return WrongArguments;
            }

            int Work(Action<Dictionary<string, object>> report)
            {
                try
                {
                    if (install == null) throw new SetupProblem("not_installed", "no --dir and no installation registered");
                    if (parts != null) engine.InstallParts(Path.GetFullPath(parts.Trim().Trim('"')), install, report);
                    else engine.InstallSilent(install, comfy, report);
                    return Done;
                }
                catch (SetupProblem p)
                {
                    Log("failed: " + p.Code + " " + p.Detail);
                    return Failed;
                }
                catch (Exception ex)
                {
                    Log("failed: " + ex);
                    return Failed;
                }
            }

            var run = new SilentRun { Work = Work, Info = engine.SilentInfo(install) };
            int code;
            try
            {
                Directory.CreateDirectory(scratch);
                using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("WebView2Loader.dll"))
                using (var file = File.Create(Path.Combine(scratch, "WebView2Loader.dll")))
                    res.CopyTo(file);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SetupForm(exeDir, null, scratch, run));
                code = run.Started ? run.Code : Work(_ => { });
            }
            catch (Exception ex)
            {
                // no window: the work all the same
                Log("no progress window: " + ex.Message);
                code = run.Started ? run.Code : Work(_ => { });
            }
            // the closed window removes its folder a little later (WebView2 holds it for a moment)
            // opened whatever the outcome: the user always gets a program back (the window then reports the failure)
            if (open && install != null)
                try { engine.OpenModelDepot(install); }
                catch (Exception ex) { Log("open failed: " + ex.Message); }
            Log("exit " + code);
            return code;
        }
    }
}
