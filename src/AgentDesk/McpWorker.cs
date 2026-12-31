using System.Diagnostics;
using System.Text.Json;

// One short-lived CLI process per task keeps the existing channel, lease and resident-owner checks intact.
internal sealed class McpWorker(McpTasks tasks, WorkOrder order)
{
    internal static McpWorker? Current { get; private set; }
    // Set once the task borrows a kept desktop, which release hands back instead of signing out.
    internal bool Reuse { get; set; }
    internal DesktopOptions? Options => order.Options;
    internal Guid Request => order.Request;
    internal bool Owns(string token) =>
        tasks.Resolve(token) is { View.Status: "ready" } entry && entry.Request == Request;
    internal bool DesktopPending { get; set; }
    internal bool RestoreFailed { get; set; }
    internal bool LeasePending { get; set; }
    internal bool JobPending { get; set; }
    internal string Failure { get; set; } = "startup_failed";
    internal volatile bool WaitingForUser;
    private bool disconnected;

    internal static async Task<int> Run()
    {
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        if (Console.ReadLine() is not string line || JsonSerializer.Deserialize<WorkOrder>(line) is not { } order) return 2;
        Current = new McpWorker(new McpTasks(), order);
        return await Current.Execute();
    }

    internal void BeginLogin()
    {
        WaitingForUser = true;
        if (order.Owner.Alive()) return;
        disconnected = true;
        throw new OperationCanceledException();
    }

    internal void LoginPrompt(bool waiting)
    {
        if (waiting == WaitingForUser) return;
        if (waiting) BeginLogin();
        else WaitingForUser = false;
        Progress(waiting ? "waiting_for_login" : "starting");
    }

    internal void Ready(TaskDesktop desktop)
    {
        Failure = "desktop_lost";
        tasks.Update(order.Request, _ => new("ready", Session: desktop.Session, Reused: desktop.Reused), desktop);
    }

    // As with a kept desktop, let the task finish. The result then asks the user to check the startup items.
    internal void Restore(StartupFilter startup)
    {
        try { startup.Dispose(); }
        catch (Exception) { RestoreFailed = true; }
    }

    internal void Asking() => tasks.Update(order.Request, entry => entry.View with { Status = "waiting_for_user", Help = null });

    internal void Answered(string help) => tasks.Update(order.Request, entry => entry.View with { Status = "ready", Help = help });

    internal void Progress(string phase)
    {
        try { tasks.Update(order.Request, entry => entry.View with { Status = phase }); }
        catch (Exception) when (phase == "cleaning_up") { } // A ledger failure must not skip the actual cleanup.
    }

    internal async Task Monitor(CancellationTokenSource cancel, CancellationToken stop)
    {
        try
        {
            var responsive = Stopwatch.StartNew();
            while (true)
            {
                TaskEntry entry;
                try
                {
                    entry = tasks.Update(order.Request, item => item.View);
                    responsive.Restart();
                }
                // Backup and antivirus tools can hold the record briefly.
                catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException &&
                    responsive.Elapsed < TimeSpan.FromSeconds(9))
                {
                    await Task.Delay(200, stop);
                    continue;
                }
                if (entry.Cancel || WaitingForUser && !order.Owner.Alive())
                {
                    disconnected = !entry.Cancel;
                    cancel.Cancel();
                    return;
                }
                await Task.Delay(200, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch
        {
            // Still let Execute attempt a final record. Lost ownership cannot be reported as success.
            RestoreFailed = true;
            cancel.Cancel();
        }
    }

    private async Task<int> Execute()
    {
        if (!await tasks.Turn(order.Request, order.Owner)) return 1;
        Progress("starting");
        using var cancel = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var watch = Monitor(cancel, stop.Token);
        string[] args = ["operate"];
        if (order.NoPrompt) args = [.. args, "--no-prompt"];
        int code;
        try { code = await Program.RunCommand(args, cancel.Token); }
        finally
        {
            stop.Cancel();
            await watch;
        }
        var final = tasks.Update(order.Request, entry => Finish(code, entry.Cancel || disconnected, entry.ByUser));
        return final.View.Status == "completed" ? 0 : 1;
    }

    internal TaskView Finish(int code, bool cancelled, bool byUser = false)
    {
        if (RestoreFailed || DesktopPending || Reuse && (JobPending || LeasePending))
            return new("cleanup_required", true, "unknown", "cleanup_unconfirmed");
        string cleanup = Reuse ? "released" : "complete";
        if (cancelled || code == SavedLogin.Cancelled)
            return new("cancelled", true, cleanup, disconnected ? "client_disconnected" : byUser ? "stopped_by_user" : null);
        return code switch
        {
            0 => new("completed", true, cleanup),
            SavedLogin.Required => new("login_required", true, cleanup),
            SavedLogin.Busy => new("failed", true, cleanup, "busy"),
            _ => new("failed", true, cleanup, Failure)
        };
    }
}
