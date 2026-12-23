using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pipe = System.IO.Pipelines.Pipe;

// Runs the real task loop against a fake Anode server. The seat guard and the task pipe stay in use.
internal static partial class Program
{
    private static async Task CheckSession(StartupFilter conflict)
    {
        await CheckTaskContinues(conflict);
        await CheckIdleDesktop();
        await CheckAbandonedJob();
        Console.WriteLine("Task loop: help, startup restore, idle limit and job cleanup passed.");
    }

    private static async Task CheckTaskContinues(StartupFilter conflict)
    {
        await using var desk = await FakeDesk.Open();
        string channel = "test-" + Guid.NewGuid().ToString("N");
        // The viewer is not the process the task expects, so the request for help is declined.
        await using var viewer = new NamedPipeServerStream("DeskTandem.Help.v1." + channel, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var run = desk.Run(conflict, channel, restoreAfter: TimeSpan.Zero, idle: TimeSpan.FromMinutes(1));
        await desk.Until(run, view => view.Status == "ready");
        var blank = await desk.Send("desktop_request_help", new { task_id = desk.Token, reason = " " });
        Require(blank.IsError == true && desk.View.Status == "ready", "A blank help reason leaves the desktop alone");
        Require(desk.Work.RestoreFailed && !run.IsCompleted, "A failed startup restore does not end the task");
        var asked = await desk.Send("desktop_request_help", new { task_id = desk.Token, reason = "请确认" });
        Require(asked.IsError != true, "Help request accepted");
        await desk.Until(run, view => view is { Status: "ready", Help: "unavailable" });
        var next = await desk.Send("desktop_processes", new { task_id = desk.Token });
        Require(next.IsError != true && desk.Calls.Contains("seat_processes"), "Actions continue after help was declined");
        Require((await desk.Send("desktop_release", new { task_id = desk.Token })).IsError != true, "Release accepted");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Require(desk.Work.Finish(0, false).Status == "cleanup_required", "The result then asks for startup recovery");
    }

    private static async Task CheckIdleDesktop()
    {
        await using var desk = await FakeDesk.Open();
        try
        {
            await desk.Run(null, "test", TimeSpan.FromMinutes(1), idle: TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("An idle desktop must end");
        }
        catch (TimeoutException) { }
        Require(desk.Work.Finish(1, false) is { Status: "failed", Reason: "idle_timeout" }, "Idle desktops report why they ended");
    }

    private static async Task CheckAbandonedJob()
    {
        await using var desk = await FakeDesk.Open();
        // Shorter than the loop's five-second tick, so the first tick after the command reaches the limit.
        var run = desk.Run(null, "test", TimeSpan.FromMinutes(1), idle: TimeSpan.FromSeconds(4));
        await desk.Until(run, view => view.Status == "ready");
        var started = await desk.Send("desktop_exec", new { task_id = desk.Token, path = @"C:\Missing\sample.exe" });
        Require(started.IsError != true && desk.Work.JobPending, "Command started");
        await desk.Until(run, _ => desk.Calls.Contains("seat_job list"));
        await Task.Delay(300);
        Require(!run.IsCompleted && !desk.Calls.Contains("seat_job cancel job-1"), "A running command keeps an idle desktop");
        desk.Limit.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) { }
        Require(run.IsCanceled && desk.Calls.Contains("seat_job cancel job-1") && !desk.Work.JobPending,
            "Ending the task cancels its command and confirms it stopped");
    }

    private sealed class FakeDesk : IAsyncDisposable
    {
        private const int Session = 3;
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("DeskTandem.Session.");
        private readonly Guid request = Guid.NewGuid();
        private readonly McpTasks tasks;
        private McpServer server = null!;
        private McpClient client = null!;
        private Task serving = null!;
        private volatile bool jobRunning;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Calls = new();
        internal readonly CancellationTokenSource Limit = new();
        internal McpWorker Work { get; }
        internal string Token { get; }
        internal TaskView View => tasks.Current()!.View;

        private FakeDesk()
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var worker = WorkerId.From(self);
            tasks = new McpTasks(folder.FullName);
            Work = new McpWorker(tasks, new(request, worker, true));
            Token = $"{request:N}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}";
            DeskSettings.WriteJson(Path.Combine(folder.FullName, "active.json"), new TaskEntry(request,
                Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Token))), worker, new("starting")));
        }

        internal static async Task<FakeDesk> Open()
        {
            var desk = new FakeDesk();
            Pipe up = new(), down = new();
            desk.server = McpServer.Create(new StreamServerTransport(up.Reader.AsStream(), down.Writer.AsStream()), new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "fake", Version = "1" },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [] }),
                    CallToolHandler = (call, _) => ValueTask.FromResult(desk.Answer(call.Params!))
                }
            });
            desk.serving = desk.server.RunAsync();
            desk.client = await McpClient.CreateAsync(new StreamClientTransport(up.Writer.AsStream(), down.Reader.AsStream()));
            return desk;
        }

        private CallToolResult Answer(CallToolRequestParams call)
        {
            string? action = call.Arguments?.TryGetValue("action", out var value) == true ? value.GetString() : null;
            string? job = call.Arguments?.TryGetValue("jobId", out var id) == true ? id.GetString() : null;
            Calls.Enqueue(string.Join(' ', new[] { call.Name, action, job }.OfType<string>()));
            if (call.Name == "seat_exec") jobRunning = true;
            if (action == "cancel") jobRunning = false;
            object reply = call.Name switch
            {
                "seat_status" => new
                {
                    state = "ready", channel = "test", parentSession = 1, session = Session, seat = new { session = Session },
                    agentReady = true, viewerVisible = false, viewOnly = true, pointerGuard = new { installed = true, forwarded = 0 },
                    agentId = "agent", lease = new { ownerAgentId = "agent" }
                },
                "seat_exec" => new { jobId = "job-1", session = Session, finished = false },
                "seat_job" when action == "list" => new { jobs = new[] { new { jobId = "job-1", finished = !jobRunning } } },
                _ => new { session = Session }
            };
            return new CallToolResult { Content = [], StructuredContent = JsonSerializer.SerializeToElement(reply) };
        }

        internal Task Run(StartupFilter? startup, string channel, TimeSpan restoreAfter, TimeSpan idle) =>
            DesktopSession.Run(client, Session, Work, Limit, startup, channel, viewer: 0, new SessionRules(async (seat, session, ct) =>
            {
                var status = (await seat.CallToolAsync("seat_status", cancellationToken: ct)).StructuredContent!.Value;
                Require(Guard.Check(status, "test", 1, session) == session, "Fake seat passes the guard");
                return status;
            }, RejectedClient, restoreAfter, idle));

        // This process is not the installed client, so the real check has to refuse it.
        private static void RejectedClient(PipeStream pipe)
        {
            try { DesktopPipe.VerifyClient(pipe); }
            catch (InvalidOperationException) { return; }
            throw new IOException("An unknown client was accepted");
        }

        internal async Task Until(Task run, Func<TaskView, bool> ready)
        {
            for (var timer = System.Diagnostics.Stopwatch.StartNew(); !ready(View); await Task.Delay(50))
            {
                if (run.IsCompleted) await run;
                Require(!run.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(15), "Task loop stopped or did not progress");
            }
        }

        internal async Task<CallToolResult> Send(string name, object args)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var pipe = new NamedPipeClientStream(".", DesktopPipe.Name(request), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(limit.Token);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { Name = name, Arguments = args }).AsMemory(), limit.Token);
            string reply = await reader.ReadLineAsync(limit.Token) ?? throw new IOException("The task loop dropped a command");
            await writer.WriteLineAsync("ok".AsMemory(), limit.Token);
            return JsonSerializer.Deserialize<CallToolResult>(reply, McpJsonUtilities.DefaultOptions)!;
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
            try { await serving.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            Limit.Dispose();
            folder.Delete(true);
        }
    }
}
