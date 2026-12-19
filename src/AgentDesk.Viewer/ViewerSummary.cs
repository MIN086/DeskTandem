namespace Anode.Daemon;

// 保益悦听 skips a selectable Label on both initial focus and Shift+Tab, even with the correct UIA role.
internal sealed class ViewerSummary : Control
{
    private const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

    internal ViewerSummary()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        AccessibleRole = AccessibleRole.StaticText;
        TabStop = true;
        Width = 360;
        SetMessage("正在连接");
    }

    internal static string HelpText(string reason)
    {
        string message = "智能体请求协助，" + reason;
        if (reason.Contains("Ctrl+Alt+G", StringComparison.OrdinalIgnoreCase)) return message;
        string stop = "。！？.!?…".Contains(reason[^1]) ? "" : "。";
        return message + stop + "按 Ctrl+Alt+G 接管键鼠";
    }

    internal void SetMessage(string message, bool captured = false)
    {
        if (Text == message) return;
        Text = AccessibleName = message;
        // Moving the RDP surface would release input. Reserve room for the exit keys before capture.
        if (!captured)
        {
            int height = TextRenderer.MeasureText(Text, Font, new Size(Width, int.MaxValue), Flags).Height;
            Height = Math.Max(Font.Height * 2, height);
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, BackColor, Flags | TextFormatFlags.VerticalCenter);
        if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle, ForeColor, BackColor);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }
}
