using System.Text.Json;
using ModelContextProtocol.Protocol;

internal static class DesktopWindows
{
    internal static JsonElement? Find(JsonElement list, string id)
    {
        foreach (var window in list.GetProperty("windows").EnumerateArray())
            if (window.GetProperty("windowId").ValueEquals(id)) return window;
        return null;
    }

    internal static CallToolResult Stale(bool snapshot) => DesktopMcp.Reply(new
    {
        error = "observe_again",
        reason = snapshot ? "stale_snapshot" : "stale_window",
        hint = snapshot
            ? "Use desktop_observe again. Use its snapshotId and elementId together once."
            : "List the target with desktop_windows again. Check the PID and window before using its current windowId."
    }, true);

    private static string? Block(JsonElement? window)
    {
        if (window is not { } w) return "stale_window";
        if (!w.GetProperty("enabled").GetBoolean()) return "target_disabled";
        if (w.GetProperty("minimized").GetBoolean()) return "target_minimized";
        return w.GetProperty("foreground").GetBoolean() ? null : "target_not_foreground";
    }

    private static CallToolResult Reject(string reason, bool focus = false)
    {
        if (reason == "stale_window") return Stale(false);
        string hint = reason switch
        {
            "target_disabled" => "Inspect desktop_windows for a modal dialog. Do not send input to its disabled owner.",
            "coordinates_outside_window" => "Check current bounds with desktop_windows. Use absolute source pixels inside the target.",
            _ when focus => "Focus could not be confirmed. Inspect desktop_windows for a dialog or a changed target before any input.",
            _ => "Request desktop_window focus separately. Confirm foreground=true before sending input."
        };
        return DesktopMcp.Reply(new { error = focus ? "focus_failed" : "target_not_foreground_or_outside", reason, hint }, true);
    }

    internal static CallToolResult? CheckInput(JsonElement list, Dictionary<string, JsonElement> args)
    {
        var window = Find(list, args["windowId"].GetString()!);
        if (Block(window) is { } reason) return Reject(reason);
        var bounds = window!.Value.GetProperty("bounds");
        bool Inside(string x, string y) => !args.ContainsKey(x) ||
            (uint)(args[x].GetInt32() - bounds.GetProperty("x").GetInt32()) < bounds.GetProperty("width").GetInt32() &&
            (uint)(args[y].GetInt32() - bounds.GetProperty("y").GetInt32()) < bounds.GetProperty("height").GetInt32();
        return Inside("x", "y") && Inside("fromX", "fromY") && Inside("toX", "toY")
            ? null : Reject("coordinates_outside_window");
    }

    // Only an explicit focus request may change the foreground. A late success is possible
    // even when the request failed. Check before each step and never replay user input.
    internal static async Task<CallToolResult> Focus(string id, Func<Task<JsonElement>> list,
        Func<string, Task> request, CancellationToken ct)
    {
        async Task<string?> Inspect() => Block(Find(await list(), id));
        async Task<string?> Try(string action)
        {
            ct.ThrowIfCancellationRequested();
            try { await request(action); }
            catch (InvalidOperationException) { /* Query the actual window state below. */ }
            await Task.Delay(120, ct);
            return await Inspect();
        }

        string? reason = await Inspect();
        int attempts = 0;
        if (reason is "target_minimized" or "target_not_foreground")
        {
            attempts++;
            reason = await Try("focus");
            if (reason is "target_minimized" or "target_not_foreground")
            {
                // Avoid restoring an already maximized window. Raise changes Z-order only.
                reason = await Try(reason == "target_minimized" ? "restore" : "raise");
                if (reason == "target_not_foreground")
                {
                    attempts++;
                    reason = await Try("focus");
                }
            }
        }
        return reason == null
            ? DesktopMcp.Reply(new { requested = "focus", foreground = true, attempts })
            : Reject(reason, focus: true);
    }
}
