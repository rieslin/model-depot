using System;
using System.Runtime.InteropServices;

namespace ModelDepotSetup
{
    static class Native
    {
        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct NCCALCSIZE_PARAMS
        {
            public RECT rgrc0, rgrc1, rgrc2;
            public IntPtr lppos;
        }

        // The user's Downloads folder where Windows keeps it (it can be moved elsewhere), or null.
        public static string DownloadsFolder()
        {
            var path = IntPtr.Zero;
            try { return SHGetKnownFolderPath(FolderDownloads, 0, IntPtr.Zero, out path) == 0 ? Marshal.PtrToStringUni(path) : null; }
            catch { return null; }
            finally { if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path); }
        }

        static readonly Guid FolderDownloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");     // FOLDERID_Downloads

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

        // The file a process runs from, or null: asks with the least right, so other users' and elevated processes answer too.
        public static string ImagePath(int pid)
        {
            var h = OpenProcess(0x1000, false, pid);     // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return null;
            try
            {
                var name = new System.Text.StringBuilder(1024);
                int size = name.Capacity;
                return QueryFullProcessImageName(h, 0, name, ref size) ? name.ToString(0, size) : null;
            }
            finally { CloseHandle(h); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
    }

    // A problem the page names to the user: a code from the page's own word list, and what it concerns.
    sealed class SetupProblem : Exception
    {
        public readonly string Code;
        public readonly string Detail;

        public SetupProblem(string code, string detail = "") : base(code + " " + detail)
        {
            Code = code;
            Detail = detail ?? "";
        }
    }
}
