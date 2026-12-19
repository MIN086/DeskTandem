using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

internal static partial class SavedLogin
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    internal static unsafe SecureString ForChildSession()
    {
        using var user = WindowsIdentity.GetCurrent();
        SecureString? result = null;
        Read(item =>
        {
            if (item.Type != Generic || item.Persist != LocalMachine || item.Blob == 0 ||
                item.BlobSize is <= 0 or > PasswordChars * 2 || item.BlobSize % 2 != 0 ||
                !string.Equals(item.UserName, user.Name, StringComparison.OrdinalIgnoreCase) ||
                new ReadOnlySpan<char>((void*)item.Blob, item.BlobSize / 2).Contains('\0')) return;
            result = new SecureString((char*)item.Blob, item.BlobSize / 2);
            result.MakeReadOnly();
        });
        return result ?? throw new InvalidDataException($"请重新登录{ProductNames.Name}。");
    }

    internal static bool Save(SecureString password)
    {
        using var user = WindowsIdentity.GetCurrent();
        var item = new Credential
        {
            TargetName = Target, Type = Generic, Persist = LocalMachine, UserName = user.Name,
            BlobSize = password.Length * 2, Blob = Marshal.SecureStringToCoTaskMemUnicode(password)
        };
        try { return CredWrite(ref item, 0); }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(item.Blob); }
    }
}
