using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Help is the outcome of the agent's last help request: done, timeout or unavailable.
internal sealed record TaskView(string Status, bool Done = false, string Cleanup = "pending", string? Reason = null,
    int? Session = null, bool? Reused = null, string? Help = null);

internal sealed record WorkerId(int Pid, long Started)
{
    internal static WorkerId From(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks);

    internal bool Alive()
    {
        try
        {
            using var process = Process.GetProcessById(Pid);
            return !process.HasExited && From(process) == this;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        // Workers run as this user, so a process that denies access only reused the PID, for example after a restart.
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 5) { return false; }
    }
}

// ByUser marks a stop by the local user, so the agent learns it should not simply retry.
// Client is the name the MCP client gave; Actions and Failures summarize tool calls for the local history.
internal sealed record TaskEntry(Guid Request, string Digest, WorkerId Worker, TaskView View, bool Cancel = false,
    bool ByUser = false, string? Client = null, int Actions = 0, TaskStep[]? Failures = null,
    string? Title = null, TaskDesktop? Desktop = null);
internal sealed record TaskDesktop(int Session, bool Reused, string? Display, string? Channel = null, int Viewer = 0);
internal sealed record TaskStep(DateTime Time, string Tool, string Error);
internal sealed record WorkOrder(Guid Request, WorkerId Owner, bool NoPrompt, DesktopOptions? Options = null);

// All stdio clients in a Windows session share one atomic admission record. No lock spans an await.
internal sealed class McpTasks
{
    private static readonly int Session = Process.GetCurrentProcess().SessionId;
    private readonly string directory;
    private readonly string active;
    private (Guid Request, TaskDesktop Desktop)? assigned;

    internal McpTasks(string? location = null)
    {
        directory = location ?? Path.Combine(DeskSettings.DataDirectory, "mcp-v1", Session.ToString());
        active = Path.Combine(directory, "active.json");
    }

    private string History(Guid request) => Path.Combine(directory, $"{request:N}.json");

    private static T Locked<T>(Func<T> action)
    {
        using var gate = new Mutex(false, @"Local\DeskTandem.Mcp.v1");
        try
        {
            if (!gate.WaitOne(3000)) throw new TimeoutException();
        }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    private static TaskEntry? Read(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entry = JsonSerializer.Deserialize<TaskEntry>(file);
            if (entry?.Worker == null || entry.View == null || entry.Request == Guid.Empty ||
                entry.Worker.Started < 0 || entry.Worker.Started > DateTime.MaxValue.Ticks ||
                entry.Failures?.Any(step => step == null) == true)
                throw new InvalidDataException("任务记录不完整。");
            return entry;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private TaskEntry Save(TaskEntry entry)
    {
        // Only a live task can bring up its viewer. Keep just the session and display for the history.
        if (entry.View.Done && entry.Desktop is { } desktop)
            entry = entry with { Desktop = desktop with { Channel = null, Viewer = 0 } };
        DeskSettings.WriteJson(active, entry);
        if (entry.View.Done && entry.View.Status != "cleanup_required")
            File.Move(active, History(entry.Request));
        return entry;
    }

    private TaskEntry? Active()
    {
        var entry = Read(active);
        if (entry == null || entry.View.Done) return entry;
        if (entry.Worker.Alive()) return entry;
        return Save(entry with { View = new("cleanup_required", true, "unknown", "worker_lost") });
    }

    // Explicit local recovery only. A client losing contact is never proof its desktop or job went away.
    internal bool Recover() => Locked(() =>
    {
        var entry = Active();
        if (entry == null) return true;
        if (!entry.View.Done || entry.Worker.Alive() || Launched() || Program.Child() != null ||
            File.Exists(StartupItems.User.Journal)) return false;
        File.Move(active, History(entry.Request));
        return true;
    });

    private static bool Launched()
    {
        using var handle = EventWaitHandle.TryOpenExisting(Program.LaunchEvent, out var value) ? value : null;
        return handle != null;
    }

    private string? Conflict(Guid? request)
    {
        var entry = Active();
        if (request != null && (entry?.Request == request || File.Exists(History(request.Value)))) return "duplicate_request";
        return entry == null ? null : entry.View.Done ? "cleanup_required" : "busy";
    }

    private static async Task<string> DesktopState(CancellationToken ct)
    {
        if (Session <= 0) return "desktop_unavailable";
        if (!Launched())
        {
            if (Program.Child() != null) return "busy";
            if (File.Exists(StartupItems.User.Journal)) return "cleanup_required";
            return "available";
        }
        // Only an idle kept desktop can take a task. The worker replaces it when the task asks for other options.
        var status = await ResidentControl.Request("status", ct);
        return status?.State == "idle" && status.Session == Program.Child() ? "available" : "busy";
    }

    internal async Task<string> Availability(CancellationToken ct) =>
        Locked(() => Conflict(null)) ?? await DesktopState(ct);

    private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    internal async Task<(string? Token, string? Error)> Start(Guid id, bool noPrompt, CancellationToken ct,
        DesktopOptions? options = null, string? client = null, string? title = null)
    {
        if (Locked(() => Conflict(id)) is string conflict) return (null, conflict);
        var state = await DesktopState(ct);
        if (state != "available") return (null, state);
        return Locked<(string?, string?)>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (Conflict(id) is string error) return (null, error);
            string token = $"{id:N}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}";
            using var self = Process.GetCurrentProcess();
            var order = new WorkOrder(id, WorkerId.From(self), noPrompt, options);
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile))
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "mcp-worker" },
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var worker = Process.Start(info) ?? throw new IOException();
            using var input = worker.StandardInput;
            // The worker waits for this private pipe. It cannot start login before admission is durable.
            Save(new TaskEntry(id, Digest(token), WorkerId.From(worker), new("starting"), Client: Clean(client), Title: Clean(title)));
            input.WriteLine(JsonSerializer.Serialize(order));
            return (token, null);
        });
    }

    internal TaskEntry Update(Guid request, Func<TaskEntry, TaskView> update, TaskDesktop? desktop = null) => Locked(() =>
    {
        var entry = Read(active);
        using var self = Process.GetCurrentProcess();
        if (entry == null || entry.Request != request || entry.Worker != WorkerId.From(self) || entry.View.Done)
            throw new InvalidOperationException("任务已失效。");
        var view = update(entry);
        if (entry.Cancel && !view.Done) view = view with { Status = "cancelling" };
        // A stdio process left running across an upgrade may drop newer fields when it records a tool call.
        // Only the owning worker may restore its own viewer on the next heartbeat.
        if (desktop != null) assigned = (request, desktop);
        if (entry.Desktop == null && assigned is { } known && known.Request == request) desktop = known.Desktop;
        return view == entry.View && desktop == null ? entry : Save(entry with { View = view, Desktop = desktop ?? entry.Desktop });
    });

    internal TaskEntry? Resolve(string token, bool cancel = false) => Locked(() =>
    {
        if (token.Length != 97 || token[32] != '.' || !Guid.TryParseExact(token.AsSpan(0, 32), "N", out var request))
            return null;
        var entry = Active();
        if (entry?.Request != request)
        {
            // Keep the replay marker even after the result capability expires.
            string path = History(request);
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)) return null;
            entry = Read(path);
        }
        if (entry == null || entry.Request != request || entry.Digest != Digest(token)) return null;
        if (cancel && Cancellable(entry)) entry = Cancelled(entry, false);
        return entry;
    });

    // The client chooses its name, so only a short single line of it is kept.
    internal static string? Clean(string? name)
    {
        name = name == null ? null : new string(name.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    // Tool names and error codes only: arguments and results can hold private data.
    internal void Note(string token, string tool, string? error) => Locked(() =>
    {
        if (Active() is not { View.Done: false } entry || entry.Digest != Digest(token)) return false;
        var failures = error == null ? entry.Failures : [.. (entry.Failures ?? []).TakeLast(19), new TaskStep(DateTime.UtcNow, DesktopMcp.DiagnosticTool(tool), error)];
        Save(entry with { Actions = entry.Actions + 1, Failures = failures });
        return true;
    });

    // A short task can start and finish between two UI polls.
    internal DateTime LastChange => Directory.GetLastWriteTimeUtc(directory);

    // Completed records are immutable and published by rename. Scanning the directory must
    // never take the lock used by worker heartbeats. Read tolerates files cleared meanwhile.
    internal List<(TaskEntry Entry, DateTime Ended)> Archive()
    {
        var list = new List<(TaskEntry, DateTime)>();
        if (!Directory.Exists(directory)) return list;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json").Where(f => f.Name != "active.json")
            .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try { if (Read(file.FullName) is { } entry) list.Add((entry, file.LastWriteTimeUtc)); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { } // one bad record hides only itself
        }
        return list;
    }

    // The running task stays. Its agent can no longer read finished results or be told a request id was used.
    internal void ClearArchive(IEnumerable<Guid> requests)
    {
        // Only the confirmed ids, never active.json or later results.
        foreach (var request in requests) File.Delete(History(request));
    }

    internal static bool Cancellable(TaskEntry entry) => !entry.View.Done && !entry.Cancel && entry.View.Status != "cleaning_up";

    private TaskEntry Cancelled(TaskEntry entry, bool byUser) =>
        Save(entry with { Cancel = true, ByUser = byUser, View = entry.View with { Status = "cancelling" } });

    // The local user may stop any task of this Windows session, as its agent can with the token.
    internal bool Stop(Guid request) => Locked(() =>
        Active() is { } entry && entry.Request == request && Cancellable(entry) && Cancelled(entry, true) != null);

    internal TaskEntry? Current() => Locked(Active);

    internal async Task<TaskView?> Query(string token, bool cancel, int waitMs, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var initial = Resolve(token, cancel)?.View;
        while (initial is { Done: false } && timer.ElapsedMilliseconds < waitMs)
        {
            await Task.Delay(Math.Clamp(waitMs - (int)timer.ElapsedMilliseconds, 1, 200), ct);
            var next = Resolve(token)?.View;
            if (next?.Status != initial.Status || next.Done) return next;
        }
        return initial;
    }
}
