using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// The checks need a real child session and an installed client, so tests of the loop supply their own.
internal sealed record SessionRules(Func<McpClient, int, CancellationToken, Task<JsonElement>> CheckSeat,
    Action<PipeStream> VerifyClient, TimeSpan RestoreAfter, TimeSpan IdleLimit)
{
    internal static readonly SessionRules Default = new(Program.CheckSeat, DesktopPipe.VerifyClient,
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
}

// Only this process owns the Anode connection. All actions, checks, renewals and release are serialized.
internal sealed class DesktopSession(McpClient client, int session, McpWorker work, string channel, int viewer,
    SessionRules rules)
{
    private static readonly TimeSpan HelpTimeout = TimeSpan.FromMinutes(15);
    private readonly Stopwatch idle = Stopwatch.StartNew();
    private readonly Stopwatch lease = Stopwatch.StartNew();
    private readonly DesktopReferences references = new();
    private bool released;
    private Task<string>? help;
    private string? prompt;

    internal static async Task Run(McpClient client, int session, McpWorker work, CancellationTokenSource limit,
        StartupFilter? startup, string channel, int viewer, SessionRules? rules = null)
    {
        rules ??= SessionRules.Default;
        var desktop = new DesktopSession(client, session, work, channel, viewer, rules);
        limit.CancelAfter(Timeout.InfiniteTimeSpan);
        var ct = limit.Token;
        using var pipe = DesktopPipe.Listen(work.Request);
        var age = Stopwatch.StartNew();
        var connection = pipe.WaitForConnectionAsync(ct);
        var status = await desktop.Check(ct);
        string? display = null;
        if (status.TryGetProperty("startupDisplay", out var screen) && screen.ValueKind == JsonValueKind.Object &&
            screen.TryGetProperty("width", out var width) && width.TryGetInt32(out int w) &&
            screen.TryGetProperty("height", out var height) && height.TryGetInt32(out int h) &&
            screen.TryGetProperty("scale", out var scale) && scale.TryGetInt32(out int dpi))
            display = $"{w} × {h}，缩放 {dpi}%";
        work.Ready(new TaskDesktop(session, work.Reuse, display, channel, viewer));
        try
        {
            while (!desktop.released)
            {
                if (startup != null && age.Elapsed >= rules.RestoreAfter)
                {
                    work.Restore(startup);
                    startup = null;
                }
                if (desktop.help is { IsCompleted: true } answered)
                {
                    string outcome = await answered;
                    using var handoff = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handoff.CancelAfter(TimeSpan.FromSeconds(10));
                    while (!Guard.InputReturned(await desktop.Check(handoff.Token), desktop.prompt))
                        await Task.Delay(100, handoff.Token);
                    desktop.help = null;
                    desktop.prompt = null;
                    work.Answered(outcome);
                    desktop.idle.Restart();
                }
                if (desktop.help == null && desktop.idle.Elapsed >= rules.IdleLimit)
                {
                    if ((await desktop.Jobs(ct)).Length == 0)
                    {
                        work.Failure = "idle_timeout";
                        throw new TimeoutException();
                    }
                    desktop.idle.Restart();
                }
                var tick = Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (await Task.WhenAny(connection, tick, desktop.help ?? tick) == connection)
                {
                    await connection;
                    await DesktopPipe.Handle(pipe, desktop, rules.VerifyClient, ct);
                    if (!desktop.released) connection = pipe.WaitForConnectionAsync(ct);
                }
                else await desktop.Check(ct);
            }
        }
        finally
        {
            work.Progress("cleaning_up");
            if (work.JobPending)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await desktop.Check(cleanup.Token);
                foreach (string id in await desktop.Jobs(cleanup.Token))
                    await Program.Call(client, "seat_job", cleanup.Token, new()
                    {
                        ["action"] = "cancel", ["jobId"] = id, ["waitMs"] = 2000
                    });
                await desktop.Jobs(cleanup.Token);
            }
        }
    }

    private async Task<JsonElement> Check(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var status = await rules.CheckSeat(client, session, timeout.Token);
        if (help == null && !Guard.InputReturned(status, null))
            throw new InvalidOperationException("查看器仍在等待人工交还操作。");
        string? agent = status.GetProperty("agentId").GetString();
        if (string.IsNullOrEmpty(agent) || status.GetProperty("lease").GetProperty("ownerAgentId").GetString() != agent)
            throw new InvalidOperationException("操作权已变更。");
        if (lease.Elapsed < TimeSpan.FromSeconds(40)) return status;
        await Program.Call(client, "seat_lease", timeout.Token, new() { ["action"] = "renew", ["ttlSeconds"] = 120 });
        lease.Restart();
        return status;
    }

    private async Task<string[]> Jobs(CancellationToken ct)
    {
        if (!work.JobPending) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var list = await Program.Call(client, "seat_job", timeout.Token, new() { ["action"] = "list" });
        var ids = list.GetProperty("jobs").EnumerateArray().Where(job => !job.GetProperty("finished").GetBoolean())
            .Select(job => job.GetProperty("jobId").GetString()!).ToArray();
        work.JobPending = ids.Length > 0;
        return ids;
    }

    internal async Task<CallToolResult> Perform(DesktopPipe.Command command, CancellationToken ct)
    {
        var args = command.Arguments;
        if (DesktopActions.ValidateAction(command.Name, args) is { } invalid) return invalid;
        if (!work.Owns(args["task_id"].GetString()!)) return DesktopMcp.Error("task_not_found");
        args.Remove("task_id");
        idle.Restart();
        await Check(ct);
        if (command.Name == "desktop_request_help")
        {
            // The ledger leaves ready at once, so no other action is accepted until the user answers.
            references.ForgetSnapshot();
            help = AskForHelp(args["reason"].GetString()!, ct);
            work.Asking();
            return DesktopMcp.Reply(new { status = "waiting_for_user", done = false });
        }
        if (command.Name == "desktop_release")
        {
            if ((await Jobs(ct)).Length > 0) return DesktopMcp.Error("jobs_running");
            released = true;
            work.Progress("cleaning_up");
            return DesktopMcp.Reply(new { status = "cleaning_up", done = false });
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(42));
        CallToolResult result;
        try { result = await Act(command.Name["desktop_".Length..], args, timeout.Token); }
        catch (InvalidOperationException) { result = DesktopMcp.Error("action_failed"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = DesktopMcp.Error("operation_uncertain"); }
        await Check(ct);
        return result;
    }

    private async Task<CallToolResult> Act(string action, Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!references.Accept(action, args)) return DesktopWindows.Stale(action == "element");
        if (action is "window" or "observe" or "wait")
        {
            string id = args["windowId"].GetString()!;
            Task<JsonElement> List() => Program.Call(client, "seat_windows", ct, new() { ["pid"] = references.Pid(id) });
            if (action == "window" && args["action"].ValueEquals("focus"))
                return await DesktopWindows.Focus(id, List, operation => Program.Call(client, "seat_window", ct,
                    new() { ["windowId"] = id, ["action"] = operation }), ct);
            if (DesktopWindows.Find(await List(), id) == null) return DesktopWindows.Stale(false);
        }
        if (action is "type" or "key" or "click" or "move" or "drag" or "scroll")
        {
            var windows = await Program.Call(client, "seat_windows", ct);
            if (DesktopWindows.CheckInput(windows, args) is { } rejected) return rejected;
            if (action == "scroll")
            {
                await Program.Call(client, "seat_move", ct, new() { ["x"] = args["x"], ["y"] = args["y"] });
                if (DesktopWindows.CheckInput(await Program.Call(client, "seat_windows", ct), args) is { } changed)
                    return changed;
                args.Remove("x");
                args.Remove("y");
            }
            args.Remove("windowId");
        }
        var input = args.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        if (action == "screenshot")
        {
            input.TryAdd("maxWidth", 1280);
            input.TryAdd("format", "jpeg");
            var capture = await client.CallToolAsync("seat_screenshot", input, cancellationToken: ct);
            return capture.IsError != true && capture.Content.Any(block => block is ImageContentBlock)
                ? new CallToolResult { Content = capture.Content } : DesktopMcp.Error("capture_unavailable");
        }
        if (action == "observe") input.Add("includeScreenshot", false);
        if (action == "exec")
        {
            work.JobPending = true;
            input["args"] = new[] { Program.ExecUtf8, args["path"].GetString()! }
                .Concat(args.TryGetValue("args", out var list) ? list.EnumerateArray().Select(item => item.GetString()!) : []).ToArray();
            input["path"] = Environment.ProcessPath;
        }
        var value = await Program.Call(client, "seat_" + action, ct, input);
        if (value.ValueKind == JsonValueKind.Undefined) return DesktopMcp.Reply(new { ok = true });
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("session", out var actual) && actual.GetInt32() != session)
            throw new InvalidDataException("操作目标与子会话不符。");
        references.Observe(action, value, args);
        if (action == "run")
        {
            if (!value.TryGetProperty("pid", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int pid))
                return DesktopMcp.Error("launch_unconfirmed");
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited || process.SessionId != session) return DesktopMcp.Error("launch_unconfirmed");
            }
            catch (ArgumentException) { return DesktopMcp.Error("launch_unconfirmed"); }
            return DesktopMcp.Reply(new { pid, session });
        }
        return DesktopMcp.Reply(action is "exec" or "job" ? JobResult(value) : value);
    }

    // The viewer of this channel shows the request and hands input to the user. Closing the pipe withdraws it.
    private async Task<string> AskForHelp(string reason, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            using var pipe = new NamedPipeClientStream(".", "DeskTandem.Help.v1." + channel, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(3000, ct);
            if (ResidentControl.ServerId(pipe) != viewer) return "unavailable";
            await Program.PrepareViewer(session, viewer);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            prompt = Guid.NewGuid().ToString("N");
            await writer.WriteLineAsync($"{prompt} {reason.ReplaceLineEndings(" ")}".AsMemory(), ct);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HelpTimeout);
            return await reader.ReadLineAsync(timeout.Token) == "done" ? "done" : "unavailable";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "timeout"; }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unavailable";
        }
    }

    internal static object JobResult(JsonElement value)
    {
        if (value.TryGetProperty("jobs", out var list)) return new { jobs = list.EnumerateArray().Select(JobResult).ToArray() };
        var result = value.EnumerateObject().Where(p => p.Name is "jobId" or "session" or "state" or "finished" or "exitCode" or
            "elapsedMs" or "startedUtc" or "stdout" or "stderr" or "cursor" or "hasMoreOutput" or "outputTruncated")
            .ToDictionary(p => p.Name, p => p.Value);
        // Anode already decoded the bytes. Keep both streams intact and never replay a command to recover its output.
        if (HasReplacement("stdout") || HasReplacement("stderr"))
            result["encodingHint"] = JsonSerializer.SerializeToElement("Output contains U+FFFD. Check that the program writes UTF-8 " +
                "(Python: -X utf8 before the script, -m or -c). Do not automatically repeat commands with side effects.");
        return result;

        bool HasReplacement(string key) => result.TryGetValue(key, out var text) && text.ValueKind == JsonValueKind.String &&
            text.GetString()!.Contains('\uFFFD');
    }
}

// A resident seat can outlive a task. Only references obtained during the current task are usable.
internal sealed class DesktopReferences
{
    private Dictionary<string, int> windows = new(StringComparer.Ordinal);
    private string? snapshot;
    private string? snapshotWindow;
    private long snapshotExpires;

    internal void ForgetSnapshot() => snapshot = null;
    internal int Pid(string id) => windows[id];

    internal void Observe(string action, JsonElement value, Dictionary<string, JsonElement>? filter = null)
    {
        if (action == "windows")
        {
            // Only a complete enumeration can invalidate every prior ID. A PID-only result
            // replaces that process's windows. A title filter cannot prove a window closed.
            var current = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in value.GetProperty("windows").EnumerateArray())
                current[item.GetProperty("windowId").GetString()!] = item.GetProperty("pid").GetInt32();
            if (filter != null && (filter.ContainsKey("query") || filter.ContainsKey("pid")))
            {
                int? refreshPid = filter.ContainsKey("query") ? null : filter["pid"].GetInt32();
                foreach (var pair in windows)
                {
                    if (current.Count >= 256) break; // Match the upstream window reference limit.
                    if (pair.Value != refreshPid) current.TryAdd(pair.Key, pair.Value);
                }
            }
            windows = current;
            if (snapshotWindow == null || !windows.ContainsKey(snapshotWindow)) snapshot = null;
        }
        if (action is "observe" or "wait" && value.TryGetProperty("snapshotId", out var id))
        {
            snapshot = id.GetString();
            snapshotWindow = value.TryGetProperty("windowId", out var target) ? target.GetString() : null;
            snapshotExpires = Environment.TickCount64 + 1000L * (value.TryGetProperty("expiresInSeconds", out var ttl)
                ? ttl.GetInt32() : 90);
        }
    }

    internal bool Accept(string action, Dictionary<string, JsonElement> args)
    {
        if (args.TryGetValue("windowId", out var id) && !windows.ContainsKey(id.GetString()!)) return false;
        if (action == "element" && (args["snapshotId"].GetString() != snapshot || Environment.TickCount64 >= snapshotExpires))
            return false;
        if (action is not ("job" or "processes" or "screenshot" or "windows")) snapshot = null;
        return true;
    }
}
