using System.Runtime.InteropServices;

namespace Anode.Daemon;

// With Windows keys redirected, RDP can take Ctrl+Alt+F10/F11 before WM_HOTKEY.
// Listen only while our viewer owns input. Only the two exit chords are consumed.
internal sealed class AssistKeys
{
    private delegate nint KeyProc(int code, nint message, nint data);
    private readonly KeyProc callback;
    private nint hook, window;
    private Keys modifiers;
    private const int WhKeyboardLl = 13;
    internal const int Release = 0xA0DF, Finish = 0xA0E0;

    internal AssistKeys() => callback = Filter;

    internal bool Start(nint handle)
    {
        window = handle;
        modifiers = Control.ModifierKeys;
        hook = SetWindowsHookExW(WhKeyboardLl, callback, 0, 0);
        return hook != 0;
    }

    internal void Stop()
    {
        window = 0;
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
        modifiers = Keys.None;
    }

    private nint Filter(int code, nint message, nint data)
    {
        if (code == 0 && window != 0 && GetForegroundWindow() == window)
        {
            bool down = message is 0x100 or 0x104; // WM_KEYDOWN or WM_SYSKEYDOWN
            int action = Match((Keys)Marshal.ReadInt32(data), down);
            if (action != 0 && PostMessageW(window, 0x0312, action, 0)) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    internal int Match(Keys key, bool down)
    {
        var modifier = key switch
        {
            Keys.ControlKey or Keys.LControlKey or Keys.RControlKey => Keys.Control,
            Keys.Menu or Keys.LMenu or Keys.RMenu => Keys.Alt,
            Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey => Keys.Shift,
            _ => Keys.None
        };
        if (modifier != Keys.None) modifiers = down ? modifiers | modifier : modifiers & ~modifier;
        if (!down || modifiers != (Keys.Control | Keys.Alt)) return 0;
        return key switch { Keys.F10 => Release, Keys.F11 => Finish, _ => 0 };
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int type, KeyProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int message, nint wParam, nint lParam);
}
