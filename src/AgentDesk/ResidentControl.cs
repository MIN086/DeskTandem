using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal sealed record ResidentStatus(string Channel, int Session, int Host, int Viewer, string State,
    int IdleMinutes, bool Accepted = false, string Display = "", int? RemainingMinutes = null,
    Guid? Creator = null, bool WaitingForLogin = false)
{
    internal string Reservation => $"operate {Channel} {Session} {Viewer} {Display}";
    internal string StopRequest => $"stop {Channel} {Session} {Viewer}";

    internal bool Matches(ResidentStatus expected) => Accepted && State == "operate" && Host == expected.Host &&
        Reservation == expected.Reservation;

    public string Describe()
    {
        string state = State switch
        {
            "starting" => $"正在启动，如有提示请在“{ProductNames.Login}”中操作",
            "idle" => "空闲",
            "operate" => "智能体正在使用",
            "busy" => "其他任务占用中",
            "stopping" => "正在结束",
            _ => "暂时无法核实桌面状态"
        };
        var idle = IdleMinutes == 0 ? "不自动注销" : State == "idle" && RemainingMinutes is int left
            ? $"约 {left} 分钟后注销" : $"无任务 {IdleMinutes} 分钟后注销";
        return Session == 0 || State == "unavailable" ? state : $"子会话 {Session}，{state}，{idle}。";
    }
}

// No credential, command line or repository path is exchanged. Only the verified client
// that asked for the reservation runs its task, using its own short-lived MCP connection.
internal static class ResidentControl
{
    internal static readonly string PipeName = $"AgentDesk.Resident.v1.{Process.GetCurrentProcess().SessionId}";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    internal static int ServerId(PipeStream pipe) =>
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) ? pid : throw new IOException("无法核实管道另一端的进程。");

    internal static Process Peer(PipeStream pipe, bool server)
    {
        int pid;
        if (!(server ? GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)
                     : GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid)))
            throw new IOException("无法核实常驻桌面进程。");
        var process = Process.GetProcessById(pid);
        try
        {
            using var self = Process.GetCurrentProcess();
            string? path = process.MainModule?.FileName;
            bool Matches(string name) => string.Equals(path, Path.Combine(AppContext.BaseDirectory, name),
                StringComparison.OrdinalIgnoreCase);
            if (process.HasExited || process.SessionId != self.SessionId ||
                !(Matches(ProductNames.CommandFile) || !server && Matches(ProductNames.SettingsFile)))
                throw new InvalidOperationException($"连接来自其他会话或其他目录中的{ProductNames.Name}。");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public static async Task<ResidentStatus?> Request(string request, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(750, timeout.Token); }
        catch (TimeoutException) { return null; }
        using var owner = Peer(pipe, server: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(request.AsMemory(), timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        string response = await reader.ReadLineAsync(timeout.Token) ?? throw new IOException("常驻桌面连接中断。");
        var result = JsonSerializer.Deserialize<ResidentStatus>(response) ?? throw new IOException("没有桌面状态。");
        await writer.WriteLineAsync("ok".AsMemory(), timeout.Token);
        if (request.StartsWith("stop ", StringComparison.Ordinal) && result.Accepted)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await owner.WaitForExitAsync(timeout.Token);
            if (owner.ExitCode != 0) throw new IOException("常驻进程异常退出，请检查子会话和启动项。");
        }
        return result;
    }

    internal static async Task<int> StopViewer(string channel, int session, int viewer, McpTasks tasks,
        Func<Task<ResidentStatus?>> read, Func<ResidentStatus, Task> stop, CancellationToken ct)
    {
        var running = tasks.Current();
        if (running is { View.Done: false })
        {
            if (running.Desktop is not { } desktop || desktop.Channel != channel ||
                desktop.Session != session || desktop.Viewer != viewer) return 2;
            tasks.Stop(running.Request);
            while (tasks.Current() is { View.Done: false } entry && entry.Request == running.Request)
                await Task.Delay(500, ct);
            if (!desktop.Reused) return 0;
        }
        while (true)
        {
            if (tasks.Current() is { View.Done: false }) return 2;
            var current = await read();
            if (current == null) return running == null ? 1 : 2;
            if (current.Channel != channel || current.Session != session || current.Viewer != viewer) return 2;
            if (current.State == "idle")
            {
                if (tasks.Current() is { View.Done: false }) return 2;
                await stop(current);
                return 0;
            }
            await Task.Delay(500, ct);
        }
    }

    public static async Task Stop(ResidentStatus current, CancellationToken ct = default)
    {
        if (current.State != "idle") throw new InvalidOperationException("只能结束空闲的桌面。" + current.Describe());
        var response = await Request(current.StopRequest, ct);
        if (response is not { Accepted: true } || response.StopRequest != current.StopRequest)
            throw new InvalidOperationException("桌面已更换或正在使用，未结束。请刷新状态。");
    }
}
