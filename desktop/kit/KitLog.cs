#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AppBase.Kit
{
    // The host's log: one file a day in <data>/logs, files older than shell.log_days removed at start.
    public sealed class KitLog
    {
        readonly string folder;
        readonly object gate = new object();

        public KitLog(string folder, int keepDays)
        {
            this.folder = folder;
            try
            {
                Directory.CreateDirectory(folder);
                var cutoff = DateTime.Now.Date.AddDays(-keepDays);
                foreach (var file in Directory.GetFiles(folder, "host-*.log"))
                    if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        public string Folder => folder;

        public void Write(string text)
        {
            var now = DateTime.Now;
            var line = now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + Environment.NewLine;
            lock (gate)
            {
                try { File.AppendAllText(Path.Combine(folder, "host-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"), line, new UTF8Encoding(false)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
        }
    }
}
