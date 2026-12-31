namespace AgentDesk.Settings;

internal sealed partial class TaskForm
{
    private ResidentStatus? kept;
    private string? residentError;
    private string? progress;
    private bool reading, opening;

    private async Task RefreshResident()
    {
        if (!CanReadResident || reading || progress != null || IsDisposed) return;
        reading = true;
        try
        {
            var next = await readResident();
            if (!CanReadResident || IsDisposed) return;
            kept = next;
            residentError = null;
        }
        catch (Exception ex)
        {
            kept = null;
            residentError = "无法刷新桌面状态。" + ex.Message;
        }
        finally { reading = false; }
        Present();
    }

    private async Task OpenSelected()
    {
        if (Selected is not { } row) return;
        if (row.Id == live?.Id && view.Enabled) await ViewDesktop(assist.Enabled);
        else { details.Select(); details.SelectionStart = 0; }
    }

    private async Task ViewDesktop(bool help)
    {
        if (opening) return;
        var id = Selected?.Id;
        var idle = kept;
        await RefreshTask();
        if (IsDisposed || opening) return;
        opening = true;
        try
        {
            if (live != null && id == live.Id && live.Entry.Desktop is { Channel: not null } desktop &&
                (help ? assist.Enabled : view.Enabled))
                await showViewer(desktop.Channel, desktop.Session, desktop.Viewer);
            else if (!help && idle != null && CanReadResident && view.Enabled)
            {
                var latest = await readResident();
                if (latest?.State != "idle" || latest.Channel != idle.Channel)
                    throw new InvalidOperationException("桌面已更换或正在使用，请刷新状态。");
                if (!IsDisposed) await showViewer(latest.Channel, latest.Session, latest.Viewer);
            }
            else details.Select();
        }
        catch (Exception ex) { Error("无法查看桌面", ex); }
        finally { opening = false; Present(); }
    }

    private async Task StopTask()
    {
        var id = Selected?.Id;
        await RefreshTask();
        if (IsDisposed || Selected is not { } target || target.Id != id || !stop.Enabled) return;
        string effect = target.Entry.View.Reused switch
        {
            _ when target.Entry.View.Status == "queued" => "它还在排队，没有用过桌面。",
            true => "桌面交还后继续保留。",
            false => "一次性桌面会注销，其中未保存的工作会丢失。",
            null => "如果桌面被注销，其中未保存的工作会丢失。"
        };
        if (!Confirm($"确定停止“{target.Title}”及其所有命令吗？{effect}", "停止任务")) return;
        try { ledger.Stop(target.Id); }
        catch (Exception ex) { Error("无法停止任务", ex); }
        await RefreshTask();
    }

    private async Task Recover()
    {
        if (progress != null || live?.Entry.View.Done != true) return;
        progress = "正在核对子会话和自启动项。";
        Present();
        try { await recover(); }
        catch (Exception ex) { Error("未能重新接收任务", ex); }
        finally { progress = null; }
        await RefreshTask(force: true);
    }

    private async Task EndDesktop()
    {
        if (progress != null || !CanReadResident || kept is not { State: "idle" } target) return;
        if (!Confirm($"确定注销子会话 {target.Session} 吗？其中未保存的工作会丢失。", "结束桌面")) return;
        progress = "正在结束桌面。";
        Present();
        try
        {
            if (ledger.Current() is { View.Done: false }) throw new InvalidOperationException("已有新任务，请刷新状态。");
            await endResident(target, CancellationToken.None);
            kept = null;
        }
        catch (Exception ex) { Error("无法结束桌面", ex); }
        finally { progress = null; }
        await RefreshTask();
        await RefreshResident();
    }

    private void Error(string title, Exception ex)
    {
        if (!IsDisposed) MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
