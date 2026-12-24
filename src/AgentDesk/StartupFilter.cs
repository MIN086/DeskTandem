using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal sealed class StartupFilter : IDisposable
{
    private sealed record Backup(StartupItem Item, byte[] Original, string MarkerHash);
    private sealed record Trial(Guid Id, int Owner, long Started, int Parent, int Child, Backup[] Backups, string Helper);

    private readonly StartupItems items;
    private readonly FileStream exclusive;
    private Trial? trial;

    private StartupFilter(StartupItems items)
    {
        this.items = items;
        Directory.CreateDirectory(Path.GetDirectoryName(items.Journal)!);
        try
        {
            exclusive = new FileStream(items.Journal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex)
        {
            throw new IOException("自启动项正在使用或无法锁定，请勿同时操作。", ex);
        }
    }

    private static string Token(Guid id, StartupItem item) => StartupItem.Digest(
        Encoding.UTF8.GetBytes($"{id:N}/{item.Shortcut}/{item.Name}/{item.Hash}"));

    // Some programs rewrite their entry at every sign-in, so a choice follows the name and returns the current content.
    internal static StartupItem[] Check(StartupItems items, StartupItem[]? selected)
    {
        if (File.Exists(items.Journal))
            throw new IOException("自启动项正在使用或尚未恢复。测试结束后请打开设置中的自启动管理，恢复原始启动项。");
        if (selected is not { Length: > 0 }) return [];
        if (!File.Exists(items.Helper)) throw new FileNotFoundException($"缺少同目录下的 {ProductNames.SettingsFile}。");
        var available = items.List();
        var current = new List<StartupItem>();
        foreach (var item in selected)
        {
            if (available.FirstOrDefault(item.Same) is { } found) current.Add(found);
            else if (!items.Inactive(item))
                throw new InvalidDataException($"“{item.Label}”目前无法屏蔽，请在自启动管理中取消选择。");
        }
        return [.. current];
    }

    internal static StartupFilter? Begin(StartupItems items, StartupItem[]? selected)
    {
        if (selected is not { Length: > 0 })
        {
            Check(items, selected);
            return null;
        }
        var filter = new StartupFilter(items);
        try
        {
            selected = Check(items, selected);
            if (selected.Length == 0)
            {
                filter.Dispose();
                return null;
            }
            using var owner = Process.GetCurrentProcess();
            Guid id = Guid.NewGuid();
            var markers = selected.Select(item => items.Marker(item, Token(id, item))).ToArray();
            var backups = selected.Select((item, index) =>
            {
                if (items.Read(item) is not byte[] data || StartupItem.Digest(data) != item.Hash)
                    throw new IOException($"“{item.Label}”已变化，取消启动。");
                return new Backup(item, data, StartupItem.Digest(markers[index]));
            }).ToArray();
            var trial = new Trial(id, owner.Id, owner.StartTime.ToUniversalTime().Ticks, owner.SessionId, 0, backups, items.Helper);
            DeskSettings.WriteJson(items.Journal, trial);
            filter.trial = trial;
            for (int i = 0; i < selected.Length; i++)
                items.Replace(selected[i], selected[i].Hash, markers[i]);
            return filter;
        }
        catch
        {
            filter.Dispose();
            throw;
        }
    }

    internal void Confirm(int child)
    {
        if (trial == null || trial.Child != 0 || child <= 0 || child == trial.Parent)
            throw new InvalidOperationException("无法确认自启动过滤的目标会话。");
        trial = trial with { Child = child };
        DeskSettings.WriteJson(items.Journal, trial);
    }

    private static Trial Read(StartupItems items)
    {
        using var file = File.Open(items.Journal, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var data = JsonSerializer.Deserialize<Trial>(file);
        if (data?.Backups is not { Length: > 0 } || data.Backups.Any(b => b?.Item == null || !b.Item.Valid() ||
            b.Original == null || b.Item.Hash != StartupItem.Digest(b.Original)))
            throw new InvalidDataException("自启动项备份校验失败，未还原。");
        return data;
    }

    internal static bool Block(int current, int parent, int child) =>
        parent > 0 && child > 0 && current == child && current != parent;

    private static bool WaitForDecision(StartupItems items, Trial data, int current)
    {
        if (current == data.Parent) return false;
        try
        {
            using var owner = Process.GetProcessById(data.Owner);
            if (owner.SessionId != data.Parent || owner.StartTime.ToUniversalTime().Ticks != data.Started) return false;
            var timer = Stopwatch.StartNew();
            while (!owner.HasExited && timer.Elapsed < TimeSpan.FromSeconds(45))
            {
                var latest = Read(items);
                if (data.Id != latest.Id) return false;
                if (latest.Child != 0) return Block(current, data.Parent, latest.Child);
                owner.WaitForExit(100);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return false;
    }

    // Only a temporary entry that still matches this exact backup can request a normal launch.
    internal static ProcessStartInfo? ResolveLaunch(StartupItems items, string token, int current)
    {
        var data = Read(items);
        var backup = data.Backups.Single(b => Token(data.Id, b.Item) == token);
        if (items.Read(backup.Item) is not byte[] bytes || StartupItem.Digest(bytes) != backup.MarkerHash ||
            !items.IsMarker(backup.Item, token, bytes))
            throw new InvalidDataException("临时启动入口不匹配。");
        return WaitForDecision(items, data, current) ? null : items.OriginalStart(backup.Item, backup.Original);
    }

    internal static void Recover(StartupItems items)
    {
        using var filter = new StartupFilter(items);
        if (File.Exists(items.Journal)) filter.Restore(Read(items), manual: true);
    }

    public void Dispose()
    {
        try
        {
            var data = trial;
            trial = null;
            if (data != null) Restore(data, manual: false);
        }
        finally { exclusive.Dispose(); }
    }

    private void Restore(Trial data, bool manual)
    {
        items.RevokeWrite();
        var errors = new List<string>();
        foreach (var backup in data.Backups)
        {
            var item = backup.Item;
            try
            {
                byte[]? bytes = items.Read(item);
                string? hash = bytes == null ? null : StartupItem.Digest(bytes);
                if (hash == item.Hash) continue;
                if (bytes == null || hash != backup.MarkerHash || !items.IsMarker(item, Token(data.Id, item), bytes, data.Helper))
                {
                    if (manual && hash != backup.MarkerHash && items.RemovedOrReplaced(item, bytes)) continue;
                    throw new IOException("启动项已更改或移除，未覆盖。");
                }
                items.Replace(item, backup.MarkerHash, backup.Original);
                if (items.Read(item) is not byte[] restored || StartupItem.Digest(restored) != item.Hash)
                    throw new IOException("还原校验失败。");
            }
            catch (Exception ex) { errors.Add($"{item.Label} {ex.Message}"); }
        }
        if (errors.Count != 0)
            throw new IOException($"部分启动项未还原，已保留备份 {items.Journal}。\n" + string.Join("\n", errors));
        File.Delete(items.Journal);
    }
}
