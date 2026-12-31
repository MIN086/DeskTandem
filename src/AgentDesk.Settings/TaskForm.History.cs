using System.Text;
using System.Text.Json;

namespace AgentDesk.Settings;

internal sealed partial class TaskForm
{
    private TaskRow? live;
    private TaskRow[] queue = [];
    private TaskRow[] history = [];
    private TaskRow[] Current => live == null ? queue : [live, .. queue];
    private bool NoTasks => Current.Length == 0 && history.Length == 0;
    private TaskRow? Selected => tasks.SelectedItems.Count == 1 ? tasks.SelectedItems[0].Tag as TaskRow : null;
    private DateTime historyStamp;
    private bool syncing, clearing;
    private Task refresh = Task.CompletedTask;
    internal Task PendingRefresh => refresh;
    internal bool Refreshing => !refresh.IsCompleted || clearing;
    private bool CanReadResident => live == null || live.Entry.View.Done;
    private string? taskError;

    // Avoid rescanning the archive while the agent updates its current record.
    internal Task RefreshTask(bool force = false, bool includeDesktop = false)
    {
        if (IsDisposed || !refresh.IsCompleted) return refresh;
        return refresh = RefreshCore(force, includeDesktop);
    }

    private async Task RefreshCore(bool force, bool includeDesktop)
    {
        try
        {
            var stamp = ledger.LastChange;
            var current = ledger.Current();
            var waiting = ledger.Waiting();
            bool changed = current?.Request != live?.Id;
            bool rebuild = force || changed || taskError != null || current == null && stamp != historyStamp || QueueChanged();
            if (rebuild)
            {
                var rows = await Task.Run(() => ledger.Archive().Select(item => new TaskRow(item.Entry, item.Ended)).ToArray());
                if (IsDisposed) return;
                current = ledger.Current();
                waiting = ledger.Waiting();
                changed = current?.Request != live?.Id;
                history = rows;
                historyStamp = stamp;
            }
            syncing = true;
            if (changed || current?.View.Done != live?.Entry.View.Done) { kept = null; residentError = null; }
            live = current == null ? null : new TaskRow(current);
            queue = waiting.Select(entry => new TaskRow(entry)).ToArray();
            if (rebuild) RebuildList();
            else foreach (var (row, index) in Current.Select((row, index) => (row, index)))
            {
                // Do not replace the selected row or update a reading cursor for every timer tick.
                var item = tasks.Items[index];
                item.Tag = row;
                string[] columns = row.Columns(DateTime.UtcNow);
                for (int i = 0; i < columns.Length; i++)
                    if (item.SubItems[i].Text != columns[i]) item.SubItems[i].Text = columns[i];
            }
            taskError = null;

            bool QueueChanged() => !waiting.Select(entry => entry.Request).SequenceEqual(queue.Select(row => row.Id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or JsonException or InvalidDataException)
        {
            taskError = "无法读取任务记录。" + ex.Message;
        }
        finally { syncing = false; }
        Present();
        if (includeDesktop) await RefreshResident();
    }

    private void RebuildList()
    {
        // An empty ListView has no row to announce. Keep the untagged placeholder stable across refreshes.
        if (NoTasks && tasks.Items.Count == 1 && tasks.Items[0].Tag == null)
        {
            SelectFirst();
            return;
        }
        var selected = Selected?.Id;
        var now = DateTime.UtcNow;
        ListViewItem? restore = null;
        tasks.BeginUpdate();
        try
        {
            tasks.Items.Clear();
            if (NoTasks) tasks.Items.Add("暂无任务");
            foreach (var row in Current) Add(row);
            foreach (var row in history)
                if (Current.All(item => item.Id != row.Id)) Add(row);
        }
        finally { tasks.EndUpdate(); }
        if (restore != null)
        {
            restore.Selected = restore.Focused = true;
            restore.EnsureVisible();
        }
        else SelectFirst();

        void Add(TaskRow row)
        {
            var item = new ListViewItem(row.Columns(now)) { Tag = row };
            tasks.Items.Add(item);
            if (row.Id == selected) restore = item;
        }
    }

    private void SelectFirst()
    {
        if (tasks.Items.Count == 0 || tasks.SelectedItems.Count > 0) return;
        tasks.Items[0].Selected = tasks.Items[0].Focused = true;
    }

    // Selection only reads the snapshot in memory. Opening a desktop always needs an explicit action.
    private void Present()
    {
        if (IsDisposed) return;
        var row = Selected;
        bool selectedLive = live != null && row?.Id == live.Id && taskError == null;
        bool idle = CanReadResident && kept is { State: "idle" } && taskError == null;
        bool waiting = live?.Entry.View.Status == "waiting_for_user";
        bool canView = selectedLive && live!.CanView;
        string info = row?.Details() ?? taskError ?? (NoTasks
            ? "暂无任务。按 Alt+P 打开设置，接入智能体后请它在并肩桌面中执行任务。"
            : "请选择一项任务。");
        if (details.Text != info)
        {
            int caret = details.Focused ? details.SelectionStart : 0;
            details.Text = info;
            details.SelectionStart = Math.Min(caret, info.Length);
        }
        string message = taskError ?? progress ?? live?.LiveStatus(selectedLive) ?? residentError ??
            (kept == null ? "当前没有运行中的任务。" : $"当前没有运行中的任务。{kept.Describe()}");
        if (live?.Entry.View.Done == true && idle)
            message += "请先按 Alt+E 结束空闲桌面。";
        if (queue.Length > 0 && taskError == null) message += $"{queue.Length} 项任务在排队。";
        if (status.Text != message) status.Text = message;
        Enable(view, !opening && (canView || idle));
        Enable(assist, !opening && canView && waiting);
        Enable(stop, taskError == null && Current.FirstOrDefault(item => item.Id == row?.Id) is { } target && McpTasks.Cancellable(target.Entry));
        Enable(end, idle && progress == null);
        Enable(resume, live?.Entry.View.Done == true && !idle && progress == null && taskError == null);
        clear.Enabled = !clearing && history.Length > 0 && taskError == null;
        export.Enabled = !clearing && taskError == null;

        void Enable(Button button, bool enabled)
        {
            if (!enabled && button.Focused) tasks.Select();
            button.Enabled = enabled;
        }
    }

    private async Task ClearHistory()
    {
        var requests = history.Select(row => row.Id).ToArray();
        if (clearing || requests.Length == 0 || !Confirm($"确定清除这 {requests.Length} 项任务历史吗？智能体将无法再查询这些任务的结果。", "清除历史")) return;
        clearing = true;
        Present();
        try
        {
            await Task.Run(() => ledger.ClearArchive(requests));
            await refresh;
            await RefreshTask(force: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error("无法清除历史", ex);
        }
        finally { clearing = false; Present(); }
    }

    internal string Diagnostics()
    {
        var text = new StringBuilder()
            .AppendLine($"{ProductNames.Name}诊断，{DateTime.Now:yyyy-MM-dd HH:mm}")
            .AppendLine($"程序 {typeof(McpTasks).Assembly.GetName().Version}，Windows {Environment.OSVersion.Version}");
        try
        {
            var defaults = DeskSettings.Load(path).Resolve(DeskSettings.PrimaryDisplay());
            text.AppendLine($"默认桌面　{defaults.Describe()}")
                .AppendLine($"任务结束后保留 {defaults.KeepMinutes} 分钟。");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            text.AppendLine("无法读取默认桌面设置。");
        }
        text.AppendLine(live?.Details(diagnostic: true) ?? "当前没有运行中的任务。");
        foreach (var row in queue) text.AppendLine().AppendLine(row.Details(diagnostic: true));
        text.AppendLine().AppendLine($"任务历史 {history.Length} 项，省略任务名称、命令参数、控件文字和截图。");
        foreach (var row in history) text.AppendLine().AppendLine(row.Details(diagnostic: true));
        return text.ToString();
    }

    private async Task Export()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出诊断", Filter = "文本文件|*.txt", FileName = $"并肩桌面诊断-{DateTime.Now:yyyyMMdd-HHmm}.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await refresh;
        await RefreshTask(force: true);
        if (IsDisposed) return;
        if (taskError != null) { MessageBox.Show(this, taskError, "无法导出诊断"); return; }
        try
        {
            File.WriteAllText(dialog.FileName, Diagnostics(), new UTF8Encoding(true));
            MessageBox.Show(this, $"已导出到 {dialog.FileName}", "导出诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error("无法导出诊断", ex);
        }
    }
}
