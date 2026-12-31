using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

internal static class Program
{
    private static readonly string Root = Path.GetFullPath("..", AppContext.BaseDirectory);
    internal static readonly string Viewer = Path.Combine(Root, "DeskTandem.Viewer", "anode.exe");
    private static string Channel = "ad-" + Guid.NewGuid().ToString("N")[..12];
    private static int? residentHost;
    private static readonly int Parent = Process.GetCurrentProcess().SessionId;
    private static ViewerMode windowMode;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSGetChildSessionId(out int session);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleOutputCP(uint codePage);

    internal const string LaunchEvent = @"Local\AgentDesk.DesktopLaunch.v1";
    internal const string ExecUtf8 = "exec-utf8";

    // Anode reads seat_exec output as UTF-8, but console tools such as cmd encode piped output with the
    // console code page (GBK here). The target inherits this hidden console and its output pipes.
    // shortcut: programs that pick their own encoding (Python's locale, ANSI printf) stay unchanged; set their UTF-8 option if needed.
    private static int RunUtf8(string path, string[] arguments)
    {
        SetConsoleOutputCP(65001);
        var info = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        // Windows otherwise prefers a same-named program in the working directory, often an untrusted repository.
        // Reading Environment first snapshots it, so the target does not inherit this setting.
        _ = info.Environment;
        Environment.SetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath", "1");
        try
        {
            using var child = Process.Start(info)!;
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.Error.WriteLine("DeskTandem execution: " + ex.Message);
            return 1;
        }
    }

    internal static int? Child()
    {
        if (WTSGetChildSessionId(out int session))
            return session == -1 ? null : session;
        if (Marshal.GetLastWin32Error() == 1168) return null;
        throw new System.ComponentModel.Win32Exception();
    }

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(ProductNames.Version);
            return 0;
        }
        if (args is ["uninstall"] or ["uninstall", "--purge"])
            return await Uninstall.Run(args.Length == 2);
        using var running = new Mutex(false, ProductNames.InUse);
        if (Uninstall.InProgress) return 1;
        if (args.Length == 0)
        {
            try
            {
                using var ui = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ProductNames.SettingsFile))
                    { UseShellExecute = true });
                return ui == null ? 1 : 0;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Console.Error.WriteLine($"无法打开{ProductNames.Name}。{ex.Message}");
                return 1;
            }
        }
        if (args is ["startup-registry", var payload, var reply]) return StartupItems.Serve(payload, reply);
        if (args is [ExecUtf8, var target, ..]) return RunUtf8(target, args[2..]);
        if (args is ["mcp", ..]) return await DesktopMcp.Serve(args[1..]);
        if (args is ["mcp-worker"]) return await McpWorker.Run();
        if (args is ["mcp-recover"])
        {
            bool ready = await RunCommand(["check"]) == 0 && new McpTasks().Recover();
            // The task window displays stderr on failure.
            (ready ? Console.Out : Console.Error).WriteLine(ready ? "MCP 已可重新接收任务。" : "请先核对任务、桌面和自启动项的恢复情况。");
            return ready ? 0 : 1;
        }
        if (args is ["desktop-stop", var channel, var child, var viewer] &&
            int.TryParse(child, out int session) && session > 0 && int.TryParse(viewer, out int pid) && pid > 0)
            return await StopDesktop(channel, session, pid);
        return await RunCommand(args);
    }

    // The viewer's end button: the agent learns the user stopped its task, then a kept desktop signs out.
    // Returns 1 when nothing here owns the desktop, so the viewer stops the seat itself.
    private static async Task<int> StopDesktop(string channel, int session, int viewer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            return await ResidentControl.StopViewer(channel, session, viewer, new McpTasks(), () => ResidentControl.Request("status", limit.Token),
                current => ResidentControl.Stop(current, limit.Token), limit.Token);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    internal static async Task<int> RunCommand(string[] args, CancellationToken cancellation = default)
    {
        if (args is ["remember"]) args = ["login"];
        bool operating = McpWorker.Current != null && args is ["operate"] or ["operate", "--no-prompt"];
        // A task starts a kept desktop with its own display options, passed like the startup helper's request.
        DesktopOptions? options = McpWorker.Current?.Options;
        Guid? creator = null;
        if (args is ["resident", "--request", var origin, ..] && Guid.TryParseExact(origin, "N", out var request))
        {
            creator = request;
            args = ["resident", .. args[3..]];
        }
        if (args is ["resident", "--options", var encoded, ..])
        {
            try { options = JsonSerializer.Deserialize<DesktopOptions>(Convert.FromBase64String(encoded)); }
            catch (Exception ex) when (ex is FormatException or JsonException) { args = []; }
            if (args.Length > 0) args = ["resident", .. args[3..]];
        }
        if (!operating && args is not (["check" or "login" or "resident-status" or "resident-stop" or "resident"] or
            ["resident", "--no-prompt"]))
        {
            Console.Error.WriteLine($"{ProductNames.CommandFile} check | login | resident-status | resident-stop");
            Console.Error.WriteLine($"{ProductNames.CommandFile} mcp --desktop [--no-prompt] | mcp-recover");
            return 2;
        }

        bool force = args[0] == "login";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(100));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; limit.Cancel(); };
        var ct = limit.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            Guard.SelfTest();
            if (args[0] is "resident-status" or "resident-stop")
            {
                var current = await ResidentControl.Request("status", ct);
                if (args[0] == "resident-status" || current == null)
                {
                    Console.WriteLine(current?.Describe() ?? "没有保留的桌面。");
                    return current == null && args[0] == "resident-stop" ? 1 : 0;
                }
                await ResidentControl.Stop(current, ct);
                Console.WriteLine("保留的桌面已结束。");
                return 0;
            }
            SessionLogs.Clean(DeskSettings.DataDirectory);
            var settings = DeskSettings.Load(DeskSettings.FilePath).With(options).Resolve(DeskSettings.PrimaryDisplay());
            windowMode = settings.Window;
            if (operating)
            {
                var kept = await ResidentControl.Request("status", ct);
                // A kept desktop created with other display options cannot serve this task, so it signs out first.
                if (kept != null && kept.Display != settings.Display())
                {
                    await ResidentControl.Stop(kept, ct);
                    kept = null;
                }
                if (kept != null || settings.KeepMinutes > 0)
                {
                    limit.CancelAfter(TimeSpan.FromMinutes(12)); // Room for a sign-in, as for a new desktop.
                    return await UseResident(kept, settings.Display(), args[^1] == "--no-prompt", options, limit);
                }
            }
            if (!File.Exists(Viewer))
                throw new FileNotFoundException($"缺少{ProductNames.Name}查看器，请重新构建。");
            bool first = true;
            using var launch = args[0] == "check" ? null : new EventWaitHandle(false, EventResetMode.ManualReset,
                LaunchEvent, out first);
            if (!first)
            {
                Console.Error.WriteLine("busy 已有登录或桌面正在运行。请先完成登录或结束已有桌面。");
                return SavedLogin.Busy;
            }
            Console.WriteLine("后台桌面将使用 " + settings.Describe());
            if (args[0] == "check")
            {
                Console.WriteLine($"{ProductNames.Name}（{ProductNames.Command}）设置文件位置 {DeskSettings.FilePath}");
                Console.WriteLine(SavedLogin.Exists() ? "本机已记住登录，新建桌面时自动使用。" : "未保存密码，新建桌面时先由 Windows 自动登录。");
                Console.WriteLine(settings.KeepMinutes == 0 ? "任务结束后注销桌面。"
                    : $"任务结束后保留桌面 {settings.KeepMinutes} 分钟，供下一任务使用。");
                StartupFilter.Check(StartupItems.Logon, settings.BlockStartup);
            }
            using var doctor = Start("doctor", "--json");
            var report = JsonSerializer.Deserialize<JsonElement>(await doctor.StandardOutput.ReadToEndAsync(ct));
            await doctor.WaitForExitAsync(ct);
            bool free = report.GetProperty("checks").EnumerateArray().Any(c =>
                c.GetProperty("name").GetString() == "Existing seat" && c.GetProperty("state").GetString() == "pass"
                && c.GetProperty("detail").GetString() == "none") && Child() == null;
            Console.WriteLine($"Anode {report.GetProperty("version")}，主会话 {Parent}，子会话{(free ? "空闲" : "不可用")}。");
            if (!free || Parent <= 0 || doctor.ExitCode != 0 || !report.GetProperty("ready").GetBoolean() ||
                report.GetProperty("version").GetString() != "0.11.5")
                throw new InvalidOperationException("环境未就绪或已有子会话，停止。");

            await using var client = await OpenClient(ct);
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            string[] required = ["seat_status", "seat_lease", "seat_run", "seat_windows", "seat_observe",
                "seat_window", "seat_key", "seat_type", "seat_exec", "seat_job"];
            if (required.Except(tools.Select(t => t.Name)).Any() ||
                (await Call(client, "seat_status", ct)).GetProperty("state").GetString() != "stopped")
                throw new InvalidOperationException("MCP 工具不全或通道已被占用。");
            Console.WriteLine($"MCP 返回 {tools.Count} 个工具，会话保护自检通过。");
            if (args[0] == "check") return 0;
            int result = await SavedLogin.Run(force, args[^1] == "--no-prompt", !force && SavedLogin.Exists(),
                login => OpenDesktop(client, args[0], settings, login, limit, creator));
            if (result == SavedLogin.Required) Console.Error.WriteLine($"login_required 需要本人在“{ProductNames.Login}”中操作。");
            if (result == SavedLogin.Cancelled) Console.Error.WriteLine("cancelled 已取消登录，原有保存项保持不变。");
            return result;
        }
        catch (OperationCanceledException) when (creator != null && !ct.IsCancellationRequested)
        {
            // A withdrawn first reservation reaches here only after the viewer and startup filter exited.
            return SavedLogin.Cancelled;
        }
        catch (OperationCanceledException)
        {
            if (McpWorker.Current is { } work) work.Failure = "timeout";
            Console.Error.WriteLine($"已取消或超时。请核对通道 {Channel} 是否已退出。");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}  {ex.Message}");
            return 1;
        }
    }

    private static string[] ChannelArguments(string channel) =>
        ["--channel", channel, "--state-dir", SessionLogs.DirectoryFor(DeskSettings.DataDirectory, channel)];

    private static Task<McpClient> OpenClient(CancellationToken ct) =>
        McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Anode", Command = Viewer, Arguments = [.. ChannelArguments(Channel), "mcp"],
            EnvironmentVariables = new Dictionary<string, string?> { ["ANODE_AGENT_ID"] = "" }
        }), cancellationToken: ct);

    internal static async Task PrepareViewer(int session, int pid)
    {
        using var viewer = Process.GetProcessById(pid);
        if (viewer.HasExited || viewer.SessionId != Parent || session <= 0 || Child() != session ||
            !string.Equals(viewer.MainModule?.FileName, Viewer, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("子会话已变更，请刷新任务。");
        await SavedLogin.PassForegroundTo(viewer);
    }

    // "show" only reveals an existing viewer. It cannot start a desktop or grant input.
    internal static async Task ShowViewer(string channel, int session, int pid)
    {
        await PrepareViewer(session, pid);
        using var show = StartAnode(["show"], null, "", channel: channel);
        show.BeginOutputReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await show.WaitForExitAsync(timeout.Token);
        if (show.ExitCode != 0) throw new InvalidOperationException("查看器未响应，请刷新任务。");
    }

    private static Process Start(params string[] args) => StartAnode(args, null, "");

    private static Process StartAnode(string[] args, DeskSettings? settings, string command, string? login = null, string? channel = null)
    {
        var info = new ProcessStartInfo(Viewer)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        info.Environment.Remove("AGENTDESK_LOGIN");
        if (settings != null)
        {
            info.Environment["AGENTDESK_LOGIN"] = login;
            info.Environment["AGENTDESK_WINDOW"] = settings.Window.ToString();
            info.Environment["AGENTDESK_VIEWER"] = DeskSettings.ViewerPolicy(command);
        }
        foreach (var arg in ChannelArguments(channel ?? Channel).Concat(args)) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动 Anode。");
    }

    internal static async Task<JsonElement> Call(McpClient client, string name, CancellationToken ct,
        Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(name, args, cancellationToken: ct);
        if (result.IsError == true)
        {
            string? code = result.StructuredContent is JsonElement error && error.TryGetProperty("errorCode", out var value)
                ? value.GetString() : null;
            throw new InvalidOperationException($"{name} 调用失败。{code}");
        }
        if (result.StructuredContent is JsonElement data) return data;
        // Anode returns plain JSON text for live status and replies without a summary.
        if (result.Content is [TextContentBlock block])
            return block.Text == "ok" ? default : JsonSerializer.Deserialize<JsonElement>(block.Text);
        throw new InvalidOperationException($"{name} 缺少结果。");
    }

    private static async Task<int> OpenDesktop(McpClient client, string command, DeskSettings settings,
        string login, CancellationTokenSource limit, Guid? creator)
    {
        bool operating = command == "operate";
        bool interactive = login is "manual" or "prompt";
        bool loginOnly = command == "login";
        var ct = limit.Token;
        ct.ThrowIfCancellationRequested();
        if (Child() != null) throw new InvalidOperationException("子会话已占用。");
        if (interactive) limit.CancelAfter(TimeSpan.FromMinutes(12));
        if (login == "saved") Console.WriteLine("正在使用已保存的本机登录。");
        if (login == "auto") Console.WriteLine("正在由 Windows 自动登录。");
        Console.WriteLine($"即将创建子会话，通道 {Channel}。");
        using var resident = command == "resident" ? new ResidentDesktop(Channel, settings.KeepMinutes, settings.Display(), creator) : null;
        resident?.CheckCreator();
        var work = McpWorker.Current;
        if (work != null)
        {
            work.Progress("starting");
            if (interactive) work.BeginLogin();
            ct.ThrowIfCancellationRequested();
            work.Failure = "startup_items_unavailable";
        }
        using var startup = StartupFilter.Begin(StartupItems.Logon, settings.BlockStartup);
        if (work != null)
        {
            work.Failure = "startup_failed";
            work.DesktopPending = true;
        }
        using var daemon = StartAnode(settings.StartArguments(), settings, command, login);
        daemon.BeginOutputReadLine();
        int? owned = null;
        bool failed = false;
        try
        {
            if (interactive && !await SavedLogin.PassForegroundTo(daemon))
                Console.WriteLine($"Windows 未授予激活权限，如窗口未在前台，请用 Alt+Tab 切到“{ProductNames.Login}”。");
            var signingIn = Stopwatch.StartNew();
            bool reportedFocus = false, signedIn = false;
            string? previous = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (daemon.HasExited) throw new InvalidOperationException($"Anode 已退出，代码 {daemon.ExitCode}。");
                if (resident != null) await resident.Tick(client, ct);
                var status = await Call(client, "seat_status", ct);
                string? state = status.GetProperty("state").GetString();
                string? loginState = status.TryGetProperty("agentDeskLogin", out var value) ? value.GetString() : null;
                if (resident != null) resident.WaitingForLogin = loginState is "focused" or "background";
                if (work != null && loginState is "supplied" or "pending" or "saved" or "forgotten")
                    work.WaitingForUser = false;
                if (!reportedFocus && loginState is "focused" or "background")
                {
                    reportedFocus = true;
                    work?.Progress("waiting_for_login");
                    Console.WriteLine(loginState == "focused" ? "waiting_for_login 等待本人登录，密码框已获得前台焦点。"
                        : $"waiting_for_login 请用 Alt+Tab 切到“{ProductNames.Login}”。");
                }
                // Absent until the viewer process answers.
                signedIn |= status.TryGetProperty("loginComplete", out var complete) && complete.GetBoolean();
                bool stopped = state is "error" or "logon-error" or "detached";
                // Windows may leave the child session at a sign-in screen without reporting an error.
                if (login == "auto" && !signedIn && (stopped || signingIn.Elapsed > AutoLoginLimit))
                {
                    owned = Guard.Unfinished(status, Channel, Parent, Child());
                    Console.WriteLine("Windows 未能自动登录。");
                    return SavedLogin.Required;
                }
                if (stopped)
                {
                    if (loginState == "cancelled") return SavedLogin.Cancelled;
                    if (login == "saved" && loginState == "rejected")
                    {
                        Console.WriteLine("保存的登录未被接受。");
                        return SavedLogin.Required;
                    }
                    if (interactive && state == "logon-error")
                        throw new InvalidOperationException("Windows 未接受登录。请确认输入的是此账户的 Windows 密码，不是 PIN。原有保存项保持不变。");
                    throw new InvalidOperationException($"未能建立子会话，请检查通道 {Channel} 的本地日志。");
                }
                if (state != previous) Console.WriteLine($"会话状态 {state}");
                previous = state;
                if (state == "ready")
                {
                    owned = Guard.Identity(status, Channel, Parent, Child());
                    if (!status.TryGetProperty("agentDeskWindow", out var window) || window.ValueKind == JsonValueKind.Null)
                    {
                        await Task.Delay(150, ct);
                        continue;
                    }
                    if (resident != null || operating)
                        residentHost = status.GetProperty("seat").GetProperty("pid").GetInt32();
                    if (Guard.Check(status, Channel, Parent, Child(), windowMode, residentHost) != owned)
                        throw new InvalidOperationException("子会话已变化。");
                    startup?.Confirm(owned.Value);
                    if (loginState == "unsaved" || loginState == "saved" && !SavedLogin.Exists() ||
                        loginState == "forgotten" && SavedLogin.Exists())
                        throw new InvalidOperationException("登录成功，但未能确认记住密码的更改。请检查 Windows 凭据管理器。");
                    if (loginState != "supplied" && !(interactive && loginState is "saved" or "forgotten"))
                        throw new InvalidOperationException("未能确认查看器使用了指定的登录方式，请重新构建查看器。");
                    if (loginState == "saved") Console.WriteLine("已记住本机登录。");
                    if (loginState == "forgotten") Console.WriteLine("已删除原来保存的登录。");
                    resident?.Ready(owned.Value, residentHost!.Value, daemon.Id);
                    break;
                }
                await Task.Delay(400, ct);
            }

            Console.WriteLine($"Windows 和 MCP 确认子会话 {owned}，窗口{settings.WindowDescription()}。");
            if (loginOnly) return 0;
            if (resident != null)
            {
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                await WaitForDesktop(daemon, owned.Value, startup, client, resident, ct);
                return 0;
            }
            limit.CancelAfter(TimeSpan.FromSeconds(100));
            await WithLease(client, () => DesktopSession.Run(client, owned.Value, work!, limit, startup, Channel, daemon.Id), ct, owned.Value);
            return 0;
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            try
            {
                if (work != null) work.WaitingForUser = false;
                work?.Progress("cleaning_up");
                if (owned == null && (ct.IsCancellationRequested || creator != null && failed) && !daemon.HasExited && Child() != null)
                    owned = await ConfirmStartingDesktop(client, daemon);
                await StopDesktop(daemon, owned);
                if (work != null)
                {
                    startup?.Dispose();
                    work.DesktopPending = false;
                }
            }
            catch (Exception ex) when (failed && creator == null)
            {
                // A foreground violation can also make the original visibility check fail.
                Console.Error.WriteLine($"退出或主桌面检查也未通过。{ex.Message}");
            }
        }
    }

    private static readonly TimeSpan AutoLoginLimit = TimeSpan.FromSeconds(40);

    // Cancellation can arrive after WTS assigns a session but before the first ready reply.
    private static async Task<int?> ConfirmStartingDesktop(McpClient client, Process daemon)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waited = Stopwatch.StartNew();
        while (!daemon.HasExited && Child() != null)
        {
            var status = await Call(client, "seat_status", timeout.Token);
            if (status.GetProperty("state").GetString() == "ready")
                return Guard.Identity(status, Channel, Parent, Child());
            if (waited.Elapsed > TimeSpan.FromSeconds(7)) return Guard.Unfinished(status, Channel, Parent, Child());
            await Task.Delay(250, timeout.Token);
        }
        return null;
    }

    private static async Task StopDesktop(Process daemon, int? owned)
    {
        // Anode quit signs out the child, so never send it to an unconfirmed or replacement session.
        if (!daemon.HasExited && Guard.CanQuit(owned, Child()))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            // A viewer that is still starting cannot receive the first request yet.
            while (!daemon.HasExited)
            {
                using var quit = Start("quit");
                await quit.WaitForExitAsync(timeout.Token);
                await Task.WhenAny(daemon.WaitForExitAsync(timeout.Token), Task.Delay(500, timeout.Token));
                timeout.Token.ThrowIfCancellationRequested();
            }
        }
        if (Child() != null || !daemon.HasExited)
            throw new InvalidOperationException($"仍有会话，未强制注销，请核对通道 {Channel}。");
        Console.WriteLine("通道已退出，Windows 未报告活动子会话。");
    }

    private static async Task WaitForDesktop(Process daemon, int session, StartupFilter? startup, McpClient client,
        ResidentDesktop resident, CancellationToken ct)
    {
        // A persistent desktop must not keep the shared logon entries replaced for its entire lifetime.
        var wait = Stopwatch.StartNew();
        Exception? failure = null;
        while (!daemon.HasExited && Child() == session)
        {
            if (startup != null && wait.Elapsed >= TimeSpan.FromSeconds(60))
            {
                try { startup.Dispose(); }
                catch (Exception ex)
                {
                    // Let the user finish their work even when restoration needs their attention.
                    failure = ex;
                    Console.Error.WriteLine(ex.Message);
                }
                startup = null;
            }
            if (await resident.Tick(client, ct)) break;
            await Task.Delay(150, ct);
        }
        if (failure != null) throw new IOException("请在自启动管理中检查原始启动项。", failure);
    }

    // A process created by WMI runs in this Windows session as the same user, outside any app container.
    internal static int StartOutside(string command)
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        try
        {
            dynamic wmi = locator.ConnectServer(".", @"root\cimv2");
            dynamic startup = wmi.Get("Win32_ProcessStartup").SpawnInstance_();
            startup.Properties_.Item("ShowWindow").Value = 0;
            dynamic input = wmi.Get("Win32_Process").Methods_.Item("Create").InParameters.SpawnInstance_();
            input.Properties_.Item("CommandLine").Value = command;
            input.Properties_.Item("ProcessStartupInformation").Value = startup;
            dynamic output = wmi.ExecMethod("Win32_Process", "Create", input);
            int code = Convert.ToInt32(output.Properties_.Item("ReturnValue").Value);
            if (code != 0) throw new IOException($"无法在应用容器外启动进程，WMI 返回 {code}。");
            return Convert.ToInt32(output.Properties_.Item("ProcessId").Value);
        }
        catch (COMException ex) { throw new IOException("无法通过 WMI 在应用容器外启动进程。", ex); }
        finally { Marshal.FinalReleaseComObject(locator); }
    }

    // A kept desktop must outlive this task and its client, so it starts outside the client's job and container.
    // A desktop someone else is starting is awaited, not duplicated: only one process can hold the launch event.
    private static async Task<int> UseResident(ResidentStatus? status, string display, bool noPrompt,
        DesktopOptions? options, CancellationTokenSource limit)
    {
        var ct = limit.Token;
        var work = McpWorker.Current!;
        Process? host = null;
        try
        {
            if (status == null)
            {
                string command = $"\"{Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile)}\" resident --request {work.Request:N}";
                if (options != null) command += " --options " + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(options));
                int id = StartOutside(noPrompt ? command + " --no-prompt" : command);
                work.DesktopPending = true;
                host = Process.GetProcessById(id);
            }
            while (status?.State is null or "starting")
            {
                if (host is { HasExited: true })
                {
                    return host.ExitCode is SavedLogin.Required or SavedLogin.Cancelled ? host.ExitCode
                        : throw new InvalidOperationException("保留的桌面未能启动。");
                }
                if (host != null && status != null && status.Creator != work.Request)
                    throw new InvalidOperationException("另一请求正在创建桌面。");
                if (status != null) work.LoginPrompt(status.WaitingForLogin);
                await Task.Delay(500, ct);
                status = await ResidentControl.Request("status", ct);
                if (host == null && status == null) throw new InvalidOperationException("保留的桌面已结束。");
            }
            work.LoginPrompt(false);
            if (status.Display != display || (host != null && status.Creator != work.Request))
                throw new InvalidOperationException("保留的桌面已更换或参数不符。");
            var ticket = await ResidentControl.Request(status.Reservation, ct);
            if (ticket == null || !ticket.Matches(status))
                throw new InvalidOperationException("桌面已更换、正在使用或参数不符。");
            work.Reuse = true;
            work.DesktopPending = false;
            await RunResidentTask(ticket, limit);
            return 0;
        }
        finally
        {
            work.WaitingForUser = false;
            using (host)
            {
                if (host != null && work.DesktopPending)
                {
                    // The owner watches this request until the first reservation is acknowledged.
                    work.Progress("cleaning_up");
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    await host.WaitForExitAsync(cleanup.Token);
                    work.DesktopPending = host.ExitCode is not (0 or SavedLogin.Cancelled or SavedLogin.Required)
                        || Child() != null || File.Exists(StartupItems.User.Journal);
                }
            }
        }
    }

    private static async Task RunResidentTask(ResidentStatus ticket, CancellationTokenSource limit)
    {
        var ct = limit.Token;
        Channel = ticket.Channel;
        residentHost = ticket.Host;
        using var viewer = Process.GetProcessById(ticket.Viewer);
        using var host = Process.GetProcessById(ticket.Host);
        if (viewer.HasExited || viewer.SessionId != Parent || host.HasExited || host.SessionId != ticket.Session ||
            !string.Equals(viewer.MainModule?.FileName, Viewer, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("保留的桌面进程不符。");
        await using var client = await OpenClient(ct);
        Console.WriteLine($"复用子会话 {ticket.Session}，桌面服务进程 {ticket.Host}。可从托盘打开查看器旁观。");
        limit.CancelAfter(TimeSpan.FromSeconds(100));
        await WithLease(client, () => DesktopSession.Run(client, ticket.Session, McpWorker.Current!, limit, null, Channel, ticket.Viewer), ct, ticket.Session);
        ct.ThrowIfCancellationRequested();
        await CheckSeat(client, ticket.Session, ct);
        Console.WriteLine("已释放操作权，桌面继续保留。");
    }

    internal static async Task TakeResidentLease(McpClient client, int pid, int session, CancellationToken ct)
    {
        await CheckSeat(client, session, ct);
        // Explicit acquire can start a new desktop. This filtered read acquires the
        // same Anode lease with startSeat=false if the desktop is still running.
        await Call(client, "seat_windows", ct, new() { ["pid"] = pid });
        try
        {
            var status = await CheckSeat(client, session, ct);
            if (string.IsNullOrEmpty(status.GetProperty("agentId").GetString()) ||
                status.GetProperty("lease").GetProperty("ownerAgentId").GetString() != status.GetProperty("agentId").GetString())
                throw new InvalidOperationException("未能确认本次操作权。");
        }
        catch
        {
            // The resident owner outlives a failed stop, so do not leave it holding the desktop.
            await ReleaseLease(client, completed: false);
            throw;
        }
    }

    private static async Task WithLease(McpClient client, Func<Task> task, CancellationToken ct, int session)
    {
        var work = McpWorker.Current!;
        work.LeasePending = true;
        int host = residentHost ?? (await CheckSeat(client, session, ct)).GetProperty("seat").GetProperty("pid").GetInt32();
        await TakeResidentLease(client, host, session, ct);
        bool completed = false;
        try
        {
            await task();
            completed = true;
        }
        finally
        {
            work.Progress("cleaning_up");
            await ReleaseLease(client, completed);
        }
    }

    private static async Task ReleaseLease(McpClient client, bool completed)
    {
        using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await Call(client, "seat_lease", release.Token, new() { ["action"] = "release", ["cancelJobs"] = true });
            if (McpWorker.Current is { } work) work.LeasePending = false;
        }
        catch (Exception ex) when (!completed)
        {
            Console.Error.WriteLine($"释放操作权时也遇到错误。{ex.Message}");
        }
    }

    internal static async Task<JsonElement> CheckSeat(McpClient client, int session, CancellationToken ct)
    {
        var status = await Call(client, "seat_status", ct);
        if (Guard.Check(status, Channel, Parent, Child(), windowMode, residentHost) != session)
            throw new InvalidOperationException("子会话已改变。");
        return status;
    }
}
