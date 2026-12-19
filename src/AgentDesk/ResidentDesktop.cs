using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using ModelContextProtocol.Client;

// Pumped by the owner alone. Granting work, checking for idle expiry and accepting
// a stop request cannot race one another, even before the worker takes the MCP lease.
internal sealed class ResidentDesktop : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private Task connected;
    private ResidentStatus status;
    private Process? worker;
    private Process? host;
    private readonly Stopwatch idle = new();
    private readonly Stopwatch checkedAt = new();

    private readonly McpTasks tasks = new();
    public bool WaitingForLogin { set => status = status with { WaitingForLogin = value }; }

    public ResidentDesktop(string channel, int idleMinutes, string display, Guid? creator)
    {
        status = new(channel, 0, 0, 0, "starting", idleMinutes, Display: display, Creator: creator);
        pipe = new(ResidentControl.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        connected = pipe.WaitForConnectionAsync();
    }

    // Only the first reservation belongs to the task that started this process.
    internal static bool OwnsStartup(Guid request, TaskEntry? entry) =>
        entry is { Cancel: false, View.Status: "starting" or "waiting_for_login", View.Done: false } &&
        entry.Request == request && entry.Worker.Alive();

    internal WorkerId? CheckCreator()
    {
        if (status.Creator is not Guid id) return null;
        var entry = tasks.Current();
        if (!OwnsStartup(id, entry)) throw new OperationCanceledException("创建桌面的请求已撤回。");
        return entry!.Worker;
    }

    public void Ready(int session, int pid, int viewer)
    {
        host = Process.GetProcessById(pid);
        if (host.HasExited || host.SessionId != session) throw new InvalidOperationException("桌面服务会话不符。");
        status = status with { Session = session, Host = pid, Viewer = viewer, State = "idle", WaitingForLogin = false };
        idle.Restart();
        Console.WriteLine("保留的桌面已就绪。关闭任务客户端不会注销桌面。");
    }

    internal static bool Expired(int minutes, TimeSpan elapsed, string state) =>
        minutes > 0 && state == "idle" && elapsed >= TimeSpan.FromMinutes(minutes);

    internal static bool CanGrant(ResidentStatus current, string request) =>
        current.State == "idle" && (request == current.Reservation || request == current.StopRequest);

    public async Task<bool> Tick(McpClient owner, CancellationToken ct)
    {
        var creator = CheckCreator();
        if (worker?.HasExited == true)
        {
            worker.Dispose();
            worker = null;
            checkedAt.Reset();
            idle.Restart();
        }
        if (host != null && worker == null && (connected.IsCompleted || !checkedAt.IsRunning ||
            status.IdleMinutes > 0 && checkedAt.Elapsed >= TimeSpan.FromSeconds(1)))
        {
            var next = await Inspect(owner, ct);
            if (next != "idle" || status.State != "idle") idle.Restart();
            status = status with { State = next };
            checkedAt.Restart();
            if (Expired(status.IdleMinutes, idle.Elapsed, status.State) && await LockForStop(owner, ct))
            {
                Console.WriteLine("达到保留时间，正在注销桌面。");
                return true;
            }
        }
        if (!connected.IsCompleted) return false;
        await connected;
        bool stop = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var caller = ResidentControl.Peer(pipe, server: false);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            string request = await reader.ReadLineAsync(timeout.Token) ?? "";
            if (request.StartsWith("operate ", StringComparison.Ordinal) &&
                !string.Equals(caller.ProcessName, ProductNames.Command, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("只允许命令行客户端申请任务。");
            bool grant = worker == null && CanGrant(status, request) &&
                (creator == null || creator == WorkerId.From(caller));
            if (grant && request.StartsWith("stop ", StringComparison.Ordinal))
            {
                stop = grant = await LockForStop(owner, ct);
                if (stop) status = status with { State = "stopping" };
            }
            else if (grant)
            {
                if (caller.HasExited) throw new InvalidOperationException("请求进程已退出。");
                worker = Process.GetProcessById(caller.Id);
                status = status with { State = "operate" };
                idle.Reset();
            }
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            int? minutes = status.State == "idle" && status.IdleMinutes > 0
                ? Math.Max(1, status.IdleMinutes - (int)idle.Elapsed.TotalMinutes) : null;
            await writer.WriteLineAsync(JsonSerializer.Serialize(status with { Accepted = grant, RemainingMinutes = minutes }).AsMemory(), timeout.Token);
            // Disconnect discards unread pipe data. Await acknowledgement first.
            if (await reader.ReadLineAsync(timeout.Token) == "ok" && grant && !stop)
                status = status with { Creator = null };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or OperationCanceledException or
            InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A closed or rejected management connection must not sign out the desktop.
            Console.WriteLine("管理连接已关闭或未通过核验。");
        }
        finally
        {
            pipe.Disconnect();
            if (!stop) connected = pipe.WaitForConnectionAsync();
        }
        return stop;
    }

    private async Task<string> Inspect(McpClient owner, CancellationToken ct)
    {
        try
        {
            if (host!.HasExited) return "unavailable";
            var state = await Program.CheckSeat(owner, status.Session, ct);
            var lease = state.GetProperty("lease");
            return lease.GetProperty("ownerAgentId").ValueKind == JsonValueKind.Null &&
                !lease.GetProperty("operationRunning").GetBoolean() ? "idle" : "busy";
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return "unavailable"; }
    }

    private async Task<bool> LockForStop(McpClient owner, CancellationToken ct)
    {
        try
        {
            await Program.TakeResidentLease(owner, status.Host, status.Session, ct);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            idle.Restart();
            status = status with { State = "unavailable" };
            return false;
        }
    }

    public void Dispose()
    {
        worker?.Dispose();
        host?.Dispose();
        pipe.Dispose();
    }
}
