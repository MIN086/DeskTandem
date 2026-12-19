internal static partial class Program
{
    private static void CheckUninstall()
    {
        var root = Directory.CreateTempSubdirectory("DeskTandem.Uninstall.");
        try
        {
            var session = root.CreateSubdirectory(Path.Combine("mcp-v1", "1"));
            string settings = Path.Combine(root.FullName, "settings.json");
            string history = Path.Combine(session.FullName, $"{Guid.NewGuid():N}.json");
            string unknown = Path.Combine(session.FullName, "mine.json");
            foreach (var file in new[] { settings, history, unknown }) File.WriteAllText(file, "{}");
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
                Require(Clean() == 1 && File.Exists(guard) && removed == 0, "Pending recovery prevents removal");
                File.Delete(guard);
            }
            Require(Clean(fail: true) == 2 && Clean(false) == 0 && forgotten == 0 && removed == 1 &&
                File.Exists(settings) && File.Exists(history), "Keep login and data by default and on unregister failure");
            Require(Clean() == 0 && forgotten == 1 && !File.Exists(settings) && !File.Exists(history) &&
                File.Exists(unknown), "Opt-in uninstall deletes only known data");
            Console.WriteLine("Uninstall checks passed.");
        }
        finally { root.Delete(true); }
    }
}
