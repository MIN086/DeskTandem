using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed record StartupItem(string Name, bool Shortcut, string Hash)
{
    internal bool Valid() => ValidName() && Hash is { Length: 64 } && Hash.All(char.IsAsciiHexDigitUpper);

    internal bool ValidName() => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 255 &&
        Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Name.TrimEnd(' ', '.') == Name &&
        (!Shortcut || Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase));

    internal string Label => Shortcut ? $"{Path.GetFileNameWithoutExtension(Name)}（启动文件夹）" :
        (Name == "Weixin" ? "微信（Weixin，注册表）" : $"{Name}（注册表）");

    internal static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}

// Run values by name and approval flags by "Run\name" or "StartupFolder\name".
internal sealed record RunState(Dictionary<string, string?> Values, Dictionary<string, byte[]> Approved);

internal sealed class StartupItems(string runKey, string folder, string work, string helper, string approvals,
    bool outside = false)
{
    private const string Current = @"Software\Microsoft\Windows\CurrentVersion\";
    private static StartupItems Create(bool outside) => new(Current + "Run",
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        DeskSettings.DataDirectory, Path.Combine(AppContext.BaseDirectory, ProductNames.SettingsFile),
        Current + @"Explorer\StartupApproved", outside);
    internal static readonly StartupItems User = Create(false);
    // Packaged clients (Claude, Codex from the Store) give even their unpackaged descendants a private copy of HKCU.
    // The child session's shell reads the real Run key, so the desktop launch reads and writes it from outside.
    internal static readonly StartupItems Logon = Create(true);

    private sealed record RunRequest(string RunKey, string Approvals, string? Name = null, string? Expected = null,
        string? Value = null);
    private sealed record RunReply(RunState? State = null, bool Written = false, string? Error = null);

    internal string Journal => Path.Combine(work, "startup-backup.json");
    internal string Helper => helper;

    // The writer holds this file exclusively from permission check through SetValue.
    // Deleting it either revokes a late request or fails while the backup is still needed.
    internal string WritePermit => Journal + ".write";

    internal void RevokeWrite()
    {
        try { File.Delete(WritePermit); }
        catch (IOException ex) { throw new IOException("启动项仍可能正在写入，已保留备份。请稍后再恢复。", ex); }
    }

    internal StartupItem[] List()
    {
        var items = new List<StartupItem>();
        var state = State();
        foreach (var name in state.Values.Keys) Add(name, false);
        if (Directory.Exists(folder))
            foreach (var file in Directory.EnumerateFiles(folder, "*.lnk")) Add(Path.GetFileName(file), true);
        return items.OrderBy(i => i.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();

        void Add(string name, bool shortcut)
        {
            try
            {
                var item = new StartupItem(name, shortcut, "");
                if (!item.ValidName() || !Enabled(item, state) || Read(item, state) is not byte[] bytes) return;
                // A direct launch cannot preserve the RunAsUser flag of a shell link.
                if (shortcut && (bytes.Length < 76 || (BitConverter.ToUInt32(bytes, 20) & 0x2000) != 0)) return;
                var start = shortcut ? ReadLink(Path.Combine(folder, name)) : ReadRun(bytes);
                if (Supported(start)) items.Add(item with { Hash = StartupItem.Digest(bytes) });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
            {
                // Leave unreadable entries alone. A saved choice must still pass the launch-time check.
            }
        }
    }

    // Only accept absent or known enabled values. Never change Windows' approval flags.
    private static bool Enabled(StartupItem item, RunState state) =>
        !state.Approved.TryGetValue((item.Shortcut ? @"StartupFolder\" : @"Run\") + item.Name, out var data) ||
        data.Length >= 4 && BitConverter.ToInt32(data) == 2;

    private RunState State()
    {
        if (!outside) return LocalState();
        var state = Remote(new(runKey, approvals)).State ?? throw new IOException("未能读取注册表启动项。");
        return new(new(state.Values, StringComparer.OrdinalIgnoreCase), new(state.Approved, StringComparer.OrdinalIgnoreCase));
    }

    private RunState LocalState()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using (var run = Registry.CurrentUser.OpenSubKey(runKey))
            foreach (var name in run?.GetValueNames() ?? [])
                values[name] = RunText(run!, name);
        var approved = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in new[] { "Run", "StartupFolder" })
        {
            using var key = Registry.CurrentUser.OpenSubKey(approvals + @"\" + kind);
            foreach (var name in key?.GetValueNames() ?? [])
                approved[kind + @"\" + name] = key!.GetValue(name) as byte[] ?? [];
        }
        return new(values, approved);
    }

    private static string? RunText(RegistryKey key, string name) => key.GetValueKind(name) == RegistryValueKind.String
        ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string : null;

    private bool WriteRun(string name, string expected, string value)
    {
        if (outside) return Remote(new(runKey, approvals, name, expected, value)).Written;
        using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true) ?? throw new IOException("无法打开启动项。");
        if (key.GetValue(name) == null || RunText(key, name) is not string text ||
            StartupItem.Digest(Encoding.Unicode.GetBytes(text)) != expected) return false;
        key.SetValue(name, value, RegistryValueKind.String);
        return true;
    }

    // The helper exchanges one request: no other state crosses, and it gains nothing the caller could not do itself.
    internal static int Serve(string payload, string reply)
    {
        RunReply result;
        try
        {
            var request = JsonSerializer.Deserialize<RunRequest>(Convert.FromBase64String(payload));
            if (request is not { RunKey.Length: > 0, Approvals.Length: > 0 } ||
                request.Name != null && (request.Expected == null || request.Value == null))
                throw new InvalidDataException("启动项请求无效。");
            var items = new StartupItems(request.RunKey, "", Path.GetDirectoryName(reply)!, "", request.Approvals);
            if (request.Name == null) result = new(items.LocalState());
            else
            {
                using var permit = File.Open(items.WritePermit, FileMode.Open, FileAccess.Read, FileShare.None);
                using var reader = new StreamReader(permit);
                if (reader.ReadToEnd() != Path.GetFileName(reply)) throw new IOException("启动项写入请求已撤回。");
                result = new(Written: items.WriteRun(request.Name, request.Expected!, request.Value!));
            }
        }
        catch (Exception ex) { result = new(Error: ex.Message); }
        File.WriteAllBytes(reply, JsonSerializer.SerializeToUtf8Bytes(result));
        return result.Error == null ? 0 : 1;
    }

    private RunReply Remote(RunRequest request)
    {
        Directory.CreateDirectory(work);
        string reply = Path.Combine(work, $"{Guid.NewGuid():N}.startup.json");
        string payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request));
        if (request.Name != null) File.WriteAllText(WritePermit, Path.GetFileName(reply));
        try
        {
            int id = Program.StartOutside($"\"{Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile)}\" startup-registry {payload} \"{reply}\"");
            try
            {
                using var process = Process.GetProcessById(id);
                if (!process.WaitForExit(20000)) throw new TimeoutException("读写注册表启动项超时。");
            }
            catch (ArgumentException) { } // Already finished.
            var result = File.Exists(reply) ? JsonSerializer.Deserialize<RunReply>(File.ReadAllBytes(reply)) : null;
            if (result == null || result.Error != null) throw new IOException("未能读写注册表启动项。" + result?.Error);
            return result;
        }
        finally
        {
            if (request.Name != null) RevokeWrite();
            File.Delete(reply);
        }
    }

    private bool Supported(ProcessStartInfo? start)
    {
        if (start == null || !Regex.IsMatch(start.Arguments, @"^([-/][\w-]+\s*)*$", RegexOptions.NonBacktracking))
            return false;
        string path = start.FileName;
        if (!Regex.IsMatch(path, @"^[A-Za-z]:\\[^:""]+\.exe$", RegexOptions.IgnoreCase) ||
            !Path.IsPathFullyQualified(path) || new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return false;
        path = Path.GetFullPath(path);
        return !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\",
                   StringComparison.OrdinalIgnoreCase) &&
            !path.Equals(helper, StringComparison.OrdinalIgnoreCase) && File.Exists(path);
    }

    private static ProcessStartInfo? ReadRun(byte[] bytes)
    {
        var match = Regex.Match(Encoding.Unicode.GetString(bytes),
            @"^\s*(?:""([^""]+)""|([^\s""]+))(?:\s+(.+))?\s*$", RegexOptions.NonBacktracking);
        if (!match.Success) return null;
        return new ProcessStartInfo(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value,
            match.Groups[3].Value.Trim());
    }

    private static dynamic Link(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try { return shell.CreateShortcut(path); }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    private static ProcessStartInfo ReadLink(string path)
    {
        dynamic link = Link(path);
        try
        {
            return new ProcessStartInfo((string)link.TargetPath, (string)link.Arguments)
            {
                WorkingDirectory = link.WorkingDirectory, WindowStyle = (int)link.WindowStyle switch
                {
                    3 => ProcessWindowStyle.Maximized, 7 => ProcessWindowStyle.Minimized, _ => ProcessWindowStyle.Normal
                }
            };
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    internal byte[]? Read(StartupItem item, RunState? state = null)
    {
        if (!item.ValidName()) throw new InvalidDataException("启动项名称无效。");
        if (!item.Shortcut)
            return (state ?? State()).Values.TryGetValue(item.Name, out var value) && value != null
                ? Encoding.Unicode.GetBytes(value) : null;
        if (!Path.IsPathFullyQualified(folder)) throw new IOException("当前用户的启动文件夹不可用。");
        var file = new FileInfo(Path.Combine(folder, item.Name));
        return file.Exists && file.Length <= 1024 * 1024 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? File.ReadAllBytes(file.FullName) : null;
    }

    internal void Replace(StartupItem item, string expected, byte[] data)
    {
        void Check()
        {
            if (Read(item) is not byte[] bytes || StartupItem.Digest(bytes) != expected)
                throw new IOException($"“{item.Label}”已变化，未覆盖。");
        }
        if (!item.Shortcut)
        {
            if (!WriteRun(item.Name, expected, Encoding.Unicode.GetString(data)))
                throw new IOException($"“{item.Label}”已变化，未覆盖。");
            return;
        }
        // Stage outside Startup, on the same volume, so a partially written link is never visible at logon.
        string temp = Path.Combine(Directory.GetParent(folder)!.FullName, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, data);
            Check();
            File.Replace(temp, Path.Combine(folder, item.Name), null);
        }
        finally { File.Delete(temp); }
    }

    internal byte[] Marker(StartupItem item, string token)
    {
        string args = "--startup " + token;
        if (!item.Shortcut)
        {
            string command = $"\"{helper}\" {args}";
            if (command.Length >= 260) throw new IOException("程序路径过长，无法临时处理注册表启动项。");
            return Encoding.Unicode.GetBytes(command);
        }
        string path = Path.Combine(work, $"{Guid.NewGuid():N}.lnk");
        try
        {
            dynamic link = Link(path);
            try
            {
                link.TargetPath = helper;
                link.Arguments = args;
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject(link); }
            return File.ReadAllBytes(path);
        }
        finally { File.Delete(path); }
    }

    internal bool IsMarker(StartupItem item, string token, byte[] current, string? originalHelper = null)
    {
        string target = originalHelper ?? helper;
        if (!item.Shortcut) return current.AsSpan().SequenceEqual(Encoding.Unicode.GetBytes($"\"{target}\" --startup {token}"));
        var link = ReadLink(Path.Combine(folder, item.Name));
        return link.FileName.Equals(target, StringComparison.OrdinalIgnoreCase) && link.Arguments == "--startup " + token;
    }

    internal bool RemovedOrReplaced(StartupItem item, byte[]? current)
    {
        if (current == null)
        {
            if (item.Shortcut)
            {
                try { File.GetAttributes(Path.Combine(folder, item.Name)); }
                catch (FileNotFoundException) { return true; }
                return false;
            }
            return !State().Values.ContainsKey(item.Name);
        }
        var start = item.Shortcut ? ReadLink(Path.Combine(folder, item.Name)) : ReadRun(current);
        return start != null && !start.FileName.Equals(helper, StringComparison.OrdinalIgnoreCase) &&
            !start.Arguments.Contains("--startup ", StringComparison.Ordinal);
    }

    internal ProcessStartInfo OriginalStart(StartupItem item, byte[] original)
    {
        string temp = Path.Combine(work, $"{Guid.NewGuid():N}.lnk");
        ProcessStartInfo? start;
        if (!item.Shortcut) start = ReadRun(original);
        else
        {
            try
            {
                File.WriteAllBytes(temp, original);
                start = ReadLink(temp);
            }
            finally { File.Delete(temp); }
        }
        if (!Supported(start)) throw new InvalidDataException("原启动项不再可用。");
        return start!;
    }
}
