internal static class SessionLogs
{
    private const string FileName = "anode.log";

    private static bool IsChannel(string name) => name.Length == 15 &&
        name.StartsWith("ad-", StringComparison.Ordinal) && name[3..].All(char.IsAsciiHexDigitLower);

    private static bool Linked(FileSystemInfo item) => item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static DirectoryInfo Logs(string dataDirectory)
    {
        if (!Path.IsPathFullyQualified(dataDirectory)) throw new IOException("无法确定运行日志目录。");
        var root = new DirectoryInfo(Path.Combine(dataDirectory, "logs"));
        if (Linked(root.Parent!) || Linked(root)) throw new IOException("运行日志目录不能是链接。");
        return root;
    }

    internal static string DirectoryFor(string dataDirectory, string channel)
    {
        if (!IsChannel(channel)) throw new InvalidDataException("桌面通道名称无效。");
        var folder = new DirectoryInfo(Path.Combine(Logs(dataDirectory).FullName, channel));
        if (Linked(folder) || Linked(new FileInfo(Path.Combine(folder.FullName, FileName))))
            throw new IOException("运行日志不能是链接。");
        return folder.FullName;
    }

    internal static void Clean(string dataDirectory, bool purge = false)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        try
        {
            var root = Logs(dataDirectory);
            if (!root.Exists) return;
            foreach (var folder in root.EnumerateDirectories("ad-*"))
            {
                if (!IsChannel(folder.Name) || Linked(folder)) continue;
                try
                {
                    var file = new FileInfo(Path.Combine(folder.FullName, FileName));
                    if (Linked(file) || !purge && (file.Exists ? file.LastWriteTimeUtc : folder.LastWriteTimeUtc) >= cutoff)
                        continue;
                    // Anode closes the log between writes. A live viewer can still own an old file.
                    if (Mutex.TryOpenExisting(@"Local\Anode.Daemon." + folder.Name, out var daemon))
                    {
                        daemon.Dispose();
                        if (purge) throw new IOException("桌面仍在使用运行日志。");
                        continue;
                    }
                    if (file.Exists) file.Delete();
                    if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
                }
                catch (Exception ex) when (!purge && ex is IOException or UnauthorizedAccessException)
                {
                    // Retry busy logs on the next launch. Explicit removal must report a failure.
                }
            }
            if (purge && !root.EnumerateFileSystemInfos().Any()) root.Delete();
        }
        catch (Exception ex) when (!purge && ex is IOException or UnauthorizedAccessException) { }
    }
}
