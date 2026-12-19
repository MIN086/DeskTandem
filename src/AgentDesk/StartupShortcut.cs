using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

// WScript.Shell loses characters outside the Windows ANSI code page, even in the .lnk file name.
internal static class StartupShortcut
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint findData, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription(nint buffer, int length);
        void SetDescription(nint description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation(nint path, int length, out int index);
        void SetIconLocation(nint path, int index);
        void SetRelativePath(nint path, uint reserved);
        void Resolve(nint owner, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    internal static ProcessStartInfo Read(string path)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new StringBuilder(32768);
            var args = new StringBuilder(32768);
            var working = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, 0, 0);
            link.GetArguments(args, args.Capacity);
            link.GetWorkingDirectory(working, working.Capacity);
            link.GetShowCmd(out int show);
            return new ProcessStartInfo(target.ToString(), args.ToString())
            {
                WorkingDirectory = working.ToString(),
                WindowStyle = show switch
                {
                    3 => ProcessWindowStyle.Maximized, 7 => ProcessWindowStyle.Minimized, _ => ProcessWindowStyle.Normal
                }
            };
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    internal static void Write(string path, string target, string arguments, string? workingDirectory = null)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(target);
            link.SetArguments(arguments);
            if (workingDirectory != null) link.SetWorkingDirectory(workingDirectory);
            ((IPersistFile)link).Save(path, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
}
