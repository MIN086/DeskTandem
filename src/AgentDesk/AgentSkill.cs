using System.Security.Cryptography;
using System.Text;

internal enum SkillState { Missing, Current, Outdated, Modified }

// Wanted is set when a client that reads this folder is on this computer.
internal sealed record SkillPlace(string Users, string File, bool Wanted, SkillState State);

// Installs the built-in SKILL.md for the agents that read it. Its last line carries a hash of the rest,
// so an older version can be told apart from one the user edited.
internal static class AgentSkill
{
    private const string Mark = "<!-- DeskTandem ";
    internal static readonly string Text = Sign(Source());

    private static string Source()
    {
        using var reader = new StreamReader(typeof(AgentSkill).Assembly.GetManifestResourceStream("SKILL.md")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    internal static string Sign(string body) =>
        $"{body}{Mark}{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16]} -->\n";

    internal static SkillPlace[] Read(IEnumerable<AgentClient> clients) => Read(clients,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"));

    // Codex and Antigravity share one folder; Claude Code reads only its own.
    internal static SkillPlace[] Read(IEnumerable<AgentClient> clients, string home, string? claude)
    {
        var present = clients.Where(c => c.Cli != null || c.Direct || c.Entries != null || c.Error != null).Select(c => c.Name).ToArray();
        SkillPlace Place(string root, params string[] users)
        {
            var found = users.Intersect(present).ToArray();
            string file = Path.Combine(root, "skills", "desktandem", "SKILL.md");
            return new(string.Join("、", found.Length > 0 ? found : users), file, found.Length > 0, Check(file));
        }
        return
        [
            Place(Path.Combine(home, ".agents"), AgentClients.Codex, AgentClients.Antigravity),
            Place(string.IsNullOrEmpty(claude) ? Path.Combine(home, ".claude") : claude, AgentClients.Claude)
        ];
    }

    private static SkillState Check(string file)
    {
        if (!File.Exists(file)) return SkillState.Missing;
        string text = File.ReadAllText(file).ReplaceLineEndings("\n");
        if (text == Text) return SkillState.Current;
        int mark = text.LastIndexOf(Mark, StringComparison.Ordinal);
        return mark >= 0 && text == Sign(text[..mark]) ? SkillState.Outdated : SkillState.Modified;
    }

    // Writes through a linked folder, so a place linked to an earlier one is already current.
    internal static void Install(IEnumerable<SkillPlace> places)
    {
        foreach (var place in places.Where(p => p.Wanted))
        {
            var state = Check(place.File);
            if (state == SkillState.Current) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(place.File)!);
            if (state == SkillState.Modified) File.Copy(place.File, Backup(place.File));
            string temp = place.File + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Text);
                File.Move(temp, place.File, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }

    internal static void Remove(IEnumerable<SkillPlace> places)
    {
        // Links go first, while their targets still exist. Only the link itself is removed.
        foreach (var place in places.Where(p => p.State != SkillState.Missing).OrderBy(p => Folder(p).LinkTarget == null))
        {
            var folder = Folder(place);
            if (folder.LinkTarget != null) { folder.Delete(); continue; }
            var state = Check(place.File);
            if (state == SkillState.Missing) continue;
            if (state == SkillState.Modified) File.Move(place.File, Backup(place.File));
            else File.Delete(place.File);
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        }
        static DirectoryInfo Folder(SkillPlace place) => new(Path.GetDirectoryName(place.File)!);
    }

    // Without the tools, a leftover skill would keep agents from running any window test.
    internal static void Uninstall(AgentClient[] clients) => Uninstall(clients, Read(clients));

    internal static void Uninstall(AgentClient[] clients, SkillPlace[] places)
    {
        // Another copy that is still registered keeps using the skill.
        if (clients.Any(c => c.Ours.Any(e => File.Exists(e.Command) &&
            !string.Equals(Path.GetFullPath(e.Command), AgentClients.Installed, StringComparison.OrdinalIgnoreCase)))) return;
        Remove(places.Where(p => p.State != SkillState.Modified));
    }

    private static string Backup(string file) => $"{file}.{DateTime.Now:yyyyMMddHHmmssfff}.bak";
}
