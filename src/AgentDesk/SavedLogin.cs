using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static partial class SavedLogin
{
    // Keep the existing Windows credential target across the product rename.
    private const string Target = "AgentDesk/ChildSession/v1";
    internal const int PasswordChars = 256;
    internal const int Required = 3, Cancelled = 4, Busy = 5;
    private const int Generic = 1, LocalMachine = 2, NotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public string TargetName;
        public nint Comment;
        public long LastWritten;
        public int BlobSize;
        public nint Blob;
        public int Persist, AttributeCount;
        public nint Attributes, Alias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out nint value);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint value);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    internal static bool Exists() => Read(null);

    internal static async Task<int> Run(bool force, bool unattended, bool saved, Func<string, Task<int>> start)
    {
        if (force) return unattended ? Required : await start("manual");
        // Windows can sign the same user in to a child session by itself. An account without a password has no other way.
        foreach (string mode in saved ? ["saved", "auto"] : new[] { "auto" })
        {
            int result = await start(mode);
            if (result != Required) return result;
        }
        return unattended ? Required : await start("prompt");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AllowSetForegroundWindow(int processId);

    internal static async Task<bool> PassForegroundTo(Process child)
    {
        // A new process can return ERROR_INVALID_PARAMETER until it has initialized USER32.
        var started = Stopwatch.StartNew();
        while (!child.HasExited && started.ElapsedMilliseconds < 2000)
        {
            if (AllowSetForegroundWindow(child.Id)) return true;
            if (Marshal.GetLastWin32Error() != 87) break;
            await Task.Delay(15).ConfigureAwait(false);
        }
        return false;
    }

    private static bool Read(Action<Credential>? use)
    {
        if (!CredRead(Target, Generic, 0, out var result))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound) return false;
            throw new Win32Exception(error, $"无法检查{ProductNames.Name}的 Windows 凭据。");
        }
        try
        {
            var item = Marshal.PtrToStructure<Credential>(result);
            try { use?.Invoke(item); }
            finally
            {
                if (item.Blob != 0 && item.BlobSize > 0)
                    Marshal.Copy(new byte[item.BlobSize], 0, item.Blob, item.BlobSize);
            }
            return true;
        }
        finally { CredFree(result); }
    }

    internal static void Forget()
    {
        if (!CredDelete(Target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法删除{ProductNames.Name}的 Windows 凭据。");
    }
}
