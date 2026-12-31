internal static class Uninstall
{
    internal static bool InProgress
    {
        get
        {
            if (!Mutex.TryOpenExisting(@"Local\DeskTandem.Uninstall.v1", out var installer)) return false;
            installer.Dispose();
            return true;
        }
    }

    internal static async Task<int> Run(bool purge)
    {
        if (!InProgress) return 1;
        if (Mutex.TryOpenExisting(ProductNames.InUse, out var active))
        {
            active.Dispose();
            return 1;
        }
        return await Clean(DeskSettings.DataDirectory, purge, async () =>
        {
            await AgentClients.UnregisterInstallation();
            AgentSkill.Uninstall(AgentClients.Read());
        }, SavedLogin.Forget);
    }

    internal static async Task<int> Clean(string root, bool purge, Func<Task> unregister, Action forget)
    {
        int stage = 1;
        try
        {
            // Never discard an interrupted task or a startup recovery journal.
            var data = new DirectoryInfo(root);
            var tasks = new DirectoryInfo(Path.Combine(root, "mcp-v1"));
            static void Check(FileSystemInfo item)
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            }
            if (data.Exists)
            {
                Check(data);
                if (data.EnumerateFileSystemInfos("startup-backup.json*").Any()) return 1;
            }
            var history = new List<FileInfo>();
            var folders = new List<DirectoryInfo>();
            if (tasks.Exists)
            {
                Check(tasks);
                foreach (var session in tasks.EnumerateDirectories().Where(d => d.Name.All(char.IsAsciiDigit)))
                {
                    Check(session);
                    folders.Add(session);
                    // Queued records left by a restart never had a desktop, so they are history as well.
                    foreach (var file in session.EnumerateFiles("*.json").Concat(session.EnumerateFiles("*.queued")))
                    {
                        if (file.Name.Equals("active.json", StringComparison.OrdinalIgnoreCase)) return 1;
                        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)) continue;
                        Check(file);
                        history.Add(file);
                    }
                }
            }
            stage = 2;
            await unregister();
            if (!purge) return 0;

            stage = 3;
            SessionLogs.Clean(root, purge: true);
            forget();
            if (!data.Exists) return 0;
            File.Delete(Path.Combine(root, "settings.json"));
            foreach (var file in history) file.Delete();
            foreach (var folder in folders.Append(tasks).Append(data))
                if (folder.Exists && !folder.EnumerateFileSystemInfos().Any()) folder.Delete();
            return 0;
        }
        catch (Exception) { return stage; }
    }
}
