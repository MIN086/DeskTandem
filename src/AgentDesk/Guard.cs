using System.Text.Json;

internal static class Guard
{
    public static bool CanQuit(int? owned, int? current) => current == null || current > 0 && current == owned;

    public static int Identity(JsonElement status, string channel, int parent, int? child)
    {
        if (child is not > 0 || child == parent || status.GetProperty("state").GetString() != "ready" ||
            status.GetProperty("channel").GetString() != channel ||
            status.GetProperty("parentSession").GetInt32() != parent ||
            status.GetProperty("session").GetInt32() != child ||
            status.GetProperty("seat").GetProperty("session").GetInt32() != child ||
            !status.GetProperty("agentReady").GetBoolean())
            throw new InvalidOperationException("通道或会话状态不符。");
        return child.Value;
    }

    // A child session that never finished signing in has no host to identify it. Windows allows one connected child
    // session, so a connected viewer on this channel proves which one it is.
    public static int? Unfinished(JsonElement status, string channel, int parent, int? child) =>
        child is > 0 && child != parent && status.TryGetProperty("viewerConnection", out var viewer) &&
        viewer.GetInt32() == 1 && status.GetProperty("channel").GetString() == channel &&
        status.GetProperty("parentSession").GetInt32() == parent ? child : null;

    public static int Check(JsonElement status, string channel, int parent, int? child,
        ViewerMode mode = ViewerMode.Hidden, int? residentHost = null)
    {
        int session = Identity(status, channel, parent, child);
        bool visible = status.GetProperty("viewerVisible").GetBoolean();
        // While the agent's help request is open the user may hold input. After one, the viewer may stay shown, and
        // pointer moves forwarded while the user had control are counted out.
        bool assisted = status.TryGetProperty("agentDeskAssist", out var assist) && assist.ValueKind == JsonValueKind.Object;
        bool helping = assisted && assist.GetProperty("active").GetBoolean();
        int allowed = assisted ? assist.GetProperty("forwarded").GetInt32() : 0;
        if (residentHost != null)
        {
            // A resident viewer can be opened from the tray, but never grants manual input.
            if (residentHost <= 0 || status.GetProperty("seat").GetProperty("pid").GetInt32() != residentHost ||
                (!visible && status.GetProperty("agentDeskWindow").GetString() != "hidden"))
                throw new InvalidOperationException("常驻桌面服务或查看器已变化。");
        }
        else if (!assisted && visible != (mode != ViewerMode.Hidden))
            throw new InvalidOperationException(visible
                ? "隐藏测试期间查看器已显示，测试中止。需要旁观时请在启动前选择最小化或正常显示。"
                : "查看器意外隐藏。");
        if (!helping && (!status.GetProperty("viewOnly").GetBoolean() || (visible &&
            (!status.TryGetProperty("agentDeskWindow", out var window) || window.GetString() is not ("minimized" or "normal")))))
            throw new InvalidOperationException("查看器未保持仅查看或窗口状态不符。");
        var guard = status.GetProperty("pointerGuard");
        if (!guard.GetProperty("installed").GetBoolean() || !helping && guard.GetProperty("forwarded").GetInt32() != allowed)
            throw new InvalidOperationException("主桌面鼠标保护不可用或发生指针转发。");
        return session;
    }

    // Check the channel, lease owner and pointer guard first. A previous
    // request's idle status cannot acknowledge a newly queued UI callback.
    internal static bool InputReturned(JsonElement status, string? request)
    {
        if (!status.GetProperty("viewOnly").GetBoolean()) return false;
        if (!status.TryGetProperty("agentDeskAssist", out var assist) || assist.ValueKind != JsonValueKind.Object)
            return request == null;
        return !assist.GetProperty("active").GetBoolean() &&
            (request == null || assist.TryGetProperty("id", out var id) && id.GetString() == request);
    }

    public static void SelfTest()
    {
        var valid = new
        {
            state = "ready", channel = "test", parentSession = 1, session = 3, seat = new { session = 3 },
            agentReady = true, viewerVisible = false, viewOnly = true, pointerGuard = new { installed = true, forwarded = 0 }
        };
        var status = JsonSerializer.SerializeToElement(valid);
        Check(status, "test", 1, 3);
        Reject(status, 1);
        Reject(status, null);
        Reject(status, 4);
        Reject(JsonSerializer.SerializeToElement(valid with { state = "connecting" }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { channel = "other" }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { parentSession = 2 }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { agentReady = false }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { viewOnly = false }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { viewerVisible = true }), 3);
        var taskbar = new { valid.state, valid.channel, valid.parentSession, valid.session, valid.seat, valid.agentReady,
            viewerVisible = true, valid.viewOnly, valid.pointerGuard, agentDeskWindow = "minimized" };
        Check(JsonSerializer.SerializeToElement(taskbar), "test", 1, 3, ViewerMode.Minimized);
        Check(JsonSerializer.SerializeToElement(taskbar with { agentDeskWindow = "normal" }), "test", 1, 3, ViewerMode.Normal);
        Reject(JsonSerializer.SerializeToElement(taskbar), 3);
        Reject(JsonSerializer.SerializeToElement(taskbar with { viewOnly = false }), 3, ViewerMode.Normal);
        Reject(JsonSerializer.SerializeToElement(taskbar with { agentDeskWindow = "hidden" }), 3, ViewerMode.Minimized);
        Reject(JsonSerializer.SerializeToElement(taskbar with { pointerGuard = new { installed = true, forwarded = 1 } }), 3, ViewerMode.Normal);
        Reject(JsonSerializer.SerializeToElement(valid with { seat = new { session = 1 } }), 3);
        Reject(JsonSerializer.SerializeToElement(valid with { pointerGuard = new { installed = true, forwarded = 1 } }), 3);
        var connected = new { channel = "test", parentSession = 1, viewerConnection = 1 };
        var unfinished = JsonSerializer.SerializeToElement(connected);
        if (Unfinished(unfinished, "test", 1, 3) != 3 || Unfinished(unfinished, "test", 1, null) != null ||
            Unfinished(unfinished, "test", 1, 1) != null || Unfinished(unfinished, "other", 1, 3) != null ||
            Unfinished(unfinished, "test", 2, 3) != null ||
            Unfinished(JsonSerializer.SerializeToElement(new { state = "stopped" }), "test", 1, 3) != null ||
            Unfinished(JsonSerializer.SerializeToElement(connected with { viewerConnection = 0 }), "test", 1, 3) != null)
            throw new InvalidOperationException("未完成登录的会话保护自检失败。");
        if (!CanQuit(null, null) || !CanQuit(3, 3) || CanQuit(null, 4) || CanQuit(3, 4) || CanQuit(0, 0))
            throw new InvalidOperationException("退出保护自检失败。");

        static void Reject(JsonElement status, int? child, ViewerMode mode = ViewerMode.Hidden)
        {
            try { Check(status, "test", 1, child, mode); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("会话保护自检失败。");
        }
    }
}
