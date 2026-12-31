namespace AgentDesk.Settings;

// A completed MCP request confirms desktop cleanup. Only the client knows the business outcome.
internal sealed record TaskRow(TaskEntry Entry, DateTime? Ended = null)
{
    public Guid Id => Entry.Request;
    public string Title => Entry.Title ?? "未命名任务";
    public string Client => Entry.Client switch
    {
        "codex-mcp-client" or "codex" => "Codex",
        "claude-code" => "Claude Code",
        null => "未知客户端",
        _ => Entry.Client
    };

    private TaskView View => Entry.View;
    private DateTime Started => Entry.Began ?? new(Entry.Worker.Started, DateTimeKind.Utc);
    private string Session => (Entry.Desktop?.Session ?? View.Session) is int session
        ? $"子会话 {session}（{((Entry.Desktop?.Reused ?? View.Reused) == true ? "保留的桌面" : "一次性桌面")}）"
        : View.Done ? "未记录子会话" : "尚未连接";
    public string Phase => View.Status switch
    {
        "queued" => $"排队第 {View.Position} 位",
        "starting" => "正在启动",
        "waiting_for_login" => "等待登录",
        "ready" => "正在运行",
        "waiting_for_user" => "请求协助",
        "cancelling" => "正在停止",
        "cleaning_up" => "正在清理",
        "completed" => "已结束",
        "cancelled" when View.Reason == "stopped_by_user" => "用户已停止",
        "cancelled" => "已取消",
        "login_required" => "需要登录",
        "failed" => "执行失败",
        "cleanup_required" => "清理未确认",
        _ => View.Done ? "已结束" : "正在执行"
    };

    private string? Reason => View.Reason switch
    {
        "stopped_by_user" => null,
        "client_disconnected" => "客户端已断开",
        "worker_lost" => "执行进程意外退出",
        "cleanup_unconfirmed" => "未能确认清理",
        "busy" => "桌面被占用",
        "cleanup_required" => "桌面需要先恢复",
        "startup_failed" => "桌面未能启动",
        "startup_items_unavailable" => "自启动项无法处理，请打开自启动管理",
        "desktop_lost" => "桌面连接中断",
        "idle_timeout" => "空闲超时",
        "timeout" => "任务超时",
        _ => View.Reason
    };

    public bool CanView => Entry.Desktop is { Channel.Length: > 0, Viewer: > 0, Session: > 0 } &&
        View.Status is "ready" or "waiting_for_user";

    public string LiveStatus(bool selected) => View.Status switch
    {
        _ when View.Done && View.Status != "cleanup_required" => "任务已结束，记录尚未归档。核实后按 Alt+N 重新接收任务。",
        "cleanup_required" => $"清理未确认，{Reason ?? "新任务暂不可用"}。请核实后重新接收任务。",
        "waiting_for_user" => $"{Client} 请求协助，{Session}。" +
            (!CanView ? "请从系统托盘查看桌面。" : selected ? "按 Alt+K 打开查看器。" : "请在任务列表按 Home 选中当前任务。"),
        "waiting_for_login" => $"请在“{ProductNames.Login}”中登录。",
        _ => $"{Client}，{Phase}，{Session}。"
    };

    private string Duration(DateTime now)
    {
        var span = (Ended ?? now) - Started;
        if (Ended == null && View.Done) return "未知";
        if (Ended == null)
            return span.TotalMinutes < 1 ? "不到 1 分钟" : $"{(int)span.TotalMinutes} 分钟";
        return span.TotalMinutes < 1 ? $"{Math.Max(0, (int)span.TotalSeconds)} 秒"
            : span.TotalHours < 1 ? $"{span.Minutes} 分 {span.Seconds} 秒" : $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
    }

    public string[] Columns(DateTime now) =>
        [Title, Client, Phase, Started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), Duration(now)];

    public string Details(bool diagnostic = false)
    {
        var lines = new List<string>();
        if (!diagnostic) lines.Add($"任务名称　{Title}");
        lines.Add($"智能体　{Client}　　状态　{Phase}" + (Reason == null ? "" : $"（{Reason}）"));
        lines.Add($"桌面　{Session}　　显示　{Entry.Desktop?.Display ?? "未记录"}");
        lines.Add($"开始　{Started.ToLocalTime():yyyy-MM-dd HH:mm:ss}" +
            (Ended is DateTime end ? $"　　结束　{end.ToLocalTime():yyyy-MM-dd HH:mm:ss}　　用时 {Duration(end)}" : ""));
        if (View.Done)
        {
            string cleanup = View.Cleanup switch
            {
                "complete" when Entry.Desktop == null && View.Status != "completed" => "清理完成",
                "complete" => "一次性桌面已注销",
                "released" => "桌面已交还并继续保留",
                _ => "清理结果未确认"
            };
            lines.Add($"清理　{cleanup}" + (View.Status == "completed" ? "。具体结果请在智能体中查看。" : ""));
        }
        int count = Entry.Failures?.Length ?? 0;
        lines.Add($"操作 {Entry.Actions} 次，出错{(count == 20 ? "至少 " : " ")}{count} 次" +
            (count == 20 ? "（只保留最近 20 次）。" : "。"));
        foreach (var step in Entry.Failures ?? [])
            lines.Add($"{step.Time.ToLocalTime():HH:mm:ss} {DesktopMcp.DiagnosticTool(step.Tool)}　{step.Error}");
        return string.Join("\r\n", lines);
    }
}
