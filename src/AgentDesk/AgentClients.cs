using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;

// Scope is the project folder of a Claude Code local entry, or of a shared .mcp.json entry when Shared is set.
internal sealed record AgentEntry(string Name, string Command, string[] Args, bool Enabled = true, string? Scope = null,
    bool Shared = false)
{
    internal bool IsDeskTandem => string.Equals(Path.GetFileName(Command), ProductNames.CommandFile, StringComparison.OrdinalIgnoreCase);
    internal bool FromInstallation => !Shared && IsDeskTandem && Path.IsPathFullyQualified(Command) &&
        string.Equals(Path.GetFullPath(Command), AgentClients.Installed, StringComparison.OrdinalIgnoreCase);
    internal string Title => Scope == null ? Name : Shared ? $"{Name}（项目 {Scope} 的 .mcp.json）" : $"{Name}（仅项目 {Scope}）";
}

// Entries is null when the config file is missing (Error null) or unreadable (Error set).
// Direct means there is no command line, but the config file can be edited in its place.
internal sealed record AgentClient(string Name, string ConfigPath, AgentEntry[]? Entries, string? Error = null, string? Cli = null,
    bool Direct = false)
{
    internal bool CanChange => (Cli != null || Direct) && Error == null;
    internal AgentEntry[] Ours => Entries?.Where(e => e.IsDeskTandem).ToArray() ?? [];
    internal AgentEntry? Conflict => Entries?.FirstOrDefault(e => !e.IsDeskTandem &&
        string.Equals(e.Name, AgentClients.ServerName, StringComparison.OrdinalIgnoreCase));
}

internal sealed record AgentStatus(AgentClient Client, bool Registered, bool NeedsRepair, string Text);

// Reads each client's own MCP config. Changes go through the client's own `mcp add` and `mcp remove` commands,
// which own the file format and any locking, or through CodexConfig when Codex has no command line.
// A probe only asks a registered server for desktop_status.
internal static class AgentClients
{
    internal const string ServerName = "desktandem";
    internal const string Codex = "Codex", Claude = "Claude Code", Antigravity = "Antigravity";
    private const string TomlString = @"'[^'\r\n]*'|""(?:[^""\\\r\n]|\\.)*""";
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal static string Installed => Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile);

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    internal static AgentClient[] Read()
    {
        string antigravity = Path.Combine(Home, ".gemini", "config", "mcp_config.json");
        string legacy = Path.Combine(Home, ".gemini", "antigravity", "mcp_config.json");
        return
        [
            ReadCodex(Env("CODEX_HOME") ?? Path.Combine(Home, ".codex"), FindCli("codex")),
            Load(Claude, Path.Combine(Env("CLAUDE_CONFIG_DIR") ?? Home, ".claude.json"), text => ParseJson(text, true, ProjectFile),
                FindCli("claude", Path.Combine(Home, ".local", "bin"), ClaudeDesktop())),
            Load(Antigravity, !File.Exists(antigravity) && File.Exists(legacy) ? legacy : antigravity, text => ParseJson(text, false),
                FindCli("agy"))
        ];
    }

    internal static AgentClient ReadCodex(string home, string? cli) =>
        Load(Codex, Path.Combine(home, "config.toml"), ParseCodex, cli) with { Direct = cli == null && Directory.Exists(home) };

    private static AgentClient Load(string name, string path, Func<string, AgentEntry[]> parse, string? cli)
    {
        if (!File.Exists(path)) return new(name, path, null, Cli: cli);
        try { return new(name, path, parse(File.ReadAllText(path)), Cli: cli); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new(name, path, null, ex.Message, cli);
        }
    }

    // PATH wins; the extra folders cover installs that do not add themselves to PATH.
    internal static string? FindCli(string name, params string?[] folders)
    {
        var path = (Env("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string folder in path.Concat(folders.OfType<string>()))
            foreach (string extension in new[] { ".exe", ".cmd" })
            {
                string file = Path.Combine(folder, name + extension);
                if (Path.IsPathFullyQualified(file) && File.Exists(file)) return file;
            }
        return null;
    }

    // The Claude desktop app keeps its own Claude Code under claude-code\<version>\<build>\claude.exe.
    private static string? ClaudeDesktop()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code");
        if (!Directory.Exists(root)) return null;
        return Directory.GetDirectories(root)
            .Select(folder => (Folder: folder, Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : null))
            .Where(item => item.Version != null).OrderByDescending(item => item.Version)
            .SelectMany(item => Directory.GetFiles(item.Folder, "claude.exe", SearchOption.AllDirectories))
            .Select(Path.GetDirectoryName).FirstOrDefault();
    }

    // shortcut: reads [mcp_servers.<name>] tables with command, args and enabled, as `codex mcp add` writes them.
    // Inline tables, dotted keys and multi-line strings are not recognized; switch to a TOML parser if users write those.
    internal static AgentEntry[] ParseCodex(string text)
    {
        var entries = new List<AgentEntry>();
        string? name = null, command = null;
        string[] args = [];
        bool enabled = true;
        StringBuilder? array = null;
        void Flush()
        {
            // URL-only servers still occupy a name, including aliases touched during rollback.
            if (name != null) entries.Add(new(name, command ?? "", args, enabled));
            name = command = null;
            args = [];
            enabled = true;
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (array != null)
            {
                array.Append('\n').Append(line);
                if (Closed(array)) { args = Strings(array); array = null; }
                continue;
            }
            if (line.StartsWith('['))
            {
                Flush();
                var header = Regex.Match(line, @"^\[\s*mcp_servers\s*\.\s*([A-Za-z0-9_-]+|" + TomlString + @")\s*\]\s*(#.*)?$");
                if (header.Success) name = Unquote(header.Groups[1].Value);
                continue;
            }
            if (name == null) continue;
            var pair = Regex.Match(line, @"^(command|args|enabled)\s*=\s*(.*)$");
            if (!pair.Success) continue;
            string value = pair.Groups[2].Value;
            switch (pair.Groups[1].Value)
            {
                case "command":
                    var quoted = Regex.Match(value, "^(" + TomlString + ")");
                    command = quoted.Success ? Unquote(quoted.Value) : throw new InvalidOperationException($"无法识别 {name} 的 command。");
                    break;
                case "args" when value.StartsWith('['):
                    array = new StringBuilder(value);
                    if (Closed(array)) { args = Strings(array); array = null; }
                    break;
                case "enabled":
                    enabled = !value.StartsWith("false");
                    break;
            }
        }
        Flush();
        return [.. entries];

        static bool Closed(StringBuilder array) => Regex.Replace(array.ToString(), TomlString, "").Contains(']');
        static string[] Strings(StringBuilder array) =>
            Regex.Matches(array.ToString(), TomlString).Select(match => Unquote(match.Value)).ToArray();
    }

    // TOML basic strings share JSON's escapes for everything a path or argument needs.
    internal static string Unquote(string value) => value[0] switch
    {
        '\'' => value[1..^1],
        '"' => JsonSerializer.Deserialize<string>(value)!,
        _ => value
    };

    // Claude Code keeps user servers at the top and local ones under projects; Antigravity uses the top only.
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // Claude Code keeps local entries under projects[folder] and shared ones in <folder>\.mcp.json,
    // which it skips when the project lists the name in disabledMcpjsonServers.
    internal static AgentEntry[] ParseJson(string text, bool projects, Func<string, string?>? projectFile = null)
    {
        using var json = JsonDocument.Parse(text, Lenient);
        var root = json.RootElement;
        var entries = Servers(root, null).ToList();
        if (projects && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("projects", out var list) &&
            list.ValueKind == JsonValueKind.Object)
            foreach (var project in list.EnumerateObject())
            {
                entries.AddRange(Servers(project.Value, project.Name));
                if (projectFile?.Invoke(project.Name) is not { } shared) continue;
                var off = project.Value.ValueKind == JsonValueKind.Object &&
                    project.Value.TryGetProperty("disabledMcpjsonServers", out var names) && names.ValueKind == JsonValueKind.Array
                    ? names.EnumerateArray().Select(n => n.ToString()).ToHashSet() : [];
                // shortcut: an unreadable .mcp.json is skipped, as Claude Code reports it itself; show it here if users miss entries.
                try
                {
                    using var file = JsonDocument.Parse(shared, Lenient);
                    entries.AddRange(Servers(file.RootElement, project.Name)
                        .Select(e => e with { Shared = true, Enabled = e.Enabled && !off.Contains(e.Name) }).ToList());
                }
                catch (JsonException) { }
            }
        return [.. entries];
    }

    private static string? ProjectFile(string folder)
    {
        try
        {
            string file = Path.Combine(folder, ".mcp.json");
            return Path.IsPathFullyQualified(file) && File.Exists(file) ? File.ReadAllText(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // For clients without a switch: the usual mcpServers layout, read by most stdio clients.
    internal static string ConfigJson() => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["mcpServers"] = new Dictionary<string, object> { [ServerName] = new { command = Installed, args = new[] { "mcp", "--desktop" } } }
    }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static IEnumerable<AgentEntry> Servers(JsonElement owner, string? scope)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty("mcpServers", out var servers) ||
            servers.ValueKind != JsonValueKind.Object) yield break;
        foreach (var server in servers.EnumerateObject())
        {
            var value = server.Value;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("command", out var command) ||
                command.ValueKind != JsonValueKind.String)
            {
                yield return new(server.Name, "", [], Scope: scope);
                continue;
            }
            string[] args = value.TryGetProperty("args", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToArray() : [];
            bool disabled = value.TryGetProperty("disabled", out var flag) && flag.ValueKind == JsonValueKind.True;
            yield return new(server.Name, command.GetString()!, args, !disabled, scope);
        }
    }

    internal static string? Mode(string[] args)
    {
        if (args is [.. var rest, "--no-prompt"]) args = rest;
        return args switch
        {
            ["mcp", "--desktop"] => "通用桌面",
            _ => null
        };
    }

    internal static Task<AgentStatus[]> Check(CancellationToken ct) => Check(Read(), Probe, ct);

    internal static async Task<AgentStatus[]> Check(AgentClient[] clients, Func<AgentEntry, CancellationToken, Task<string>> probe,
        CancellationToken ct)
    {
        var result = new List<AgentStatus>();
        foreach (var client in clients) result.Add(await Evaluate(client, probe, ct));
        return [.. result];
    }

    private static async Task<AgentStatus> Evaluate(AgentClient client, Func<AgentEntry, CancellationToken, Task<string>> probe,
        CancellationToken ct)
    {
        var lines = new List<string>();
        var ours = client.Ours;
        bool healthy = false;
        if (client.Error != null) lines.Add($"{client.Name}：无法读取配置 {client.ConfigPath}。{client.Error}");
        else if (client.Entries == null) lines.Add(client.CanChange ? $"{client.Name}：未接入。" : $"{client.Name}：未安装。");
        else
        {
            lines.Add(ours.Length switch
            {
                0 => $"{client.Name}：未接入。",
                1 => $"{client.Name}：已接入。",
                _ => $"{client.Name}：已接入 {ours.Length} 项，存在重复注册。"
            });
            foreach (var entry in ours)
            {
                var (line, ok) = await Describe(entry, probe, ct);
                lines.Add(line);
                healthy = ok && ours.Length == 1;
            }
            if (client.Conflict is { } other)
                lines.Add(other.Command.Length == 0 ? $"同名配置 {other.Title} 已被其他服务占用，请先在 {client.Name} 中处理。"
                    : $"同名配置 {other.Name} 指向其他程序 {other.Command}，需要先在 {client.Name} 中处理。");
            if (!client.CanChange) lines.Add($"未找到 {client.Name} 命令行，无法在这里注册或取消。");
        }
        if (client is { Direct: true, CanChange: true } && ours.Length == 0)
            lines.Add($"未找到 {client.Name} 命令行，注册时会直接写入 {client.ConfigPath}。");
        return new(client, ours.Length > 0, ours.Length > 0 && !healthy, string.Join(Environment.NewLine, lines));
    }

    private static async Task<(string Line, bool Ok)> Describe(AgentEntry entry, Func<AgentEntry, CancellationToken, Task<string>> probe,
        CancellationToken ct)
    {
        string title = entry.Title;
        string? mode = Mode(entry.Args);
        string problem =
            !Path.IsPathFullyQualified(entry.Command) || !File.Exists(entry.Command) ? $"找不到程序 {entry.Command}" :
            !string.Equals(Path.GetFullPath(entry.Command), Installed, StringComparison.OrdinalIgnoreCase) ?
                $"程序不是当前安装位置 {entry.Command}" :
            mode == null ? "参数无效 " + string.Join(" ", entry.Args) :
            !entry.Enabled ? "已停用" : "";
        if (problem.Length > 0) return ($"{title}：{mode ?? "未知模式"}，{problem}，需要修复。", false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            return ($"{title}：连接正常，{await probe(entry, timeout.Token)}。", true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ($"{title}：服务没有响应。{ex.Message}", false);
        }
    }

    internal static async Task<string> Probe(AgentEntry entry, CancellationToken ct)
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = ProductNames.Command, Command = entry.Command, Arguments = entry.Args
        }), cancellationToken: ct);
        var result = await client.CallToolAsync("desktop_status", new Dictionary<string, object?>(), cancellationToken: ct);
        string? status = result.IsError != true && result.StructuredContent is { } data &&
            data.TryGetProperty("status", out var value) ? value.GetString() : null;
        return status switch
        {
            "available" => "桌面空闲",
            "busy" => "桌面使用中",
            "cleanup_required" => "需要先恢复上次中断的任务",
            "desktop_unavailable" => "当前 Windows 会话无法开启独立桌面",
            _ => "状态未知"
        };
    }

    internal static AgentEntry Replacement(AgentClient client)
    {
        var originals = client.Ours;
        var scopes = originals.Select(e => (e.Scope, e.Shared)).Distinct().ToArray();
        var (folder, shared) = scopes.Length == 1 ? scopes[0] : (null, false);
        // A repair may re-enable an entry, but must not silently enable login prompts.
        string[] args = originals.Any(e => e.Args.Contains("--no-prompt"))
            ? ["mcp", "--desktop", "--no-prompt"] : ["mcp", "--desktop"];
        return new(ServerName, Installed, args, Scope: folder, Shared: shared);
    }

    internal static Task Change(AgentClient client, bool register, CancellationToken ct) =>
        Task.Run(() => Change(client, register, () => Read().Single(c => c.Name == client.Name), RunCli, ct), ct);

    internal static async Task UnregisterInstallation()
    {
        foreach (var client in Read())
            if (client.Ours.Any(e => e.FromInstallation))
                await Change(client, false, () => Read().Single(c => c.Name == client.Name), RunCli, CancellationToken.None,
                    installationOnly: true);
    }

    internal static async Task Change(AgentClient client, bool register, Func<AgentClient> read,
        Func<string, string[], string?, CancellationToken, Task> run, CancellationToken ct, bool installationOnly = false)
    {
        if (!client.CanChange) throw new InvalidOperationException(client.Error ?? $"未找到 {client.Name} 命令行。");
        if (register && client.Conflict != null) throw new InvalidOperationException("同名配置已被其他服务占用。");

        var remaining = client.Ours.ToList();
        var removed = new List<AgentEntry>();
        var replacement = register ? Replacement(client) : null;
        static bool SameSlot(AgentEntry a, AgentEntry b) => a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase)
            && a.Scope == b.Scope && a.Shared == b.Shared;
        static bool Same(AgentEntry a, AgentEntry b) => a.Name == b.Name && a.Scope == b.Scope && a.Shared == b.Shared &&
            a.Command == b.Command && a.Enabled == b.Enabled && a.Args.SequenceEqual(b.Args);

        AgentClient Latest()
        {
            var now = read();
            if (!now.CanChange || now.Name != client.Name || now.ConfigPath != client.ConfigPath || now.Cli != client.Cli)
                throw new InvalidOperationException("客户端或配置路径已变化，请重新检测。");
            return now;
        }

        void Recheck()
        {
            ct.ThrowIfCancellationRequested();
            var now = Latest();
            var ours = now.Ours;
            if ((register && now.Conflict != null) || ours.Length != remaining.Count ||
                remaining.Any(old => ours.Count(e => Same(e, old)) != 1))
                throw new InvalidOperationException("配置已变化，请重新检测并确认。");
        }

        Task Command(AgentEntry entry, bool add, CancellationToken token)
        {
            if (client.Cli == null)
            {
                CodexConfig.Write(client.ConfigPath, entry, add);
                return Task.CompletedTask;
            }
            string scope = entry.Scope == null ? "user" : entry.Shared ? "project" : "local";
            string[] option = client.Name == Claude ? ["--scope", scope] : [];
            string[] args = add ? ["mcp", "add", .. option, entry.Name, "--", entry.Command, .. entry.Args]
                : ["mcp", "remove", entry.Name, .. option];
            return run(client.Cli, args, entry.Scope, token);
        }

        async Task Remove(AgentEntry entry)
        {
            Recheck();
            removed.Add(entry);
            await Command(entry, false, ct);
            remaining.Remove(entry);
        }

        try
        {
            if (replacement != null)
            {
                var occupied = remaining.SingleOrDefault(e => SameSlot(e, replacement));
                // Keep a working canonical registration while removing duplicate names/scopes.
                if (occupied == null || !Same(occupied, replacement) || remaining.Count == 1)
                {
                    if (occupied != null) await Remove(occupied);
                    Recheck();
                    await Command(replacement, true, ct);
                    remaining.Add(replacement);
                }
            }
            foreach (var entry in remaining.ToArray())
                if ((!installationOnly || entry.FromInstallation) && (replacement == null || !SameSlot(entry, replacement)))
                    await Remove(entry);
            Recheck();
        }
        catch (Exception ex) when (removed.Count != 0)
        {
            // A failed CLI may already have changed the file. Never overwrite another writer's registration.
            var results = new List<string>();
            foreach (var old in removed.AsEnumerable().Reverse())
            {
                try
                {
                    AgentEntry? Current() => Latest().Entries?.SingleOrDefault(e => SameSlot(e, old));
                    var present = Current();
                    // mcp add always enables a service. Never turn a disabled entry back on during rollback
                    // or replay arbitrary command lines as CLI arguments.
                    if (present == null && old.Enabled && Mode(old.Args) != null)
                    {
                        await Command(old, true, CancellationToken.None);
                        present = Current();
                    }
                    if (present != null && Same(present, old)) results.Add(old.Title + " 已保留原注册");
                    else results.Add(old.Title + (present == null ? " 未恢复，请重新配置" : " 已变化，未覆盖"));
                }
                catch (Exception) { results.Add(old.Title + " 无法确认恢复，请重新检测"); }
            }
            throw new InvalidOperationException(string.Join("。", results) + "。" + ex.Message, ex);
        }
    }

    // cmd.exe parses a .cmd client's command line again, and names can come from a project's .mcp.json.
    // .NET quotes only arguments with white space, so operators elsewhere would start another command.
    private static bool UnsafeForCmd(string argument) => argument.IndexOfAny(['"', '%', '\r', '\n']) >= 0 ||
        !argument.Any(char.IsWhiteSpace) && argument.IndexOfAny(['&', '|', '<', '>', '^', '(', ')']) >= 0;

    internal static async Task RunCli(string cli, string[] args, string? folder, CancellationToken ct)
    {
        if (cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && args.FirstOrDefault(UnsafeForCmd) is { } rejected)
            throw new InvalidOperationException($"“{rejected}”含有命令行特殊字符，未执行。请在客户端配置中手动处理。");
        var info = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder ?? Home,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in args) info.ArgumentList.Add(argument);
        // A .cmd client looks up node by name. Do not let it find one in the project folder.
        info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"无法启动 {cli}。");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new TimeoutException($"{Path.GetFileName(cli)} {args[0]} {args[1]} 超过 60 秒未完成。");
        }
        if (process.ExitCode != 0)
        {
            string detail = (await error).Trim() is { Length: > 0 } text ? text : (await output).Trim();
            throw new InvalidOperationException($"{Path.GetFileName(cli)} {args[0]} {args[1]} 失败（{process.ExitCode}）。{detail}");
        }
    }
}
