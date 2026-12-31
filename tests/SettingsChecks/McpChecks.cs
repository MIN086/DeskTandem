using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;

internal static partial class Program
{
    private static void CheckMcp(string directory)
    {
        var tasks = new McpTasks(directory);
        var service = new DesktopMcp(true, tasks);
        JsonElement Call(string name, object args, bool error = false)
        {
            var result = service.Call(new()
            {
                Name = name, Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))
            }, default).AsTask().GetAwaiter().GetResult();
            Require(result.IsError == error, name + " result type");
            return result.StructuredContent!.Value;
        }

        using var self = Process.GetCurrentProcess();
        var worker = WorkerId.From(self);
        var request = Guid.NewGuid();
        string token = $"{request:N}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}";
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        string active = Path.Combine(directory, "active.json");
        string archive = Path.Combine(directory, $"{request:N}.json");
        var entry = new TaskEntry(request, digest, worker, new("waiting_for_login"));
        try
        {
            DeskSettings.WriteJson(active, entry);
            Require(ResidentDesktop.OwnsStartup(request, entry) &&
                !ResidentDesktop.OwnsStartup(request, entry with { Cancel = true }) &&
                !ResidentDesktop.OwnsStartup(request, entry with { View = new("cleaning_up") }) &&
                !ResidentDesktop.OwnsStartup(request, entry with { Worker = worker with { Started = 0 } }) &&
                !ResidentDesktop.OwnsStartup(Guid.NewGuid(), entry), "Withdraw only a pending creation");
            var pending = new McpWorker(tasks, new(request, worker, false)) { DesktopPending = true };
            pending.LoginPrompt(true);
            Require(pending.WaitingForUser && tasks.Current()?.View.Status == "waiting_for_login" &&
                pending.Finish(1, true).Status == "cleanup_required", "Pending login is visible and cannot claim cleanup");
            pending.LoginPrompt(false);
            Require(!pending.WaitingForUser && tasks.Current()?.View.Status == "starting", "Prompt closes before use");
            DeskSettings.WriteJson(active, entry);
            var status = Call("desktop_status", new { });
            Require(status.GetProperty("status").GetString() == "busy" && !status.ToString().Contains(request.ToString("N")) &&
                !File.ReadAllText(active).Contains(token), "Busy status and local journal never disclose the task token");
            void Reject(string name, object args, string code) =>
                Require(Call(name, args, true).GetProperty("error").GetString() == code, name + " must reject " + code);
            Reject("desktop_open", new { request_id = request, path = "untrusted" }, "invalid_arguments");
            Reject("desktop_open", new { request_id = "../request" }, "invalid_arguments");
            foreach (object options in new object[] { new { request_id = request, width = 1280 },
                new { request_id = request, width = 1281, height = 720 }, new { request_id = request, scale = 110 },
                new { request_id = request, clipboard = true }, new { request_id = request, width = 1280, height = 479 } })
                Reject("desktop_open", options, "invalid_arguments");
            foreach (var title in new[] { "", "   ", "bad\nname", new string('a', 65) })
                Reject("desktop_open", new { request_id = request, title }, "invalid_arguments");
            Reject("desktop_open", new { request_id = request, title = "回归测试" }, "duplicate_request");
            Reject("desktop_start_test", new { profile = "probe", request_id = Guid.NewGuid() }, "unknown_tool");
            Reject("desktop_get_task", new { task_id = token, wait_ms = 5001 }, "invalid_arguments");
            var range = Call("desktop_get_task", new { task_id = token, wait_ms = 10000 }, true);
            Require(range.TryGetProperty("field", out var field) && field.ValueEquals("wait_ms") &&
                range.GetProperty("maximum").GetInt32() == 5000 && range.GetProperty("hint").GetString()!.Contains("5000") &&
                !range.GetRawText().Contains(token), "Polling error identifies the field and its limit without the token");
            Require(Call("desktop_get_task", new { task_id = token, waitMs = 1000 }, true)
                .GetProperty("field").ValueEquals("wait_ms"), "State polling uses the snake_case field");
            Reject("desktop_get_task", new { task_id = token, wait_ms = -1 }, "invalid_arguments");
            Reject("desktop_get_task", new { task_id = token, wait_ms = 1.25 }, "invalid_arguments");
            Reject("desktop_cancel_task", new { task_id = token, wait_ms = 1 }, "invalid_arguments");
            Reject("desktop_cancel_task", new { task_id = token[..33] + new string('0', 64) }, "task_not_found");
            Reject("desktop_get_task", new { task_id = request }, "task_not_found");
            Reject("seat_exec", new { }, "unknown_tool");
            CheckDesktopActions(tasks, entry, token);
            using var wait = new CancellationTokenSource();
            var query = tasks.Query(token, false, 5000, wait.Token);
            wait.Cancel();
            try { query.GetAwaiter().GetResult(); throw new Exception("Wait did not cancel"); }
            catch (OperationCanceledException) { }
            Require(Call("desktop_get_task", new { task_id = token }).GetProperty("status").GetString() == "waiting_for_login",
                "Cancelling a poll must not cancel the underlying task");
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            IEnumerable<Guid> SlowClear()
            {
                entered.Set();
                resume.Wait(TimeSpan.FromSeconds(5));
                yield break;
            }
            var clearing = Task.Run(() => tasks.ClearArchive(SlowClear()));
            try
            {
                Require(entered.Wait(2000) && Task.Run(() => tasks.Update(request, row => row.View)).Wait(1500),
                    "Slow history work must not block a heartbeat");
            }
            finally { resume.Set(); clearing.GetAwaiter().GetResult(); }
            var other = new McpTasks(directory);
            var cancel = other.Query(token, true, 0, default).GetAwaiter().GetResult();
            Require(cancel is { Done: false, Status: "cancelling" } && tasks.Update(request, _ => new("running")).Cancel,
                "Cancellation survives a racing progress update");
            var run = new McpWorker(tasks, new(request, worker, true)) { Reuse = true, JobPending = true };
            Require(run.Finish(0, true).Status == "cleanup_required", "Lost borrowed jobs never report cancellation");
            run.JobPending = false;
            tasks.Update(request, current => run.Finish(1, current.Cancel));
            Require(!File.Exists(active) && File.Exists(archive), "Finished task archived");
            Require(Call("desktop_cancel_task", new { task_id = token }).GetProperty("status").GetString() == "cancelled",
                "Completed cancellation is idempotent");
            File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddDays(-2));
            Reject("desktop_get_task", new { task_id = token }, "task_not_found");
            Reject("desktop_open", new { request_id = request }, "duplicate_request");
            DeskSettings.WriteJson(active, entry with { Request = Guid.NewGuid(), Worker = worker with { Started = 0 } });
            Require(Call("desktop_status", new { }).GetProperty("status").GetString() == "cleanup_required",
                "Reused PID does not establish worker ownership");
            Reject("desktop_open", new { request_id = Guid.NewGuid() }, "cleanup_required");
            // After a restart the PID can belong to a system process that this user may not query.
            using (var system = Process.GetProcessesByName("services").First())
                DeskSettings.WriteJson(active, entry with { Request = Guid.NewGuid(), Worker = new(system.Id, 0) });
            Require(Call("desktop_status", new { }).GetProperty("status").GetString() == "cleanup_required",
                "A PID reused by a protected process is not our worker");
            DeskSettings.WriteJson(active, entry);
            CheckHeartbeat(tasks, new(tasks, new(request, worker, true)), active);
            var lost = new McpWorker(tasks, new(request, worker with { Started = 0 }, false));
            try { lost.BeginLogin(); throw new Exception("Disconnected clients cannot show a login prompt"); }
            catch (OperationCanceledException) { }
            Require(lost.Finish(1, true).Reason == "client_disconnected", "Login request records the disconnect");
            CheckViewerStop(tasks, active, entry).GetAwaiter().GetResult();
            CheckQueue();
            CheckMcpTransport().GetAwaiter().GetResult();
            Console.WriteLine("MCP admission, privacy, task ownership, cancellation and crash detection passed.");
        }
        finally
        {
            File.Delete(active);
            File.Delete(archive);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private static void CheckQueue()
    {
        var folder = Directory.CreateTempSubdirectory("DeskTandem.Queue.");
        // Started after this process, so its task is behind ours although its id sorts first.
        using var later = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p x=")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        try
        {
            var tasks = new McpTasks(folder.FullName);
            using var self = Process.GetCurrentProcess();
            var worker = WorkerId.From(self);
            var gone = worker with { Started = 0 };
            string Queued(Guid id) => Path.Combine(folder.FullName, $"{id:N}.queued");
            string active = Path.Combine(folder.FullName, "active.json");
            static string Token(Guid id) => $"{id:N}.{new string('A', 64)}";
            void Add(Guid id, WorkerId owner) => DeskSettings.WriteJson(Queued(id), new TaskEntry(id,
                Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Token(id)))), owner, new("queued")));
            TaskView Read(Guid id) => tasks.Resolve(Token(id))!.View;
            void Fill(string path, TaskEntry entry) => DeskSettings.WriteJson(path, entry);

            Guid first = new(9, 0, 0, new byte[8]), second = new(1, 0, 0, new byte[8]), running = Guid.NewGuid();
            Fill(active, new TaskEntry(running, "digest", worker, new("ready")));
            Add(second, WorkerId.From(later));
            Add(first, worker);
            Require(Read(first) is { Status: "queued", Position: 1, Done: false } && Read(second).Position == 2 &&
                tasks.Resolve(Token(first)[..^1] + "B") == null, "Queued tasks keep their order and need their own token");
            Require(tasks.Advance(first, worker, "available") == "waiting", "Nobody passes the running task");
            tasks.Update(running, _ => new("completed", true, "complete"));
            Require(tasks.Availability(default).GetAwaiter().GetResult() == "busy" &&
                tasks.Advance(second, worker, "available") == "waiting" && tasks.Advance(first, worker, "busy") == "next",
                "A freed desktop goes to the first task in line, not to a newcomer");
            Require(tasks.Advance(first, worker, "available") == "active" && Read(first) is { Status: "starting", Position: null } &&
                tasks.Current() is { Began: not null } && !File.Exists(Queued(first)) && Read(second).Position == 1,
                "The next task takes over and the line moves up");
            Require(tasks.Advance(first, worker, "busy") == "active", "A task admitted directly does not wait");

            Require(tasks.Resolve(Token(second), cancel: true)!.View is { Status: "cancelled", Done: true, Cleanup: "complete", Reason: null } &&
                tasks.Advance(second, worker, "available") == "left" && Read(second).Status == "cancelled" &&
                tasks.Current()!.Request == first, "Cancelling in the queue leaves the running task alone");
            var stopped = Guid.NewGuid();
            Add(stopped, worker);
            Require(tasks.Stop(stopped) && Read(stopped).Reason == "stopped_by_user", "The user can stop a queued task");

            var idle = Guid.NewGuid();
            Add(idle, worker);
            File.SetLastWriteTimeUtc(Queued(idle), DateTime.UtcNow - McpTasks.QueueIdle - TimeSpan.FromMinutes(1));
            Read(idle);
            Require(tasks.Advance(idle, worker, "busy") == "waiting", "Polling keeps the place");
            File.SetLastWriteTimeUtc(Queued(idle), DateTime.UtcNow - McpTasks.QueueIdle - TimeSpan.FromMinutes(1));
            Require(tasks.Advance(idle, worker, "busy") == "left" && Read(idle) is { Status: "failed", Reason: "idle_timeout" },
                "A forgotten task leaves the queue");
            var orphan = Guid.NewGuid();
            Add(orphan, worker);
            Require(tasks.Advance(orphan, gone, "busy") == "left" && Read(orphan) is { Status: "cancelled", Reason: "client_disconnected" },
                "A closed client leaves the queue");
            var dead = Guid.NewGuid();
            Add(dead, gone);
            Require(Read(dead) is { Status: "failed", Reason: "worker_lost", Cleanup: "complete" } && tasks.Waiting().Length == 0,
                "A lost worker cannot block the queue");

            var blocked = Guid.NewGuid();
            Add(blocked, worker);
            Fill(active, new TaskEntry(running, "digest", gone, new("ready")));
            Require(tasks.Advance(blocked, worker, "busy") == "left" && Read(blocked) is { Done: true, Reason: "cleanup_required" },
                "Queued agents learn that the desktop needs the user");

            Fill(active, new TaskEntry(running, "digest", worker, new("ready")));
            File.WriteAllText(Queued(Guid.NewGuid()), "{}");
            for (int i = 0; i < McpTasks.QueueLimit; i++) Add(new Guid(i + 1, 1, 0, new byte[8]), worker);
            Require(tasks.Start(new Guid(1, 1, 0, new byte[8]), true, default).GetAwaiter().GetResult() == (null, "duplicate_request") &&
                tasks.Start(Guid.NewGuid(), true, default).GetAwaiter().GetResult() == (null, "busy") &&
                tasks.Waiting().Length == McpTasks.QueueLimit, "A full queue refuses more tasks and a damaged record is skipped");
        }
        finally
        {
            later.StandardInput.Close();
            later.WaitForExit(5000);
            folder.Delete(true);
        }
    }

    private static void CheckHeartbeat(McpTasks tasks, McpWorker work, string active)
    {
        using var cancel = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(() => work.Monitor(cancel, stop.Token));
        using (File.Open(active, FileMode.Open, FileAccess.Read, FileShare.None))
            Require(!cancel.Token.WaitHandle.WaitOne(1000) && !work.RestoreFailed, "A briefly locked record keeps the task");
        Require(tasks.Stop(work.Request) && cancel.Token.WaitHandle.WaitOne(3000) && watch.Wait(1000) && !work.RestoreFailed,
            "The heartbeat still sees a stop after the lock");
    }

    private static async Task CheckViewerStop(McpTasks tasks, string active, TaskEntry entry)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var current = new ResidentStatus("ad-b", 5, 555, 777, "idle", 15);
        int stops = 0;
        Task<int> End(string channel, int session, int viewer) => ResidentControl.StopViewer(channel, session, viewer, tasks,
            () => Task.FromResult<ResidentStatus?>(current), _ => { stops++; return Task.CompletedTask; }, limit.Token);
        var running = entry with { View = new("ready"), Desktop = new(3, true, "", "ad-a", 333) };
        DeskSettings.WriteJson(active, running);
        Require(await End("ad-b", 5, 777) == 2 && await End("ad-a", 7, 333) == 2 && !tasks.Current()!.Cancel, "An unrelated task cannot be stopped");
        var ending = End("ad-a", 3, 333);
        Require(tasks.Current()!.Cancel, "Original task receives cancellation");
        File.Delete(active);
        Require(await ending == 2 && stops == 0, "Do not follow a replacement desktop");
        Require(await End("ad-b", 5, 777) == 0 && stops == 1, "Confirmed idle desktop ends once");
    }

    private static void CheckDesktopActions(McpTasks tasks, TaskEntry entry, string token)
    {
        static Dictionary<string, JsonElement> Args(object value) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value))!;
        var service = new DesktopMcp(true, tasks);
        void Reject(string name, object value, string expected)
        {
            var result = service.Call(new() { Name = name, Arguments = Args(value) }, default).AsTask().GetAwaiter().GetResult();
            Require(result.IsError == true && result.StructuredContent?.GetProperty("error").GetString() == expected, name);
        }
        Reject("desktop_open", new { request_id = entry.Request }, "duplicate_request");
        Reject("desktop_open", new { request_id = Guid.NewGuid(), reuse = true }, "invalid_arguments");
        Reject("desktop_windows", new { task_id = token }, "desktop_not_ready");
        Reject("desktop_release", new { task_id = token[..33] + new string('F', 64) }, "task_not_found");
        Reject("desktop_run", new { task_id = token, path = "app.exe" }, "invalid_arguments");
        Reject("desktop_run", new { task_id = token, path = @"\\host\share\app.exe" }, "invalid_arguments");
        Reject("desktop_exec", new { task_id = token, path = "dotnet.exe", args = new object[] { "test", 42 } }, "invalid_arguments");
        Reject("desktop_exec", new { task_id = token, path = "dotnet.exe", env = new { } }, "invalid_arguments");
        Reject("desktop_exec", new { task_id = token, path = "dotnet.exe", args = Enumerable.Repeat("a", 255).ToArray() }, "invalid_arguments");
        Require(DesktopActions.ValidateAction("desktop_exec", Args(new { task_id = token, path = "dotnet.exe",
            args = Enumerable.Repeat("a", 254).ToArray() })) == null, "exec leaves room for the UTF-8 launcher arguments");
        Reject("desktop_key", new { task_id = token, keys = "Tab" }, "invalid_arguments");
        Reject("desktop_window", new { task_id = token, windowId = "w", action = "kill" }, "invalid_arguments");
        Reject("desktop_observe", new { task_id = token, windowId = "w", includeScreenshot = true }, "invalid_arguments");
        Reject("desktop_job", new { task_id = token, action = "list", maxChars = 99999 }, "invalid_arguments");
        var noted = tasks.Current()!;
        Require(noted.Actions == 10 && noted.Failures!.Length == 10 && noted.Failures[0] is { Tool: "desktop_windows", Error: "desktop_not_ready" } &&
            noted.Failures.All(f => f.Tool is not ("desktop_open" or "desktop_release")), "Task tool calls are noted without lifecycle calls or forged tokens");
        Reject("desktop_job", new { task_id = token, action = "cancel" }, "invalid_arguments");
        Reject("desktop_wait", new { task_id = token, windowId = "w" }, "invalid_arguments");
        Reject("desktop_window", new { task_id = token, windowId = "w", action = "move", x = 2 }, "invalid_arguments");
        Reject("desktop_element", new { task_id = token, snapshotId = "s", elementId = "e", action = "set_value" }, "invalid_arguments");
        Reject("desktop_stop", new { task_id = token }, "unknown_tool");
        var redacted = tasks.Current()!;
        Require(redacted.Failures!.Last().Tool == "unknown_tool" &&
            !new AgentDesk.Settings.TaskRow(redacted with { Failures = [new(DateTime.UtcNow, "old-sensitive", "unknown_tool")] })
                .Details(true).Contains("old-sensitive"), "Unknown names stay out of storage and older diagnostics");
        var wrongWait = DesktopActions.ValidateAction("desktop_job", Args(new
            { task_id = token, jobId = "job", action = "read", waitMs = 12000 }))!.StructuredContent!.Value;
        Require(wrongWait.GetProperty("maximum").GetInt32() == 10000 && wrongWait.GetProperty("field").ValueEquals("waitMs") &&
            DesktopActions.ValidateAction("desktop_job", Args(new { task_id = token, jobId = "job", action = "read", waitMs = 10000 })) == null,
            "Job wait and task polling have distinct limits");
        var unknown = DesktopActions.ValidateAction("desktop_exec", Args(new { task_id = token, path = "cmd.exe", privateName = "privateValue" }));
        Require(unknown?.IsError == true && !unknown.StructuredContent.ToString()!.Contains("private") &&
            !unknown.StructuredContent.ToString()!.Contains(token), "Never reflect untrusted parameter names or values");
        Require(DesktopActions.ValidateAction("desktop_exec", Args(new { task_id = token, path = "dotnet.exe", args = new[] { "test" }, cwd = @"D:\Example" })) == null &&
            DesktopActions.ValidateAction("desktop_run", Args(new { task_id = token, path = @"C:\Tools\Example.exe" })) == null, "General launch parameters");
        foreach (string reason in new[] { " ", "\n", "\u3000" })
            Require(DesktopActions.ValidateAction("desktop_request_help", Args(new { task_id = token, reason }))?
                .StructuredContent?.GetProperty("field").ValueEquals("reason") == true, "The viewer drops blank help requests");
        Require(DesktopActions.ValidateAction("desktop_request_help", Args(new { task_id = token, reason = "请确认" })) == null, "Help reason");
        var windows = JsonSerializer.SerializeToElement(new { windows = new[] { new
        {
            windowId = "w", pid = 31, enabled = true, foreground = true, minimized = false,
            bounds = new { x = 4, y = 7, width = 30, height = 10 }
        } } });
        string? Blocked(JsonElement list, object args) => DesktopWindows.CheckInput(list, Args(args))?
            .StructuredContent!.Value.GetProperty("reason").GetString();
        Require(Blocked(windows, new { windowId = "w", x = 4, y = 16 }) == null &&
            Blocked(windows, new { windowId = "other" }) == "stale_window" &&
            Blocked(windows, new { windowId = "w", x = 3, y = 7 }) == "coordinates_outside_window" &&
            Blocked(windows, new { windowId = "w", fromX = 4, fromY = 9, toX = 34, toY = 10 }) == "coordinates_outside_window",
            "Input requires a live foreground target and coordinates within its bounds");
        Require(Blocked(FocusList("disabled"), new { windowId = "w" }) == "target_disabled" &&
            Blocked(FocusList("minimized"), new { windowId = "w" }) == "target_minimized" &&
            Blocked(FocusList("background"), new { windowId = "w" }) == "target_not_foreground",
            "Distinguish blocked owners, minimized windows and background targets");
        CheckWindowFocus().GetAwaiter().GetResult();
        var references = new DesktopReferences();
        var window = Args(new { windowId = "w" });
        var element = Args(new { snapshotId = "sample" });
        var observation = JsonSerializer.SerializeToElement(new { snapshotId = "sample", windowId = "w" });
        Require(!references.Accept("window", window) && !references.Accept("element", element), "No inherited references");
        references.Observe("windows", windows);
        Require(references.Accept("observe", window), "Newly listed window");
        references.Observe("observe", observation);
        references.ForgetSnapshot();
        Require(!references.Accept("element", element), "Asking for help invalidates earlier observations");
        references.Observe("observe", observation);
        Require(references.Accept("element", element) && !references.Accept("element", element), "Snapshot is single-use");
        references.Observe("wait", observation);
        Require(references.Accept("key", window) && !references.Accept("element", element), "Input invalidates observations");
        references.Observe("observe", JsonSerializer.SerializeToElement(new { snapshotId = "sample", expiresInSeconds = 0 }));
        Require(!references.Accept("element", element), "Reject expired snapshots before dispatch");
        var second = Args(new { windowId = "second" });
        var listB = JsonSerializer.SerializeToElement(new { windows = new[] { new { windowId = "second", pid = 32 } } });
        var empty = JsonSerializer.SerializeToElement(new { windows = Array.Empty<object>() });
        references.Observe("observe", observation);
        Require(references.Accept("windows", Args(new { pid = 32 })), "Allow filtered window enumeration");
        references.Observe("windows", listB, Args(new { pid = 32 }));
        Require(references.Accept("element", element), "Reading another window list keeps the current snapshot");
        references.Observe("windows", empty, Args(new { pid = 31, query = "no match" }));
        Require(references.Accept("window", window) && references.Accept("observe", second) &&
            references.Pid("w") == 31 && references.Pid("second") == 32, "Disjoint PID or title queries retain live targets");
        references.Observe("observe", observation);
        references.Observe("windows", empty, Args(new { pid = 31 }));
        Require(!references.Accept("element", element), "A missing window also invalidates its snapshot");
        Require(!references.Accept("window", window) && references.Accept("window", second), "PID refresh drops only closed windows of that process");
        references.Observe("windows", windows);
        Require(!references.Accept("window", second) && references.Accept("window", window), "Full enumeration removes missing windows");
        Require(DesktopWindows.Stale(false).StructuredContent!.Value.GetProperty("reason").ValueEquals("stale_window") &&
            DesktopWindows.Stale(true).StructuredContent!.Value.GetProperty("reason").ValueEquals("stale_snapshot"),
            "Window and control recovery instructions are distinct");
        Require(DesktopActions.ValidateAction("desktop_type", Args(new { task_id = token, windowId = "w", text = new string('a', 2100) })) != null &&
            DesktopActions.ValidateAction("desktop_scroll", Args(new { task_id = token, windowId = "w" })) != null, "Input time and scroll target");
        var job = JsonSerializer.SerializeToElement(new { jobs = new[] { new
        {
            jobId = "sample", agentId = "private", leaseToken = "private", stdout = "ok", outputTruncated = true
        } } });
        string json = JsonSerializer.Serialize(DesktopSession.JobResult(job));
        Require(!json.Contains("private") && json.Contains("sample") && json.Contains("outputTruncated") &&
            !json.Contains("encodingHint"), "Job reply fields");
        foreach (string stream in new[] { "stdout", "stderr" })
        {
            var page = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [stream] = "值\uFFFD", ["cursor"] = "42" });
            var reply = JsonSerializer.SerializeToElement(DesktopSession.JobResult(page));
            Require(reply.GetProperty("encodingHint").GetString()!.Contains("-X utf8") &&
                reply.GetProperty(stream).ValueEquals("值\uFFFD") && reply.GetProperty("cursor").ValueEquals("42"),
                "Flag possible encoding loss without changing job output or pagination");
        }
        var run = new McpWorker(tasks, new(entry.Request, entry.Worker, true)) { Reuse = true };
        run.Ready(new TaskDesktop(11, true, "1920 × 1080，缩放 100%", "ad-test", 999));
        Require(run.Owns(token) && !run.Owns("wrong") && tasks.Resolve(token)?.View is { Session: 11, Reused: true },
            "Only the private task token can operate a ready session");
        tasks.Update(entry.Request, _ => entry.View);
        Require(!run.Owns(token), "A non-ready session cannot receive commands");
        run.RestoreFailed = true;
        Require(run.Finish(0, false).Status == "cleanup_required", "Early restoration failure blocks admission");
    }

    private static JsonElement FocusList(string state) => JsonSerializer.SerializeToElement(new
    {
        windows = new[] { new
        {
            windowId = state == "missing" ? "new-window" : "w", pid = 31, enabled = state != "disabled",
            minimized = state == "minimized", foreground = state == "ready"
        } }
    });

    private static async Task CheckWindowFocus()
    {
        async Task Verify(string[] states, string[] expected, string? reason = null, bool refuse = false)
        {
            var calls = new List<string>();
            var list = new Queue<string>(states);
            var result = await DesktopWindows.Focus("w", () => Task.FromResult(FocusList(list.Dequeue())), action =>
            {
                calls.Add(action);
                return refuse ? Task.FromException(new InvalidOperationException("private")) : Task.CompletedTask;
            }, default);
            var body = result.StructuredContent!.Value;
            Require(calls.SequenceEqual(expected) && list.Count == 0 && !body.GetRawText().Contains("private") &&
                (reason == null ? result.IsError == false && body.GetProperty("foreground").GetBoolean() :
                    result.IsError == true && body.GetProperty("reason").ValueEquals(reason)), "Focus transition " + string.Join("/", states));
        }
        await Verify(["ready"], []);
        await Verify(["disabled"], [], "target_disabled");
        await Verify(["missing"], [], "stale_window");
        await Verify(["background", "ready"], ["focus"], refuse: true);
        await Verify(["background", "disabled"], ["focus"], "target_disabled");
        await Verify(["background", "background", "missing"], ["focus", "raise"], "stale_window");
        await Verify(["minimized", "minimized", "ready"], ["focus", "restore"]);
        await Verify(["background", "background", "background", "ready"], ["focus", "raise", "focus"]);
        await Verify(["background", "background", "background", "background"], ["focus", "raise", "focus"],
            "target_not_foreground", refuse: true);
    }

    // Mirrors Anode's seat_exec: hidden console, piped output decoded as UTF-8.
    private static void CheckExecUtf8()
    {
        static (int Exit, string Output, string Error) Run(params string[] arguments) => RunIn(null, arguments);
        static (int Exit, string Output, string Error) RunIn(string? folder, params string[] arguments)
        {
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = folder ?? ""
            };
            info.Environment.Remove("NoDefaultCurrentDirectoryInExePath"); // Some agents set it for their own children.
            info.ArgumentList.Add("exec-utf8");
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            Require(process.WaitForExit(15000), "exec-utf8 finishes");
            return (process.ExitCode, output, error.Result);
        }
        var cmd = Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "echo", "中文输出&exit", "7");
        Require(cmd.Exit == 7 && cmd.Output.Contains("中文输出") && !cmd.Output.Contains('\uFFFD'), "Console output reaches Anode as UTF-8");
        var missing = Run(@"C:\Missing\DeskTandem-none.exe");
        Require(missing.Exit == 1 && missing.Error.StartsWith("DeskTandem execution: ") && !missing.Error.Contains('\uFFFD'),
            "Missing executable reports a readable error");
        var repository = Directory.CreateTempSubdirectory("DeskTandem.Exec.");
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), Path.Combine(repository.FullName, "whoami.exe"));
            Require(RunIn(repository.FullName, "whoami.exe").Output.Contains('\\'), "A bare name never runs a copy in the working directory");
            Require(RunIn(repository.FullName, Path.Combine(repository.FullName, "whoami.exe")) is { Exit: 0 } local &&
                !local.Output.Contains('\\'), "An absolute path still runs it");
            Require(RunIn(repository.FullName, "cmd.exe", "/d", "/c", "if defined NoDefaultCurrentDirectoryInExePath exit 9").Exit == 0,
                "The target keeps its own environment");
        }
        finally { repository.Delete(true); }
    }

    private static async Task CheckMcpTransport()
    {
        CheckExecUtf8();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        foreach (string[] retired in new[] { new[] { "mcp", "--no-prompt" }, ["mcp", "--mycodex", @"E:\MyCodex"] })
        {
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true
            };
            foreach (string argument in retired) info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            process.StandardInput.Close();
            string usage = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            Require(process.ExitCode == 2 && usage.Contains("mcp --desktop"), "Fixed test modes are gone");
        }
        await using var desktop = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "DeskTandem", Command = Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile),
            Arguments = ["mcp", "--desktop", "--no-prompt"]
        }), cancellationToken: ct);
        var general = await desktop.ListToolsAsync(cancellationToken: ct);
        var open = general.Single(t => t.Name == "desktop_open").JsonSchema;
        Require(open.GetProperty("properties").GetProperty("title").GetProperty("maxLength").GetInt32() == 64 &&
            !open.GetProperty("required").EnumerateArray().Any(v => v.ValueEquals("title")), "Optional task title");
        var exec = general.Single(t => t.Name == "desktop_exec");
        Require(exec.Description.Contains("UTF-8") && exec.Description.Contains("-X utf8") &&
            exec.Description.Contains("-I"), "Explain how to get UTF-8 output from isolated Python");
        foreach (var (name, limit) in new[] { ("desktop_exec", 254), ("desktop_run", 256) })
        {
            var schema = general.Single(t => t.Name == name).JsonSchema;
            Require(schema.GetProperty("properties").GetProperty("args").GetProperty("maxItems").GetInt32() == limit,
                name + " publishes its actual argument limit");
            // An invalid task ID lets us test admission without ever starting an executable.
            var args = new Dictionary<string, object?> { ["task_id"] = "unused", ["path"] = @"C:\Missing\sample.exe" };
            args["args"] = Enumerable.Repeat("a", limit).ToArray();
            var accepted = await desktop.CallToolAsync(name, args, cancellationToken: ct);
            Require(accepted.StructuredContent!.Value.GetProperty("error").ValueEquals("task_not_found"),
                name + " accepts exactly the advertised number of arguments");
            args["args"] = Enumerable.Repeat("a", limit + 1).ToArray();
            var rejected = await desktop.CallToolAsync(name, args, cancellationToken: ct);
            var error = rejected.StructuredContent!.Value;
            Require(rejected.IsError == true && error.GetProperty("error").ValueEquals("invalid_arguments") &&
                error.GetProperty("field").ValueEquals("args") && error.GetProperty("maximum").GetInt32() == limit &&
                error.GetProperty("hint").GetString()!.Contains(limit.ToString()), name + " reports the advertised limit");
        }
        var invalid = await desktop.CallToolAsync("desktop_get_task", new Dictionary<string, object?>
        {
            ["task_id"] = "unused", ["wait_ms"] = 10000
        }, cancellationToken: ct);
        Require(invalid.IsError == true && invalid.StructuredContent!.Value.GetProperty("maximum").GetInt32() == 5000 &&
            general.Single(t => t.Name == "desktop_get_task").Description.Contains("wait_ms=5000"),
            "Published stdio contract explains the task wait limit");
        Require(general.Select(t => t.Name).Order().SequenceEqual(new[]
        {
            "cancel_task", "click", "drag", "element", "exec", "get_task", "job", "key", "move", "observe",
            "open", "processes", "release", "request_help", "run", "screenshot", "scroll", "status", "type", "wait", "window", "windows"
        }.Select(action => "desktop_" + action)), "MCP stdio exposes the general desktop tools");
    }
}
