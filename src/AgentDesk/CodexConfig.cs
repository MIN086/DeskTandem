using System.Text;
using System.Text.RegularExpressions;

// ChatGPT, MyCodex and other Codex hosts ship their own codex.exe outside PATH but read the same config.toml.
// Without a command line, this adds or removes one [mcp_servers.<name>] table and leaves every other byte alone.
internal static class CodexConfig
{
    private const string Key = @"(?:[A-Za-z0-9_-]+|'[^'\r\n]*'|""(?:[^""\\\r\n]|\\.)*"")";
    // Leftmost match wins, so a # inside a string or a quote inside a comment is read as TOML reads it.
    private const string Token = @"#[^\r\n]*|""""""(?:[^\\]|\\[\s\S])*?""""""|'''[\s\S]*?'''|""(?:[^""\\\r\n]|\\.)*""|'[^'\r\n]*'";

    internal static void Write(string path, AgentEntry entry, bool add)
    {
        bool exists = File.Exists(path);
        if (exists) path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        byte[] before = exists ? File.ReadAllBytes(path) : [];
        string text = Edit(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(before), entry, add);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            if (!exists) File.Move(temp, path);
            else if (!File.ReadAllBytes(path).SequenceEqual(before)) throw new IOException("Codex 配置刚被其他程序修改，请重试。");
            else File.Replace(temp, path, $"{path}.{DateTime.Now:yyyyMMddHHmmssfff}.bak");
        }
        finally { File.Delete(temp); }
    }

    internal static string Edit(string text, AgentEntry entry, bool add)
    {
        var names = AgentClients.ParseCodex(text).Select(e => e.Name);
        string result = add ? Add(text, entry) : Remove(text, entry.Name);
        names = add ? names.Append(entry.Name) : names.Where(n => n != entry.Name);
        if (!AgentClients.ParseCodex(result).Select(e => e.Name).SequenceEqual(names)) throw Unsupported();
        return result;
    }

    private static InvalidOperationException Unsupported() =>
        new("Codex 配置里的 MCP 写法无法安全修改，文件没有改动。请在使用 Codex 的程序里手动添加或移除。");

    private static string Add(string text, AgentEntry entry)
    {
        // A second definition, or a table added to an inline one, would stop Codex from starting.
        string masked = Mask(text), server = "mcp_servers", name = Regex.Escape(entry.Name);
        if (masked.Contains("\"\"\"") || masked.Contains("'''") || Regex.IsMatch(masked, $"""
            ^\uFEFF?[ \t]*(?:\[\s*["']{server}["']|["']?{server}["']?\s*=|(?:["']?{server}["']?\s*\.\s*)?["']?{name}["']?\s*[.=])
            """, RegexOptions.Multiline | RegexOptions.IgnoreCase)) throw Unsupported();
        string line = text.Contains("\r\n") ? "\r\n" : "\n";
        string gap = text.Length == 0 ? "" : text.EndsWith('\n') ? line : line + line;
        string key = Regex.IsMatch(entry.Name, "^[A-Za-z0-9_-]+$") ? entry.Name : Quote(entry.Name);
        return text + gap + $"[{server}.{key}]{line}command = {Quote(entry.Command)}{line}" +
            $"args = [{string.Join(", ", entry.Args.Select(Quote))}]{line}";
    }

    // Also drops sub-tables such as tools and env, as `codex mcp remove` does. Comments after the table stay.
    private static string Remove(string text, string name)
    {
        var kept = new StringBuilder();
        var pending = new StringBuilder();
        bool inside = false;
        int start = 0;
        foreach (string masked in Mask(text).Split('\n'))
        {
            string line = text.Substring(start, Math.Min(masked.Length + 1, text.Length - start));
            start += line.Length;
            var ours = Regex.Match(masked, $@"^\uFEFF?\s*\[\s*mcp_servers\s*\.\s*({Key})\s*(?:\..*)?\]\s*$");
            if (ours.Success && AgentClients.Unquote(ours.Groups[1].Value) == name)
            {
                string before = Regex.Replace(kept.Append(pending).ToString(), @"(?:(?<=\n)|\A)(?:[ \t]*\r?\n)+\z", "");
                kept.Clear().Append(before);
                pending.Clear();
                inside = true;
            }
            else if (inside && !Regex.IsMatch(masked, $@"^\s*\[\[?\s*{Key}(?:\s*\.\s*{Key})*\s*\]\]?\s*$"))
            {
                bool comment = masked.Trim().Length == 0 && (line.Trim().Length == 0 || line.TrimStart().StartsWith('#'));
                if (comment) pending.Append(line);
                else pending.Clear();
            }
            else
            {
                kept.Append(pending).Append(line);
                pending.Clear();
                inside = false;
            }
        }
        return kept.Append(pending).ToString();
    }

    // Blanks comments and multi-line strings at the same length, so text inside them is never taken for a table.
    private static string Mask(string text) => Regex.Replace(text, Token, match =>
        match.Value[0] == '#' || match.Value.StartsWith("\"\"\"") || match.Value.StartsWith("'''")
            ? Regex.Replace(match.Value, @"[^\r\n]", " ") : match.Value);

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
