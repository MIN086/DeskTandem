using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

internal sealed class DesktopMcp(bool noPrompt, McpTasks tasks)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static Tool Describe(string name, string description, object properties, params string[] required) => new()
    {
        Name = name, Description = description,
        InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false })
    };

    private static readonly object TaskId = new { type = "string", description = "Private task_id returned at admission. Do not share it." };
    private static readonly Tool[] Lifecycle =
    [
        Describe("desktop_get_task", "Read progress and cleanup. While queued, position 1 is next. Poll with wait_ms=5000 (maximum 5000 ms). " +
            "Wait for ready before interacting. After release or cancellation wait for done and check cleanup.", new
        {
            task_id = TaskId, wait_ms = new { type = "integer", minimum = 0, maximum = 5000,
                description = "Wait for a state change for up to 5000 ms. Use 0 for an immediate check." }
        }, "task_id"),
        Describe("desktop_cancel_task", "Cancel your task and command jobs. Unsaved work on a temporary desktop can be lost. Poll until done. Does not sign out a borrowed desktop.",
            new { task_id = TaskId }, "task_id")
    ];
    private static readonly Tool[] General =
    [
        Describe("desktop_status", "Check availability without starting a desktop or prompting for login. " +
            "When busy, desktop_open still works and queues the task. queued counts the tasks already waiting.", new { }),
        Describe("desktop_open", "Open a Windows child desktop for a user-authorized task. May prompt locally. Shared account and files. " +
            "Supply a short, non-sensitive title in the user's language. Use a fresh UUID per intent. " +
            "There is one desktop per computer. If it is in use, the task gets status queued and starts by itself when its turn comes. " +
            "Release your own desktop before opening another, or the new task waits for yours. " +
            "Keep polling meanwhile, at least every few minutes: a queued task nobody polls for 10 minutes ends. Cancel it if no longer needed. Poll desktop_get_task with wait_ms=5000 until ready, then use desktop_windows. Finish with desktop_release. " +
            "Idle timeout 10 minutes. Never retry an uncertain submission with a new UUID. " +
            "Omit the display options to use the user's defaults. Other values apply to this desktop only and replace an idle kept desktop.",
            new
            {
                request_id = new { type = "string", format = "uuid" },
                title = new { type = "string", maxLength = 64,
                    description = "Optional single-line task name shown in local history. Omit secrets, paths and private data." },
                width = new { type = "integer", minimum = 640, maximum = 8192, description = "Even width in pixels. Requires height." },
                height = new { type = "integer", minimum = 480, maximum = 8192, description = "Height in pixels. Requires width." },
                scale = new { type = "integer", minimum = 100, maximum = 500,
                    description = "Scaling percent: " + string.Join(", ", DeskSettings.Scales) + "." },
                audio = new { type = "boolean", description = "Play the desktop's sound on the user's computer." },
                clipboard = new { type = "boolean", description = "Only false is accepted: no clipboard sharing for this desktop." }
            }, "request_id"),
        .. Lifecycle, .. DesktopActions.Tools
    ];

    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);

    internal static async Task<int> Serve(string[] args)
    {
        bool unattended = args is [.., "--no-prompt"];
        if (unattended) args = args[..^1];
        if (args is not ["--desktop"])
        {
            Console.Error.WriteLine("DeskTandem.exe mcp --desktop [--no-prompt]");
            return 2;
        }
        // Process.Start redirects the worker's streams but can also inherit the original client pipes.
        for (int id = -10; id >= -12; id--)
        {
            var handle = GetStdHandle(id);
            if (handle != 0 && handle != -1 && !SetHandleInformation(handle, 1, 0)) return 1;
        }
        var service = new DesktopMcp(unattended, new McpTasks());
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "desktandem", Version = ProductNames.Version },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = General }),
                CallToolHandler = (request, ct) => service.Call(request.Params!, ct, request.Server.ClientInfo?.Name)
            }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
        return 0;
    }

    internal static CallToolResult Reply(object data, bool error = false)
    {
        var json = JsonSerializer.SerializeToElement(data, Json);
        return new() { Content = [new TextContentBlock { Text = json.GetRawText() }], StructuredContent = json, IsError = error };
    }

    internal static string DiagnosticTool(string name) =>
        General.Any(tool => tool.Name == name) ? name : "unknown_tool";

    internal static CallToolResult Error(string error) => Reply(new { error }, true);

    // Only server-defined names and limits belong in diagnostics. Arguments can contain private data.
    internal static CallToolResult Invalid(string? field, string hint, int? minimum = null, int? maximum = null) =>
        Reply(new { error = "invalid_arguments", field, minimum, maximum, hint }, true);

    // Types and ranges are already checked against the schema.
    private static DesktopOptions? Options(IDictionary<string, JsonElement> args)
    {
        int? Number(string key) => args.TryGetValue(key, out var value) ? value.GetInt32() : null;
        bool? Flag(string key) => args.TryGetValue(key, out var value) ? value.GetBoolean() : null;
        var options = new DesktopOptions(Number("width"), Number("height"), Number("scale"), Flag("audio"), Flag("clipboard"));
        return options.Width.HasValue != options.Height.HasValue || options.Width % 2 == 1 || options.Clipboard == true ||
            options.Scale is int scale && !DeskSettings.Scales.Contains(scale) ? null : options;
    }

    private static CallToolResult OptionsError(IDictionary<string, JsonElement> args)
    {
        if (args.ContainsKey("width") != args.ContainsKey("height")) return Invalid("width", "Supply width and height together.");
        if (args.TryGetValue("width", out var width) && width.GetInt32() % 2 == 1) return Invalid("width", "Use an even width.");
        if (args.TryGetValue("clipboard", out var share) && share.GetBoolean())
            return Invalid("clipboard", "Clipboard sharing can only be turned off for a task.");
        return Invalid("scale", "Use one of " + string.Join(", ", DeskSettings.Scales) + ".");
    }

    internal async ValueTask<CallToolResult> Call(CallToolRequestParams request, CancellationToken ct, string? client = null)
    {
        var result = await Handle(request, ct, client);
        if (request.Name is "desktop_status" or "desktop_open" or "desktop_get_task" or "desktop_cancel_task" ||
            request.Arguments?.TryGetValue("task_id", out var token) != true || token.ValueKind != JsonValueKind.String) return result;
        string? error = result.IsError != true ? null :
            result.StructuredContent is JsonElement { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("error", out var code) &&
            code.ValueKind == JsonValueKind.String ? code.GetString() : "error";
        try { tasks.Note(token.GetString()!, request.Name, error); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException) { } // history must not fail the call
        return result;
    }

    private async ValueTask<CallToolResult> Handle(CallToolRequestParams request, CancellationToken ct, string? client)
    {
        try
        {
            var args = request.Arguments ?? new Dictionary<string, JsonElement>();
            var tool = General.FirstOrDefault(t => t.Name == request.Name);
            if (tool == null) return Error("unknown_tool");
            if (DesktopActions.Validate(tool, args) is { } invalid) return invalid;
            switch (request.Name)
            {
                case "desktop_status":
                    var state = await tasks.Availability(ct);
                    return Reply(new { status = state, queued = tasks.Waiting().Length, mode = "desktop", interactive = !noPrompt, idle_minutes = 10 });
                case "desktop_open":
                    if (args["request_id"].GetString() is not { Length: 36 } key || !Guid.TryParseExact(key, "D", out var id) || id == Guid.Empty)
                        return Invalid("request_id", "Use a fresh nonzero UUID with hyphens for each new task.");
                    if (Options(args) is not { } options) return OptionsError(args);
                    string? title = args.TryGetValue("title", out var label) ? label.GetString() : null;
                    if (title != null && (string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) ||
                        title.IndexOfAny(['\u2028', '\u2029']) >= 0))
                        return Invalid("title", "Supply a short single-line task name or omit title.");
                    var started = await tasks.Start(id, noPrompt, ct, options == new DesktopOptions() ? null : options, client, title);
                    if (started.Error != null) return Error(started.Error);
                    var opened = tasks.Resolve(started.Token!)?.View;
                    return Reply(new { task_id = started.Token, status = opened?.Status ?? "starting", position = opened?.Position, done = opened?.Done ?? false });
                case "desktop_get_task":
                case "desktop_cancel_task":
                    bool cancel = request.Name == "desktop_cancel_task";
                    int wait = args.TryGetValue("wait_ms", out var ms) ? ms.GetInt32() : 0;
                    var task = await tasks.Query(args["task_id"].GetString()!, cancel, wait, ct);
                    return task == null ? Error("task_not_found") : Reply(task);
                default:
                    var entry = tasks.Resolve(args["task_id"].GetString()!);
                    if (entry == null) return Error("task_not_found");
                    if (entry.View.Status != "ready") return Error("desktop_not_ready");
                    return await DesktopPipe.Send(entry, request.Name, args, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Local exceptions may contain Windows identities, paths or test output.
            return Error("desktop_unavailable");
        }
    }
}
