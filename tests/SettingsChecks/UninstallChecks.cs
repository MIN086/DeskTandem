internal static partial class Program
{
    private static void CheckUninstall()
    {
        var root = Directory.CreateTempSubdirectory("DeskTandem.Uninstall.");
        try
        {
            var logs = root.CreateSubdirectory(Path.Combine("logs", "ad-0123456789ab"));
            string log = Path.Combine(logs.FullName, "anode.log");
            var session = root.CreateSubdirectory(Path.Combine("mcp-v1", "1"));
            string settings = Path.Combine(root.FullName, "settings.json");
            string history = Path.Combine(session.FullName, $"{Guid.NewGuid():N}.json");
            string queued = Path.ChangeExtension(history, ".queued");
            string unknown = Path.Combine(session.FullName, "mine.json");
            foreach (var file in new[] { settings, history, queued, unknown, log }) File.WriteAllText(file, "{}");
            int removed = 0, forgotten = 0;
            int Clean(bool purge = true, bool fail = false) => Uninstall.Clean(root.FullName, purge, () =>
            {
                if (fail) throw new IOException();
                removed++;
                return Task.CompletedTask;
            }, () => forgotten++).GetAwaiter().GetResult();

            foreach (var guard in new[] { Path.Combine(root.FullName, "startup-backup.json"), Path.Combine(session.FullName, "active.json") })
            {
                File.WriteAllText(guard, "{}");
                Require(Clean() == 1 && File.Exists(guard) && File.Exists(log) && removed == 0, "Pending recovery prevents removal");
                File.Delete(guard);
            }
            Require(Clean(fail: true) == 2 && Clean(false) == 0 && forgotten == 0 && removed == 1 &&
                File.Exists(settings) && File.Exists(history) && File.Exists(log),
                "Keep login, logs and data by default and on unregister failure");
            using (File.OpenRead(log))
                Require(Clean() == 3 && forgotten == 0 && File.Exists(settings) && File.Exists(history),
                    "An in-use log prevents a successful purge");
            Require(Clean() == 0 && forgotten == 1 && !File.Exists(settings) && !File.Exists(history) && !File.Exists(queued) &&
                File.Exists(unknown) && !Directory.Exists(Path.Combine(root.FullName, "logs")),
                "Opt-in uninstall deletes only known data including recent logs");
            CheckSessionLogs(root);
            Console.WriteLine("Uninstall checks passed.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckSessionLogs(DirectoryInfo root)
    {
        var now = DateTime.UtcNow;
        string Write(string channel, DateTime time)
        {
            var folder = root.CreateSubdirectory(Path.Combine("logs", channel));
            string path = Path.Combine(folder.FullName, "anode.log");
            File.WriteAllText(path, "log");
            File.SetLastWriteTimeUtc(path, time);
            return path;
        }

        const string recent = "ad-0123456789ab", active = "ad-000000000002";
        var cutoff = now.AddDays(-7);
        string keep = Write(recent, cutoff.AddMinutes(1));
        Require(keep == Path.Combine(SessionLogs.DirectoryFor(root.FullName, recent), "anode.log"), "Per-channel log path");
        ExpectInvalid(() => SessionLogs.DirectoryFor(root.FullName, @"..\other"));
        string old = Write("ad-000000000001", cutoff.AddMinutes(-1));
        string live = Write(active, cutoff.AddDays(-1));
        string busy = Write("ad-000000000003", cutoff.AddDays(-1));
        string unknown = Write("ad-not-a-channel", cutoff.AddDays(-1));
        string other = Path.Combine(Path.GetDirectoryName(old)!, "mine.txt");
        File.WriteAllText(other, "keep");
        using (new Mutex(false, @"Local\Anode.Daemon." + active))
        using (File.OpenRead(busy))
            SessionLogs.Clean(root.FullName);
        Require(File.Exists(keep) && !File.Exists(old) && File.Exists(live) && File.Exists(busy) &&
            File.Exists(unknown) && File.Exists(other), "Only expired, unused logs in owned channels are removed");
        SessionLogs.Clean(root.FullName, purge: true);
        Require(!File.Exists(keep) && !Directory.Exists(Path.GetDirectoryName(live)) && !File.Exists(busy) &&
            File.Exists(unknown) && File.Exists(other), "Explicit log cleanup preserves unrelated files");
    }
}
