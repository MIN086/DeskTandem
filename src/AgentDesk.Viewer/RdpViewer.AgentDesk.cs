using System.Runtime.InteropServices;
using System.Security;
using Anode.Core.Session;

namespace Anode.Daemon;

internal sealed partial class RdpViewer
{
    internal event Action? FocusReleased;
    internal bool AssistKeysReady { get; private set; }

    // Keyboard redirection must be set before Connect. A disabled control stays view-only.
    private void ConfigureKeyboard(object secured, object advanced, bool captureWindowsKeys)
    {
        if (FocusReleased == null)
        {
            Dispatch.TrySet(secured, "KeyboardHookMode", captureWindowsKeys ? 1 : 2);
            return;
        }

        // Leave Ctrl+Alt+arrows to the screen reader. Do not offer capture if an exit key is unavailable.
        AssistKeysReady = Set(secured, "KeyboardHookMode", 1) &&
            Set(advanced, "HotKeyFocusReleaseLeft", (int)Keys.F10) &&
            Set(advanced, "HotKeyFocusReleaseRight", (int)Keys.F11);

        static bool Set(object target, string property, int value)
        {
            try { return Dispatch.TrySet(target, property, value) && Dispatch.Get(target, property) is int result && result == value; }
            catch (COMException) { return false; }
        }
    }

    // IMsTscNonScriptable's first slot takes a BSTR. Keep it out of immutable managed strings.
    [ComImport, Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPassword
    {
        void SetClearTextPassword(nint password);
    }

    private readonly string? _login = Environment.GetEnvironmentVariable("AGENTDESK_LOGIN");
    // A pending change with no password means the user explicitly unchecked an existing login.
    private sealed record PendingChange(SecureString? Password);
    private PendingChange? _pendingLogin;
    private volatile string? _loginState;
    internal string? LoginState => _loginState;
    private bool HasLogin => _login is "manual" or "prompt" or "saved" or "auto";

    private void PrepareLogin(object control)
    {
        if (!HasLogin) return;
        if (_loginState != null || Dispatch.Get(control, "Server") is not "localhost" ||
            ((IMsRdpExtendedSettings)control).GetProperty("ConnectToChildSession") is not true)
            throw new InvalidOperationException("只允许一次本机子会话登录。");
        if (_login == "auto")
        {
            // Windows supplies the current sign-in. Setting a user name or an empty password would be refused.
            _loginState = "supplied";
            return;
        }
        _loginState = "preparing";
        SecureString? password = null;
        try
        {
            Dispatch.Set(control, "Domain", Environment.UserDomainName);
            Dispatch.Set(control, "UserName", Environment.UserName);
            bool hasSaved = _login != "saved" && SavedLogin.Exists();
            bool remember = false;
            password = _login == "saved" ? SavedLogin.ForChildSession() :
                LoginWindow.Prompt(hasSaved, _login == "prompt", focused => _loginState = focused ? "focused" : "background", out remember);
            // Another app may have taken the slot while the user was entering a password.
            if (ChildSession.TryGetId() != null)
                throw new InvalidOperationException("子会话已被占用。");
            var bstr = Marshal.SecureStringToBSTR(password);
            try { ((IPassword)control).SetClearTextPassword(bstr); }
            finally { Marshal.ZeroFreeBSTR(bstr); }
            if (remember || hasSaved)
            {
                _pendingLogin = new PendingChange(remember ? password : null);
                if (remember) password = null;
            }
            _loginState = _pendingLogin == null ? "supplied" : "pending";
        }
        catch (InvalidDataException) when (_login == "saved")
        {
            _loginState = "rejected";
            throw;
        }
        catch (OperationCanceledException)
        {
            _loginState = "cancelled";
            throw;
        }
        catch (Exception)
        {
            _loginState = "unavailable";
            throw new InvalidOperationException("无法准备本机子会话登录。");
        }
        finally { password?.Dispose(); }
    }

    private void DiscardLogin() => Interlocked.Exchange(ref _pendingLogin, null)?.Password?.Dispose();

    private void LoginFailed(int code, bool disconnect)
    {
        if (_login != "saved" || _loginState != "supplied" || LoginCompleted) return;
        if (disconnect ? code is 2055 or 8455 : code is 0 or unchecked((int)0xC000006D))
            _loginState = "rejected";
        else if (!disconnect && code is not (-2 or -4 or -5 or 3))
            _loginState = "unavailable";
    }

    internal uint ConfirmedSession { get; private set; }

    // Called only after the child host answered from the expected Windows session.
    internal void ConfirmLogin(uint session)
    {
        ConfirmedSession = session;
        var change = Interlocked.Exchange(ref _pendingLogin, null);
        if (change == null) return;
        using var password = change.Password;
        _loginState = "unsaved";
        if (!LoginCompleted || session == 0 || session == ChildSession.CurrentSessionId() ||
            ChildSession.TryGetId() != session) return;
        try
        {
            if (password == null)
            {
                SavedLogin.Forget();
                _loginState = "forgotten";
            }
            else if (SavedLogin.Save(password)) _loginState = "saved";
        }
        catch (System.ComponentModel.Win32Exception) { /* The caller reports "unsaved". */ }
    }
}
