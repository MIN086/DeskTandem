using System.IO.Pipes;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

// Commands and replies stay in memory. The shared task journal only records ownership and lifecycle.
internal static class DesktopPipe
{
    internal sealed record Command(string Name, Dictionary<string, JsonElement> Arguments);
    internal static string Name(Guid request) => $"DeskTandem.Desktop.v1.{request:N}";
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static NamedPipeServerStream Listen(Guid request) =>
        new(Name(request), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options | PipeOptions.FirstPipeInstance);

    internal static async Task<CallToolResult> Send(TaskEntry entry, string name, IDictionary<string, JsonElement> args,
        CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", Name(entry.Request), PipeDirection.InOut, Options,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(500, ct); }
        catch (TimeoutException) { return DesktopMcp.Error("desktop_busy"); }
        using var owner = ResidentControl.Peer(pipe, server: true);
        if (WorkerId.From(owner) != entry.Worker) return DesktopMcp.Error("desktop_unavailable");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var command = new Command(name, new(args));
            await writer.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), timeout.Token);
            var line = await reader.ReadLineAsync(timeout.Token) ?? throw new IOException();
            var result = JsonSerializer.Deserialize<CallToolResult>(line, McpJsonUtilities.DefaultOptions) ?? throw new IOException();
            await writer.WriteLineAsync("ok".AsMemory(), timeout.Token);
            return result;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return DesktopMcp.Error("operation_uncertain");
        }
    }

    internal static void VerifyClient(PipeStream pipe)
    {
        using var peer = ResidentControl.Peer(pipe, server: false);
        if (!string.Equals(peer.ProcessName, ProductNames.Command, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("只接受智能体客户端的操作。");
    }

    internal static async Task Handle(NamedPipeServerStream pipe, DesktopSession session, Action<PipeStream> verify,
        CancellationToken ct)
    {
        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        io.CancelAfter(TimeSpan.FromSeconds(4));
        bool performing = false;
        try
        {
            verify(pipe);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var line = await reader.ReadLineAsync(io.Token);
            if (line == null || JsonSerializer.Deserialize<Command>(line) is not { } command) return;
            io.CancelAfter(Timeout.InfiniteTimeSpan);
            performing = true;
            var response = await session.Perform(command, ct);
            performing = false;
            io.CancelAfter(TimeSpan.FromSeconds(5));
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(response, McpJsonUtilities.DefaultOptions).AsMemory(), io.Token);
            await reader.ReadLineAsync(io.Token);
        }
        catch (Exception ex) when (!performing && !ct.IsCancellationRequested && ex is IOException or JsonException or
            InvalidOperationException or ArgumentException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            // A client can cancel its wait after an action started. Do not replay the action.
        }
        finally { pipe.Disconnect(); }
    }
}
