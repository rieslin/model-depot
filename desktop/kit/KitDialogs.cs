#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AppBase.Kit
{
    // The system's file dialogs. The folder dialog is the one Explorer uses;
    // .NET Framework's FolderBrowserDialog is the old tree. Filters: [{ "name": "Audio", "extensions": ["wav", "mp3"] }].
    static class KitDialogs
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialog { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr specs);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int place);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int result);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);

        const uint PickFolders = 0x20, ForceFileSystem = 0x40, PathMustExist = 0x800, FileSystemPath = 0x80058000;

        // The chosen folder, or null.
        public static string PickFolder(IWin32Window owner, string title, string start)
        {
            var dialog = (IFileDialog)new FileOpenDialog();
            try
            {
                dialog.GetOptions(out uint options);
                dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist);
                if (!string.IsNullOrEmpty(title)) dialog.SetTitle(title);
                var folder = ExistingFolder(start);
                if (folder != null)
                {
                    var iid = typeof(IShellItem).GUID;
                    try { SHCreateItemFromParsingName(folder, IntPtr.Zero, ref iid, out IShellItem item); dialog.SetFolder(item); }
                    catch (COMException) { }
                }
                if (dialog.Show(owner != null ? owner.Handle : IntPtr.Zero) != 0) return null;
                dialog.GetResult(out IShellItem result);
                result.GetDisplayName(FileSystemPath, out string path);
                return path;
            }
            finally { Marshal.ReleaseComObject(dialog); }
        }

        // The chosen files; empty when the dialog was closed without a choice.
        public static List<string> PickFiles(IWin32Window owner, string title, string start, List<object> filters, bool multiple)
        {
            using (var dialog = new OpenFileDialog { Multiselect = multiple, CheckFileExists = true })
            {
                Prepare(dialog, title, start, filters);
                return dialog.ShowDialog(owner) == DialogResult.OK ? new List<string>(dialog.FileNames) : new List<string>();
            }
        }

        public static string SaveFile(IWin32Window owner, string title, string start, string name, List<object> filters)
        {
            using (var dialog = new SaveFileDialog { OverwritePrompt = true, FileName = name ?? "" })
            {
                Prepare(dialog, title, start, filters);
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileName : null;
            }
        }

        static void Prepare(FileDialog dialog, string title, string start, List<object> filters)
        {
            if (!string.IsNullOrEmpty(title)) dialog.Title = title;
            var folder = ExistingFolder(start);
            if (folder != null) dialog.InitialDirectory = folder;
            var parts = new List<string>();
            foreach (var item in filters ?? new List<object>())
            {
                if (!(item is KitJsonObject f) || !(f.TryGetValue("extensions", out var e) && e is List<object> extensions)) continue;
                var patterns = extensions.ConvertAll(x => "*." + ((string)x).TrimStart('.'));
                var label = f.TryGetValue("name", out var n) ? n as string : null;
                parts.Add((label ?? string.Join(", ", patterns)) + "|" + string.Join(";", patterns));
            }
            if (parts.Count > 0) dialog.Filter = string.Join("|", parts);
        }

        static string ExistingFolder(string start)
        {
            var folder = start;
            while (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
            return string.IsNullOrEmpty(folder) ? null : folder;
        }
    }
}
