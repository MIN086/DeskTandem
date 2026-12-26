using AgentDesk.Settings;
using System.Diagnostics;

internal static partial class Program
{
    private static AgentClient SkillClient(string name, string? command = null) =>
        new(name, "config", command == null ? [] : [new("desktandem", command, ["mcp", "--desktop"])], Cli: "cli");

    private static void CheckSkill()
    {
        var root = Directory.CreateTempSubdirectory("DeskTandem.Skill.");
        try
        {
            AgentClient[] all = [SkillClient("Codex"), SkillClient("Claude Code"), SkillClient("Antigravity")];
            string home = root.CreateSubdirectory("home").FullName;
            string shared = Path.Combine(home, ".agents", "skills", "desktandem", "SKILL.md");
            string claude = Path.Combine(home, ".claude", "skills", "desktandem", "SKILL.md");
            SkillPlace[] Read(params AgentClient[] clients) => AgentSkill.Read(clients, home, null);
            string States() => string.Join(" ", Read(all).Select(p => p.State));
            string[] Backups(string file) => Directory.GetFiles(Path.GetDirectoryName(file)!, "*.bak");

            Require(AgentSkill.Text.StartsWith("---\nname: desktandem\n") && !AgentSkill.Text.Contains('\r'), "Built-in skill");
            Require(Read(all).Select(p => (p.Users, p.File, p.Wanted)).SequenceEqual(
                [("Codex、Antigravity", shared, true), ("Claude Code", claude, true)]) && States() == "Missing Missing",
                "Two folders cover every agent");
            string other = Path.Combine(home, "other");
            Require(AgentSkill.Read(all, home, other)[1].File == Path.Combine(other, "skills", "desktandem", "SKILL.md"),
                "CLAUDE_CONFIG_DIR moves the Claude Code folder");
            var absent = SkillClient("Claude Code") with { Entries = null, Cli = null };
            AgentSkill.Install(Read(SkillClient("Antigravity"), absent));
            Require(File.ReadAllText(shared) == AgentSkill.Text && !Directory.Exists(Path.Combine(home, ".claude")) &&
                Read(absent)[0] is { Wanted: false, State: SkillState.Current }, "Only installed agents get the skill");
            AgentSkill.Install(Read(all));
            Require(States() == "Current Current" && Directory.GetFiles(Path.GetDirectoryName(claude)!).Length == 1,
                "Install leaves no temporary file");
            File.WriteAllText(claude, AgentSkill.Text.ReplaceLineEndings("\r\n"));
            Require(States() == "Current Current", "Line endings are not an edit");

            File.WriteAllText(shared, AgentSkill.Sign("---\nname: desktandem\n---\nold\n"));
            Require(States() == "Outdated Current", "An untouched older version");
            AgentSkill.Install(Read(all));
            Require(States() == "Current Current" && Backups(shared).Length == 0, "Update without a backup");
            string mine = AgentSkill.Text.Replace("# 并肩桌面", "# 我的规则");
            File.WriteAllText(shared, mine);
            Require(States() == "Modified Current", "An edited copy");
            AgentSkill.Install(Read(all));
            Require(States() == "Current Current" && File.ReadAllText(Backups(shared).Single()) == mine, "Update backs up edits");
            File.Delete(Backups(shared).Single());

            // Uninstall keeps edits, and keeps everything while another copy is still registered.
            File.WriteAllText(shared, mine);
            string copy = Path.Combine(home, ProductNames.CommandFile);
            File.WriteAllText(copy, "");
            AgentClient[] registered = [SkillClient("Codex", copy)];
            AgentSkill.Uninstall(registered, Read(all));
            Require(States() == "Modified Current", "Another registered copy keeps the skill");
            File.Delete(copy);
            AgentSkill.Uninstall(registered, Read(all));
            Require(States() == "Modified Missing" && !Directory.Exists(Path.GetDirectoryName(claude)) &&
                Directory.Exists(Path.Combine(home, ".claude", "skills")), "Uninstall removes only the untouched copy");
            AgentSkill.Remove(Read(all));
            Require(States() == "Missing Missing" && File.ReadAllText(Backups(shared).Single()) == mine, "Removal backs up edits");
            Directory.Delete(Path.GetDirectoryName(shared)!, true);

            // A linked folder: install writes once, removal takes the link and never follows it.
            void Link(string link, string target)
            {
                using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                process.WaitForExit();
                Require(process.ExitCode == 0, "Create junction");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
            Link(Path.GetDirectoryName(claude)!, Path.GetDirectoryName(shared)!);
            File.WriteAllText(shared, mine);
            AgentSkill.Install(Read(all));
            Require(States() == "Current Current" && Backups(shared).Length == 1, "Linked folders are written once");
            File.Delete(Backups(shared).Single());
            AgentSkill.Uninstall([], Read(all));
            Require(!Directory.Exists(Path.GetDirectoryName(claude)) && !Directory.Exists(Path.GetDirectoryName(shared)),
                "Uninstall removes the link and its target");
            string own = root.CreateSubdirectory("own").FullName;
            File.WriteAllText(Path.Combine(own, "SKILL.md"), mine);
            Link(Path.GetDirectoryName(claude)!, own);
            AgentSkill.Remove(Read(all));
            Require(!Directory.Exists(Path.GetDirectoryName(claude)) && File.ReadAllText(Path.Combine(own, "SKILL.md")) == mine,
                "Removal leaves the user's linked folder alone");
            // The whole skills folder can be linked too.
            Directory.Delete(Path.Combine(home, ".claude", "skills"));
            Link(Path.Combine(home, ".claude", "skills"), Path.Combine(home, ".agents", "skills"));
            AgentSkill.Install(Read(all));
            AgentSkill.Remove(Read(all));
            Require(States() == "Missing Missing" && Directory.Exists(Path.Combine(home, ".claude", "skills")), "Linked skills folder");
            Directory.Delete(Path.Combine(home, ".claude", "skills")); // recursive deletion refuses junctions
            Console.WriteLine("Skill install, update, backup, link and uninstall checks passed.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckSkillPage(Panel host, string path)
    {
        var root = Directory.CreateTempSubdirectory("DeskTandem.SkillPage.");
        try
        {
            AgentStatus[] states = [new(SkillClient("Codex"), false, false, "Codex：未接入。"),
                new(SkillClient("Claude Code"), false, false, "Claude Code：未接入。"),
                new(SkillClient("Antigravity") with { Entries = null, Cli = null }, false, false, "Antigravity：未安装。")];
            using var form = new SettingsForm(path, checkAgents: _ => Task.FromResult(states),
                changeAgent: (_, _, _) => Task.CompletedTask,
                readSkill: clients => AgentSkill.Read(clients, root.FullName, null)) { TopLevel = false };
            string? question = null;
            bool answer = false;
            form.Confirm = (text, _) => { question = text; return answer; };
            host.Controls.Add(form);
            form.Visible = true;
            var controls = Controls(form).ToList();
            var text = controls.OfType<TextBox>().Single(t => t.AccessibleName == "Skill 状态");
            var install = controls.OfType<Button>().Single(b => b.AccessibleName == "安装 Skill");
            var remove = controls.OfType<Button>().Single(b => b.AccessibleName == "移除 Skill");
            Require(!install.Enabled && !remove.Enabled && text.Text == "正在检测。", "Skill detection pending");
            Application.DoEvents();
            Require(install.Enabled && !remove.Enabled && text.Text == "Codex：未安装。\r\nClaude Code：未安装。",
                "Skill state lists installed agents");
            Require(Shortcut(form, Keys.Alt | Keys.I) && question == null && !install.Enabled && remove.Enabled &&
                form.ActiveControl == remove && text.Text.StartsWith("已安装最新的 Skill。") &&
                text.Text.EndsWith("Codex：已是最新。\r\nClaude Code：已是最新。"), "One press installs for every agent");

            string file = Path.Combine(root.FullName, ".claude", "skills", "desktandem", "SKILL.md");
            File.WriteAllText(file, "mine");
            Require(Shortcut(form, Keys.Alt | Keys.T) && install.Enabled && install.AccessibleName == "更新 Skill" &&
                text.Text.Contains("Claude Code：已被修改"), "Recheck finds an edited skill");
            Require(Shortcut(form, Keys.Alt | Keys.I) && question!.Contains(file) && File.ReadAllText(file) == "mine",
                "Declined update keeps edits");
            answer = true;
            Require(Shortcut(form, Keys.Alt | Keys.I) && File.ReadAllText(file) == AgentSkill.Text && !install.Enabled &&
                install.AccessibleName == "安装 Skill", "Confirmed update");
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                Require(Shortcut(form, Keys.Alt | Keys.E) && text.Text.StartsWith("移除失败。") && remove.Enabled,
                    "A locked file is reported");
            answer = false;
            Require(Shortcut(form, Keys.Alt | Keys.E) && File.Exists(file), "Declined removal");
            answer = true;
            Require(Shortcut(form, Keys.Alt | Keys.E) && !File.Exists(file) && install.Enabled && !remove.Enabled &&
                form.ActiveControl == install && text.Text.StartsWith("已移除 Skill。"), "Confirmed removal");
            form.Size = form.MinimumSize;
            CheckLayout(form);
            Console.WriteLine("Skill page checks passed.");
        }
        finally { root.Delete(true); }
    }
}
