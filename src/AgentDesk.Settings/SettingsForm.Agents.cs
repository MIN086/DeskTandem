namespace AgentDesk.Settings;

// Each switch shows whether the client has a DeskTandem entry. Checking registers, clearing removes every DeskTandem entry.
internal sealed partial class SettingsForm
{
    private static readonly string[] AgentNames = [AgentClients.Codex, AgentClients.Claude, AgentClients.Antigravity];
    private readonly CheckBox[] agentSwitches =
        [Toggle(AgentClients.Codex, "X"), Toggle(AgentClients.Claude, "Q"), Toggle(AgentClients.Antigravity, "G")];
    private readonly TextBox[] agentText = AgentNames.Select(name => Status(name + " 状态", 3)).ToArray();
    private readonly Button recheckAgents = ActionButton("重新检测", "T");
    private readonly Button repairAgents = ActionButton("修复", "P");
    private readonly TextBox configText = Status("通用配置", 6);
    private readonly Button copyConfig = ActionButton("复制配置", "Y");
    private readonly AgentStatus?[] agents = new AgentStatus?[AgentNames.Length];
    private Func<CancellationToken, Task<AgentStatus[]>>? checkAgents;
    private Func<AgentClient, bool, CancellationToken, Task>? changeAgent;
    private bool agentBusy;
    private bool agentChanging;

    // Without a check function (tests) the page stays idle and changes nothing.
    private void AddAgentsPage(Func<CancellationToken, Task<AgentStatus[]>>? check, Func<AgentClient, bool, CancellationToken, Task>? change,
        Func<AgentClient[], SkillPlace[]>? skillPlaces)
    {
        checkAgents = check;
        changeAgent = change;
        var page = AddPage(tabs, "智能体");
        AddWide(page, Caption($"勾选即在该智能体中注册{ProductNames.Name}，取消勾选即移除。\n更改后需要重启对应的智能体。"));
        for (int i = 0; i < AgentNames.Length; i++)
        {
            int index = i;
            agentText[i].Text = check == null ? "未检测。" : "正在检测。";
            AddWide(page, agentSwitches[i]);
            AddWide(page, agentText[i]);
            agentSwitches[i].CheckedChanged += async (_, _) =>
            {
                if (!agentBusy) await ChangeAgents([index], agentSwitches[index].Checked);
            };
        }
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, TabStop = false, WrapContents = true };
        recheckAgents.TabIndex = 0;
        repairAgents.TabIndex = 1;
        buttons.Controls.AddRange([recheckAgents, repairAgents]);
        AddWide(page, buttons);
        AddSkillGroup(page, skillPlaces);
        var other = AddGroup(page, "其他客户端");
        AddWide(other, Caption("其他支持本地 stdio 的客户端可使用以下配置。\n不想弹出登录窗口时，在 args 末尾加入 \"--no-prompt\"。"));
        configText.Text = AgentClients.ConfigJson().ReplaceLineEndings("\r\n");
        AddWide(other, configText);
        AddWide(other, copyConfig);
        UpdateAgentControls();

        copyConfig.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(configText.Text);
                Announce(copyConfig, "已复制配置。");
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                MessageBox.Show(this, ex.Message, "无法复制配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        recheckAgents.Click += async (_, _) =>
        {
            if (agentBusy) return;
            var origin = ActiveControl;
            await RefreshAgents();
            Restore(origin);
        };
        repairAgents.Click += async (_, _) => await ChangeAgents(Enumerable.Range(0, AgentNames.Length)
            .Where(i => agents[i] is { NeedsRepair: true, Client.CanChange: true }).ToArray(), true);
        FormClosing += (_, e) =>
        {
            if (!agentChanging || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Announce(tabs, "正在更改智能体配置，完成后再关闭。");
        };
        // Opening the window is read by the screen reader itself; the detection results stay in the status boxes.
        if (check != null) Shown += async (_, _) => await RefreshAgents(announce: false);
    }

    private async Task RefreshAgents(string?[]? notes = null, bool announce = true)
    {
        if (checkAgents == null || IsDisposed) return;
        agentBusy = true;
        UpdateAgentControls();
        AgentStatus[] found = [];
        string? failure = null;
        try { found = await checkAgents(CancellationToken.None); }
        catch (Exception ex) { failure = "无法检测接入状态。" + ex.Message; }
        if (IsDisposed) return;
        var summary = new List<string>();
        for (int i = 0; i < AgentNames.Length; i++)
        {
            var status = agents[i] = found.FirstOrDefault(s => s.Client.Name == AgentNames[i]);
            agentSwitches[i].Checked = status?.Registered == true;
            string text = status?.Text ?? failure ?? $"{AgentNames[i]}：未检测。";
            if (notes?[i] is { } note) text = note + Environment.NewLine + text;
            ShowStatus(agentText[i], text);
            if (notes == null || notes[i] != null) summary.Add(text.Split(Environment.NewLine)[0]);
        }
        agentBusy = false;
        UpdateAgentControls();
        RefreshSkill();
        if (announce) Announce(tabs, string.Join(" ", summary.Distinct()));
    }

    private void UpdateAgentControls()
    {
        for (int i = 0; i < AgentNames.Length; i++)
            agentSwitches[i].Enabled = !agentBusy && changeAgent != null &&
                agents[i] is { Client.CanChange: true } status && (status.Registered || status.Client.Conflict == null);
        recheckAgents.Enabled = !agentBusy && checkAgents != null;
        if (agentBusy) installSkill.Enabled = removeSkill.Enabled = false;
        repairAgents.Enabled = !agentBusy && changeAgent != null && agents.Any(s => s is { NeedsRepair: true, Client.CanChange: true });
    }

    private async Task ChangeAgents(int[] indexes, bool register)
    {
        if (agentBusy || changeAgent == null || IsDisposed) return;
        var origin = ActiveControl;
        var targets = indexes.Where(i => agents[i] is { Client.CanChange: true }).ToArray();
        var summary = new List<string>();
        foreach (int i in targets)
        {
            var client = agents[i]!.Client;
            summary.AddRange(client.Ours.Select(e => $"{client.Name}：{e.Title}，{e.Command}，{Prompt(e)}"));
            if (!register || client.Ours.Length == 0) continue;
            var target = AgentClients.Replacement(client);
            string scope = target.Scope == null ? "用户范围" : target.Title;
            summary.Add($"修复后保留一项，{scope}，{Prompt(target)}。");
        }
        static string Prompt(AgentEntry e) => e.Args.Contains("--no-prompt") ? "不弹出登录框" : "需要时弹出登录框";
        if (summary.Count > 0 && !Confirm($"确定{(register ? "修复" : "移除")}以下{ProductNames.Name}配置吗？\n" +
            $"{string.Join("\n", summary)}\n其他 MCP 服务不受影响。", register ? "修复接入" : "取消注册"))
            targets = [];
        if (targets.Length == 0)
        {
            agentBusy = true;
            foreach (int i in indexes) agentSwitches[i].Checked = agents[i]?.Registered == true;
            agentBusy = false;
            Restore(origin);
            return;
        }
        agentBusy = agentChanging = true;
        UpdateAgentControls();
        var notes = new string?[AgentNames.Length];
        foreach (int i in targets)
        {
            var client = agents[i]!.Client;
            ShowStatus(agentText[i], register ? "正在注册。" : "正在取消注册。");
            try
            {
                await changeAgent(client, register, CancellationToken.None);
                string host = client.Name == AgentClients.Codex ? "ChatGPT、MyCodex 等使用 Codex 的程序" : client.Name + " ";
                notes[i] = $"{(register ? "已注册" : "已取消注册")}，重启 {host}后生效。";
            }
            catch (Exception ex)
            {
                notes[i] = (register ? "注册失败。" : "取消注册失败。") + ex.Message;
            }
        }
        agentChanging = false;
        await RefreshAgents(notes);
        Restore(origin);
    }

    private void Restore(Control? origin)
    {
        if (IsDisposed) return;
        if (origin is { Enabled: true, Visible: true }) origin.Select();
        else recheckAgents.Select();
    }
}
