using AgentDesk.Settings;
using System.Text.Json;

internal static partial class Program
{
    private static void CheckAgents(Panel host, string path)
    {
        string installed = AgentClients.Installed;
        var codex = AgentClients.ParseCodex($$"""
            [mcp_servers]

            [mcp_servers.rea]
            command = 'D:\Tools\node.exe'
            args = ['D:\x\rea.mjs', "mcp"]

            [mcp_servers.desktandem]
            command = '{{installed}}'
            args = [
              "mcp", # mode
              '--desktop',
            ]

            [mcp_servers.desktandem.env]
            command = 'C:\ignored.exe'

            [mcp_servers."old desk"]
            command = "C:\\Missing-DeskTandem\\DeskTandem.exe"
            args = ["mcp", "--desktop"]
            enabled = false

            [projects.'e:\desktandem']
            trust_level = "trusted"
            """);
        Require(codex.Length == 3 && codex[1].Name == "desktandem" && codex[1].Command == installed && codex[1].Enabled &&
            codex[1].Args.SequenceEqual(["mcp", "--desktop"]) && codex[2].Name == "old desk" &&
            codex[2].Command == @"C:\Missing-DeskTandem\DeskTandem.exe" && !codex[2].Enabled && !codex[0].IsDeskTandem,
            "Codex MCP tables, quoting, multi-line args and sub-tables");

        string Json(object value) => JsonSerializer.Serialize(value);
        var claude = AgentClients.ParseJson(Json(new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                ["desktandem"] = new { type = "stdio", command = installed, args = new[] { "mcp", "--desktop", "--no-prompt" } },
                ["web"] = new { type = "http", url = "https://example.test/mcp" }
            },
            ["projects"] = new Dictionary<string, object>
            {
                [@"E:\Work"] = new
                {
                    mcpServers = new { desk2 = new { command = installed, args = new[] { "mcp", "--bogus" } } },
                    disabledMcpjsonServers = new[] { "shared" }
                },
                [@"E:\Other"] = new { }
            }
        }), true, folder => folder switch
        {
            @"E:\Work" => Json(new { mcpServers = new { shared = new { command = installed, args = new[] { "mcp", "--desktop" } } } }),
            @"E:\Other" => "{broken",
            _ => null
        });
        Require(claude.Length == 4 && claude[0].Scope == null && claude[1] is { Name: "web", Command.Length: 0 } &&
            claude[2].Scope == @"E:\Work" && !claude[2].Shared && claude[3] is { Name: "shared", Scope: @"E:\Work", Shared: true, Enabled: false }, "Claude Code user, local and project scopes");
        var antigravity = AgentClients.ParseJson(Json(new
        {
            mcpServers = new
            {
                desktandem = new { command = @"C:\Tools\other.exe" },
                deskoff = new { command = installed, args = new[] { "mcp", "--desktop" }, disabled = true }
            },
            projects = new Dictionary<string, object> { [@"E:\Work"] = new { mcpServers = new { x = new { command = installed } } } }
        }), false);
        Require(antigravity.Length == 2 && !antigravity[1].Enabled, "Antigravity top-level servers and disabled flag");
        Require(AgentClients.Mode(["mcp", "--desktop", "--no-prompt"]) == "通用桌面" && AgentClients.Mode(["mcp"]) == null &&
            AgentClients.Mode(["mcp", "--mycodex", @"E:\MyCodex"]) == null, "Only the general desktop mode is valid");
        Require(AgentClients.FindCli("cmd", Environment.SystemDirectory) is { } cmd && cmd.EndsWith(@"\cmd.exe") &&
            AgentClients.FindCli("desktandem-missing-cli") == null, "Command line lookup");

        int probes = 0;
        AgentEntry ok = new("desktandem", installed, ["mcp", "--desktop"]);
        var found = AgentClients.Check(
        [
            new("Codex", "codex.toml", codex, Cli: "codex.cmd"), new("Claude Code", "claude.json", claude, Cli: "claude.exe"),
            new("Antigravity", "mcp_config.json", antigravity), new("Healthy", "h.json", [ok], Cli: "h.exe"),
            new("Missing", "none.json", null), new("Fresh", "none.json", null, Cli: "f.exe"),
            new("Broken", "broken.json", null, "bad", "b.exe")
        ], (entry, _) =>
        {
            probes++;
            return entry.Args.Contains("--no-prompt") ? throw new IOException("closed") : Task.FromResult("桌面空闲");
        }, CancellationToken.None).GetAwaiter().GetResult();
        string[][] expected =
        [
            ["Codex：已接入 2 项，存在重复注册。", "desktandem：连接正常，桌面空闲。",
                @"old desk：通用桌面，找不到程序 C:\Missing-DeskTandem\DeskTandem.exe，需要修复。"],
            ["Claude Code：已接入 3 项，存在重复注册。", "desktandem：服务没有响应。closed",
                @"desk2（仅项目 E:\Work）：未知模式，参数无效 mcp --bogus，需要修复。",
                @"shared（项目 E:\Work 的 .mcp.json）：通用桌面，已停用，需要修复。"],
            ["Antigravity：已接入。", "deskoff：通用桌面，已停用，需要修复。",
                @"同名配置 desktandem 指向其他程序 C:\Tools\other.exe，需要先在 Antigravity 中处理。",
                "未找到 Antigravity 命令行，无法在这里注册或取消。"],
            ["Healthy：已接入。", "desktandem：连接正常，桌面空闲。"],
            ["Missing：未安装。"], ["Fresh：未接入。"], ["Broken：无法读取配置 broken.json。bad"]
        ];
        Require(found.Select(f => f.Text.Split(Environment.NewLine)).Zip(expected).All(p => p.First.SequenceEqual(p.Second)) &&
            probes == 3, "Agent status lines and probes");
        Require(found.Select(f => (f.Registered, f.NeedsRepair)).SequenceEqual([(true, true), (true, true), (true, true),
            (true, false), (false, false), (false, false), (false, false)]), "Registration and repair state");
        Require(found.Select(f => f.Client.CanChange).SequenceEqual([true, true, false, true, false, true, false]),
            "Changes need the command line and a readable config");

        var calls = new List<string>();
        var actual = found[0].Client;
        bool failNextAdd = false, replaceDuringFailure = false;
        Task Run(string cli, string[] args, string? folder, CancellationToken _)
        {
            calls.Add($"{cli} {string.Join(" ", args)} @{folder}");
            bool shared = args.Contains("project");
            if (args[1] == "remove")
            {
                actual = actual with { Entries = actual.Entries!.Where(e => e.Name != args[2] ||
                    e.Scope != folder || e.Shared != shared).ToArray() };
            }
            else
            {
                int index = Array.IndexOf(args, "--");
                if (failNextAdd)
                {
                    failNextAdd = false;
                    if (replaceDuringFailure) actual = actual with { Entries = [new("desktandem", "other.exe", [], Scope: folder, Shared: shared)] };
                    throw new IOException("simulated failure");
                }
                actual = actual with { Entries = [.. actual.Entries ?? [],
                    new(args[index - 1], args[index + 1], args[(index + 2)..], Scope: folder, Shared: shared)] };
            }
            return Task.CompletedTask;
        }
        void Execute(AgentClient client, bool register) =>
            AgentClients.Change(client, register, () => actual, Run, CancellationToken.None).GetAwaiter().GetResult();
        void Change(AgentClient client, bool register, params string[] expect)
        {
            actual = client;
            calls.Clear();
            Execute(client, register);
            Require(calls.SequenceEqual(expect), $"{client.Name} {(register ? "register" : "unregister")} commands");
        }
        string add = $"desktandem -- {installed} mcp --desktop @";
        Change(found[0].Client, true, "codex.cmd mcp remove old desk @");
        Change(found[1].Client, false, "claude.exe mcp remove desktandem --scope user @",
            @"claude.exe mcp remove desk2 --scope local @E:\Work", @"claude.exe mcp remove shared --scope project @E:\Work");
        Change(found[5].Client, true, "f.exe mcp add " + add);
        Change(found[1].Client with { Entries = [] }, true, "claude.exe mcp add --scope user " + add);
        var conflict = found[2].Client with { Cli = "agy.exe" };
        Change(conflict, false, "agy.exe mcp remove deskoff @");
        var http = AgentClients.ParseCodex("[mcp_servers.desktandem]\nurl='https://example.invalid/mcp'");
        var web = AgentClients.ParseJson("""{"mcpServers":{"desktandem":{"url":"https://example.invalid/mcp"}}}""", true);
        var project = new AgentEntry("desktandem", @"C:\Old\DeskTandem.exe", ["mcp", "--desktop", "--no-prompt"],
            Scope: @"E:\Work", Shared: true);
        var original = found[1].Client with { Entries = [project] };
        actual = original with { Entries = [project with { Command = installed }, ok with { Name = "other",
            Command = @"C:\Other\DeskTandem.exe" }, ok with { Command = installed.ToUpperInvariant() }] };
        calls.Clear();
        AgentClients.Change(actual, false, () => actual, Run, CancellationToken.None, installationOnly: true)
            .GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["claude.exe mcp remove desktandem --scope user @"]) &&
            actual.Ours.Length == 2 && actual.Ours.All(e => !e.FromInstallation),
            "Uninstall preserves another installation and shared project entries");
        var merged = AgentClients.Replacement(found[1].Client);
        Require(merged.Scope == null && merged.Args.Contains("--no-prompt"), "Merging scopes keeps unattended login");
        Change(original, true, @"claude.exe mcp remove desktandem --scope project @E:\Work",
            $@"claude.exe mcp add --scope project desktandem -- {installed} mcp --desktop --no-prompt @E:\Work");
        void Refuse(AgentClient client)
        {
            try { Execute(client, true); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Unsafe agent change accepted");
        }
        foreach (var refused in new[] { conflict, found[2].Client, found[6].Client,
            found[0].Client with { Entries = http }, original with { Entries = web } })
        {
            actual = refused;
            calls.Clear();
            Refuse(refused);
            Require(calls.Count == 0, "Refused change runs nothing");
        }
        actual = original with { Entries = [project with { Command = "other.exe" }] };
        Refuse(original);
        Require(calls.Count == 0, "Recheck targets before deletion");
        actual = original;
        failNextAdd = true;
        Refuse(original);
        Require(calls.Count == 3 && actual.Ours.Single().Command == project.Command &&
            actual.Ours.Single().Args.SequenceEqual(project.Args) && actual.Ours.Single().Shared,
            "Failed repair restores previous scope, command and options");
        calls.Clear();
        actual = original;
        failNextAdd = replaceDuringFailure = true;
        Refuse(original);
        Require(calls.Count == 2 && actual.Conflict != null, "Rollback cannot overwrite a newly occupied name");
        // Off the UI thread: a WinForms context would deadlock this blocking wait.
        string status = Task.Run(() => AgentClients.Probe(new("desktandem", installed, ["mcp", "--desktop", "--no-prompt"]),
            CancellationToken.None)).GetAwaiter().GetResult();
        Require(status != "状态未知", "Probe reads desktop_status from a real stdio server");
        CheckCmdClient();
        CheckCodexConfig();
        CheckAgentPage(host, path, installed);
        Console.WriteLine("Agent detection, registration commands, probe and agent switches passed.");
    }

    // npm installs clients as .cmd files, and a project's .mcp.json chooses the entry name passed to them.
    private static void CheckCmdClient()
    {
        var folder = Directory.CreateTempSubdirectory("DeskTandem.Cmd.");
        try
        {
            string cli = Path.Combine(folder.FullName, "claude.cmd"), output = Path.Combine(folder.FullName, "out.txt");
            string marker = Path.Combine(folder.FullName, "injected.txt");
            File.WriteAllText(cli, "@echo off\r\n>out.txt echo %*\r\ndesktandem-planted.exe >>out.txt\r\nexit /b 0\r\n");
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), Path.Combine(folder.FullName, "desktandem-planted.exe"));
            void Run(string name) => Task.Run(() => AgentClients.RunCli(cli, ["mcp", "remove", name], folder.FullName,
                CancellationToken.None)).GetAwaiter().GetResult();
            foreach (string name in new[] { "x&echo.1>injected.txt", "x|more>injected.txt", "x)else(more", "%PATH%", "a \"&more", "x\r\nmore" })
            {
                try { Run(name); }
                catch (InvalidOperationException) { continue; }
                throw new InvalidOperationException("Command operators reached cmd.exe: " + name);
            }
            Require(!File.Exists(output) && !File.Exists(marker), "Refused names never start the client");
            Run("old & desk");
            var lines = File.ReadAllLines(output);
            Require(lines[0].Trim() == "mcp remove \"old & desk\"" && !File.Exists(marker), "Quoted names stay literal");
            Require(lines.Length == 1, "A client in a project folder does not run that folder's programs");
        }
        finally { folder.Delete(true); }
    }

    // ChatGPT and MyCodex bring no command line, so the shared config.toml is edited directly.
    private static void CheckCodexConfig()
    {
        AgentEntry entry = new("desktandem", @"C:\Users\O'Brien\DeskTandem.exe", ["mcp", "--desktop"]);
        const string table = "[mcp_servers.desktandem]\ncommand = \"C:\\\\Users\\\\O'Brien\\\\DeskTandem.exe\"\nargs = [\"mcp\", \"--desktop\"]\n";
        Require(CodexConfig.Edit("", entry, true) == table, "New Codex config");
        foreach (string text in new[] { "model = \"x\"\n", "model = \"x\"\r\n\r\n[tui]\r\na = 1\r\n", "\uFEFF# 注释\n[mcp_servers]\n[mcp_servers.other]\ncommand = \"a\"\n",
            "mcp_servers.other.command = \"a\"\n", "note = \"\"\"\n[mcp_servers.fake]\ndesktandem = 1\n\"\"\"\nb = '#'\n" })
        {
            string added = CodexConfig.Edit(text, entry, true);
            string line = text.Contains("\r\n") ? "\r\n" : "\n";
            Require(added == text + line + table.Replace("\n", line) && CodexConfig.Edit(added, entry, false) == text,
                "Adding and removing leaves the rest of the Codex config unchanged");
        }
        Require(CodexConfig.Edit("a = 1", entry, true) == "a = 1\n\n" + table, "A last line without a line break stays separate");
        Require(CodexConfig.Edit("a = 1\n\n" + table + "enabled_tools = [\n  \"x\", # ]\n]\n# inside\nenabled = true\n\n[mcp_servers.desktandem.tools.desktop_open]\n" +
            "approval_mode = \"approve\"\n\n# keep\n[[hooks.stop]] # keep\nb = 2\n[mcp_servers.desktandem2]\ncommand = \"b\"\n", entry, false) ==
            "a = 1\n\n# keep\n[[hooks.stop]] # keep\nb = 2\n[mcp_servers.desktandem2]\ncommand = \"b\"\n", "Removal takes sub-tables only");
        foreach (string text in new[] { "mcp_servers = { other = { command = \"a\" } }\n", "mcp_servers.desktandem.command = \"a\"\n",
            "[mcp_servers]\ndesktandem = { command = \"a\" }\n", "[\"mcp_servers\".desktandem]\ncommand = \"a\"\n", "a = \"\"\"\nopen\n" })
        {
            try { CodexConfig.Edit(text, entry, true); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Unsafe Codex config edited: " + text);
        }

        var folder = Directory.CreateTempSubdirectory("DeskTandem.Codex.");
        try
        {
            string config = Path.Combine(folder.FullName, "config.toml");
            AgentClient Read() => AgentClients.ReadCodex(folder.FullName, null);
            void Change(bool register, bool installationOnly = false) => AgentClients.Change(Read(), register, Read,
                (_, _, _, _) => throw new InvalidOperationException("No command line to run"), CancellationToken.None, installationOnly)
                .GetAwaiter().GetResult();
            Require(!AgentClients.ReadCodex(folder.FullName + ".missing", null).CanChange &&
                !AgentClients.ReadCodex(folder.FullName, "codex.exe").Direct && Read() is { CanChange: true, Entries: null },
                "A Codex folder is enough to register");
            var fresh = AgentClients.Check([Read()], (_, _) => Task.FromResult(""), CancellationToken.None).GetAwaiter().GetResult()[0];
            Require(fresh.Text.Split(Environment.NewLine).SequenceEqual(["Codex：未接入。", $"未找到 Codex 命令行，注册时会直接写入 {config}。"]),
                "Direct registration is explained");
            Change(true);
            Require(Read().Ours is [{ FromInstallation: true, Enabled: true }] && folder.GetFiles().Length == 1, "Direct registration");
            const string other = "model = \"x\"\n\n[mcp_servers.old]\ncommand = 'C:\\Old\\DeskTandem.exe'\nargs = [\"mcp\", \"--desktop\"]\nenabled = false\n";
            File.WriteAllText(config, other);
            Change(true);
            Require(Read().Entries is [{ Name: "desktandem", FromInstallation: true }] &&
                folder.GetFiles("config.toml.*.bak").Any(f => File.ReadAllText(f.FullName) == other) && folder.GetFiles("*.tmp").Length == 0,
                "Direct repair keeps a backup");
            Change(false, installationOnly: true);
            Require(File.ReadAllText(config) == "model = \"x\"\n", "Uninstall removes a direct registration");
            File.WriteAllText(config, "mcp_servers = {}\n");
            try { Change(true); }
            catch (InvalidOperationException) { }
            Require(File.ReadAllText(config) == "mcp_servers = {}\n", "A refused config stays untouched");
        }
        finally { folder.Delete(true); }
    }

    private static void CheckAgentPage(Panel host, string path, string installed)
    {
        AgentStatus State(string name, bool registered, bool repair = false, string? cli = "cli") =>
            new(new(name, "config", registered ? [new("desktandem", installed, ["mcp", "--desktop"])] : [], Cli: cli),
                registered, repair, $"{name}：{(registered ? "已接入" : "未接入")}。");
        var states = new[] { State("Codex", true), State("Claude Code", false), State("Antigravity", false, cli: null) };
        Exception? checkFailure = null, changeFailure = null;
        var changes = new List<string>();
        using var form = new SettingsForm(path, checkAgents: _ => checkFailure == null ? Task.FromResult(states) :
            Task.FromException<AgentStatus[]>(checkFailure), changeAgent: (client, register, _) =>
        {
            changes.Add($"{client.Name} {register}");
            if (changeFailure != null) return Task.FromException(changeFailure);
            int index = Array.FindIndex(states, s => s.Client.Name == client.Name);
            states[index] = State(client.Name, register);
            return Task.CompletedTask;
        }) { TopLevel = false };
        string? question = null;
        bool answer = false;
        form.Confirm = (text, _) => { question = text; return answer; };
        host.Controls.Add(form);
        form.Visible = true;
        var controls = Controls(form).ToList();
        var switches = controls.OfType<CheckBox>().Take(3).ToArray();
        var text = controls.OfType<TextBox>().Take(3).ToArray();
        var repair = controls.OfType<Button>().Single(b => b.AccessibleName == "修复");
        var config = controls.OfType<TextBox>().Single(t => t.AccessibleName == "通用配置");
        using (var parsed = JsonDocument.Parse(config.Text))
        {
            var server = parsed.RootElement.GetProperty("mcpServers").GetProperty("desktandem");
            Require(config.ReadOnly && config.TabStop && server.GetProperty("command").GetString() == installed &&
                server.GetProperty("args").EnumerateArray().Select(a => a.GetString()).SequenceEqual(["mcp", "--desktop"]) &&
                controls.OfType<Button>().Single(b => b.AccessibleName == "复制配置").Enabled, "Copyable config for other clients");
        }
        Require(switches.All(s => !s.Enabled) && text.All(t => t.Text == "正在检测。" && t.Multiline), "Detection pending");
        Application.DoEvents();
        Require(switches.Select(s => (s.Checked, s.Enabled)).SequenceEqual([(true, true), (false, true), (false, false)]) &&
            text[0].Text == "Codex：已接入。" && text[2].Text == "Antigravity：未接入。" && !repair.Enabled,
            "Switches follow registration and need the command line");
        Require(Shortcut(form, Keys.Alt | Keys.Q) && switches[1].Checked && changes.SequenceEqual(["Claude Code True"]) &&
            question == null && text[1].Text.StartsWith("已注册，重启 Claude Code 后生效。") && form.ActiveControl == switches[1],
            "Checking registers without a prompt and keeps focus");
        Require(Shortcut(form, Keys.Alt | Keys.X) && switches[0].Checked && changes.Count == 1 &&
            question!.Contains(installed) && question.Contains("其他 MCP 服务不受影响"), "Declined removal reverts the switch");
        answer = true;
        Require(Shortcut(form, Keys.Alt | Keys.X) && !switches[0].Checked && changes[^1] == "Codex False" &&
            text[0].Text.StartsWith("已取消注册，重启 ChatGPT、MyCodex 等使用 Codex 的程序后生效。"), "Confirmed removal");
        changeFailure = new InvalidOperationException("denied");
        Require(Shortcut(form, Keys.Alt | Keys.X) && !switches[0].Checked && text[0].Text.StartsWith("注册失败。denied"),
            "Failed registration reverts the switch");
        changeFailure = null;
        states[0] = State("Codex", true, repair: true);
        Require(Shortcut(form, Keys.Alt | Keys.T) && repair.Enabled && switches[0].Checked, "Recheck finds a broken entry");
        question = null;
        Require(Shortcut(form, Keys.Alt | Keys.P) && changes[^1] == "Codex True" && question != null && question.Contains("用户范围") && question.Contains("需要时弹出登录框") && !repair.Enabled,
            "Repair re-registers after confirmation");
        checkFailure = new IOException("boom");
        Require(Shortcut(form, Keys.Alt | Keys.T) && text.All(t => t.Text == "无法检测接入状态。boom") &&
            switches.All(s => !s.Enabled) && controls.OfType<Button>().Single(b => b.AccessibleName == "重新检测").Enabled,
            "Detection failure is shown and blocks changes");
    }
}
