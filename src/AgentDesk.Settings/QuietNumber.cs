using System.Globalization;
using System.Runtime.InteropServices;

namespace AgentDesk.Settings;

// WinForms' inner edit box raises its own UIA notification on every value change, on top of the new value
// that screen readers already read. Writing the text straight to the edit keeps only its native value event.
internal sealed class QuietNumber : NumericUpDown
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint window, int message, nint wParam, string lParam);

    protected override void UpdateEditText()
    {
        if (Controls.OfType<TextBox>().FirstOrDefault() is not { IsHandleCreated: true } edit)
        {
            base.UpdateEditText();
            return;
        }
        if (UserEdit) ParseEditText();
        string text = Value.ToString((ThousandsSeparator ? "N" : "F") + DecimalPlaces, CultureInfo.CurrentCulture);
        if (edit.Text == text) return;
        ChangingText = true;
        const int setText = 0x000C;
        SendMessageW(edit.Handle, setText, 0, text);
    }
}
