namespace AgentDesk.Settings;

// One pair of buttons covers every agent, because Codex and Antigravity read the same file.
internal sealed partial class SettingsForm
{
    private readonly TextBox skillText = Status("Skill 状态", 3);
    private readonly Button installSkill = ActionButton("安装 Skill", "I");
    private readonly Button removeSkill = ActionButton("移除 Skill", "E");
    private Func<AgentClient[], SkillPlace[]>? readSkill;
    private SkillPlace[] skill = [];

    private void AddSkillGroup(TableLayoutPanel page, Func<AgentClient[], SkillPlace[]>? read)
    {
        readSkill = read;
        var group = AddGroup(page, "使用说明（Skill）");
        AddWide(group, Caption("告诉智能体哪些程序和测试要放进并肩桌面，以及怎样避免打扰主桌面。\n一次为本机已安装的智能体装好，请同时在上方勾选接入。"));
        skillText.Text = read == null ? "未检测。" : "正在检测。";
        AddWide(group, skillText);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, TabStop = false, WrapContents = true };
        installSkill.Enabled = removeSkill.Enabled = false;
        installSkill.TabIndex = 0;
        removeSkill.TabIndex = 1;
        buttons.Controls.AddRange([installSkill, removeSkill]);
        AddWide(group, buttons);
        installSkill.Click += (_, _) => ChangeSkill(true);
        removeSkill.Click += (_, _) => ChangeSkill(false);
    }

    private void RefreshSkill(string? note = null)
    {
        if (readSkill == null) return;
        string text;
        try
        {
            skill = readSkill(agents.OfType<AgentStatus>().Select(s => s.Client).ToArray());
            var shown = skill.Where(p => p.Wanted || p.State != SkillState.Missing).ToArray();
            text = shown.Length == 0 ? (agents.All(a => a == null) ? "未检测。" : "未找到支持的智能体。") : string.Join(Environment.NewLine, shown.Select(p => $"{p.Users}：" + p.State switch
            {
                SkillState.Current => "已是最新。",
                SkillState.Outdated => "可更新。",
                SkillState.Modified => "已被修改，或不是由本程序安装。",
                _ => "未安装。"
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skill = [];
            text = "无法读取 Skill。" + ex.Message;
        }
        var pending = skill.Where(p => p.Wanted && p.State != SkillState.Current).ToArray();
        string action = pending.Any(p => p.State != SkillState.Missing) ? "更新 Skill" : "安装 Skill";
        installSkill.AccessibleName = action;
        installSkill.Text = action + "(&I)";
        installSkill.Enabled = pending.Length > 0;
        removeSkill.Enabled = skill.Any(p => p.State != SkillState.Missing);
        ShowStatus(skillText, note == null ? text : note + Environment.NewLine + text);
    }

    private void ChangeSkill(bool install)
    {
        if (agentBusy) return;
        var origin = ActiveControl;
        var places = skill;
        var edited = places.Where(p => p.State == SkillState.Modified && (p.Wanted || !install)).ToArray();
        string backup = edited.Length == 0 ? "" : "\n以下文件已被修改，或不是由本程序安装，会先在原位置备份：\n" + string.Join("\n", edited.Select(p => p.File));
        if ((!install || edited.Length > 0) && !Confirm(install ? $"确定更新 Skill 吗？{backup}" :
            $"确定为所有智能体移除并肩桌面 Skill 吗？{backup}", install ? "更新 Skill" : "移除 Skill")) return;
        string note;
        try
        {
            if (install) AgentSkill.Install(places);
            else AgentSkill.Remove(places);
            note = install ? "已安装最新的 Skill。对话中未出现时，请重启智能体。" : "已移除 Skill。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note = (install ? "安装失败。" : "移除失败。") + ex.Message;
        }
        RefreshSkill(note);
        // The pressed button is disabled once nothing is left for it to do.
        if (origin is { Enabled: true }) origin.Select();
        else (install ? removeSkill : installSkill).Select();
        Announce(tabs, note);
    }
}
