using AgentDesk.Settings;
using Microsoft.Win32;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    // The launch path reads and writes the Run key through a helper started outside any app container.
    private static void CheckStartupHelper()
    {
        string id = Guid.NewGuid().ToString("N");
        string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "startup helper " + id)).FullName;
        string keyName = @"Software\DeskTandem-Test-" + id;
        string reply = Path.Combine(root, "reply.json");
        JsonElement Ask(object request)
        {
            StartupItems.Serve(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request)), reply);
            return JsonDocument.Parse(File.ReadAllBytes(reply)).RootElement.Clone();
        }
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(keyName))
            {
                key.SetValue("Sample", "old");
                using var approved = key.CreateSubKey("Run");
                approved.SetValue("Sample", new byte[] { 3, 0, 0, 0 });
            }
            var state = Ask(new { RunKey = keyName, Approvals = keyName }).GetProperty("State");
            Require(state.GetProperty("Values").GetProperty("Sample").GetString() == "old" &&
                state.GetProperty("Approved").GetProperty(@"Run\Sample").GetBytesFromBase64().SequenceEqual(new byte[] { 3, 0, 0, 0 }),
                "Helper reads Run values and approval flags");
            string Hash(string text) => StartupItem.Digest(Encoding.Unicode.GetBytes(text));
            var owner = new StartupItems(keyName, root, root, "", keyName);
            var delayed = new { RunKey = keyName, Approvals = keyName, Name = "Sample", Expected = Hash("old"), Value = "late" };
            File.WriteAllText(owner.WritePermit, "different.startup.json");
            Require(!Ask(delayed).GetProperty("Written").GetBoolean(), "A different write has a fresh permit");
            owner.RevokeWrite();
            Require(!Ask(delayed).GetProperty("Written").GetBoolean(), "Late helper has no permission after rollback");
            File.WriteAllText(owner.WritePermit, Path.GetFileName(reply));
            Require(!Ask(new { RunKey = keyName, Approvals = keyName, Name = "Sample", Expected = Hash("other"), Value = "new" })
                .GetProperty("Written").GetBoolean(), "Helper refuses a changed value");
            Require(Ask(new { RunKey = keyName, Approvals = keyName, Name = "Sample", Expected = Hash("old"), Value = "new" })
                .GetProperty("Written").GetBoolean(), "Helper replaces the expected value");
            owner.RevokeWrite();
            using (var key = Registry.CurrentUser.OpenSubKey(keyName)!)
                Require((string?)key.GetValue("Sample") == "new", "Helper wrote the value");
            Require(Ask(new { RunKey = keyName }).GetProperty("Error").GetString() != null, "Helper reports a bad request");

            // A key nobody created looks the same inside and outside a container, so this round trip runs anywhere.
            string missing = keyName + "-missing";
            var outside = new StartupItems(missing, root, root, "", missing, outside: true);
            var ghost = new StartupItem("Sample", false, Hash("old"));
            Require(outside.List().Length == 0 && outside.Read(ghost) == null, "WMI helper reads an absent Run key");
            try
            {
                outside.Replace(ghost, ghost.Hash, Encoding.Unicode.GetBytes("new"));
                Require(false, "WMI helper must refuse a missing value");
            }
            catch (IOException) { }
            Require(Directory.GetFiles(root).Length == 1, "Helper replies are removed");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyName, false);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckStartup(Panel host, string path)
    {
        string id = Guid.NewGuid().ToString("N");
        string root = Path.Combine(AppContext.BaseDirectory, "startup checks " + id);
        string folder = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
        string linkFile = Path.Combine(folder, "测试 & 工具 \U0001F4BB.lnk");
        string exe = Path.Combine(root, "sample \U0001F4BB.exe");
        string command = $"\"{exe}\" -autorun";
        string keyName = @"Software\DeskTandem-Test-" + id;
        string helper = Path.Combine(AppContext.BaseDirectory, "DeskTandem.Settings.exe");
        Require(StartupItems.User.Helper == helper, "Startup filter launches the current settings executable");
        var items = new StartupItems(keyName, folder, root, helper, keyName);
        try
        {
            // This key is unrelated to Windows Run. The sample cannot execute and neither launch is started.
            using var key = Registry.CurrentUser.CreateSubKey(keyName);
            File.WriteAllBytes(exe, []);
            key.SetValue("Sample", command);
            key.SetValue("Unsupported", "script.cmd");
            key.SetValue("WrongType", command, RegistryValueKind.ExpandString);
            key.SetValue("Disabled", command);
            using (var approved = key.CreateSubKey("Run"))
                approved.SetValue("Disabled", new byte[] { 3, 0, 0, 0 });
            StartupShortcut.Write(linkFile, exe, "--测试", root);
            byte[] original = File.ReadAllBytes(linkFile);
            var available = items.List();
            Require(available.Length == 2 && Task.Run(items.List).GetAwaiter().GetResult().SequenceEqual(available),
                "GUI and CLI detect the same supported items");
            var run = available.Single(i => !i.Shortcut);
            var shortcut = available.Single(i => i.Shortcut);
            void Originals()
            {
                Require((string?)key.GetValue(run.Name) == command && key.GetValueKind(run.Name) == RegistryValueKind.String &&
                    File.ReadAllBytes(linkFile).SequenceEqual(original) && (string?)key.GetValue("Unsupported") == "script.cmd" &&
                    !File.Exists(items.Journal), "Original startup entries and backup cleanup");
            }

            StartupForm Open(StartupItem[]? selection)
            {
                var form = new StartupForm(items, selection) { TopLevel = false };
                host.Controls.Add(form);
                form.Visible = true;
                return form;
            }
            var settings = new DeskSettings { Audio = true };
            settings.Save(path);
            using (var picker = Open(null))
            {
                var list = Controls(picker).OfType<ListView>().Single();
                Require(list.CheckBoxes && list.TabStop && list.AccessibleName == "禁止自启动的程序" && list.Items.Count == 2 &&
                    list.CheckedItems.Count == 0 && !Controls(picker).OfType<CheckBox>().Any() &&
                    picker.ActiveControl == list && list.FocusedItem == list.Items[0] &&
                    Controls(picker).OfType<Label>().Any(l => Control.IsMnemonic('L', l.Text)), "Startup list defaults and initial focus");
                var accept = (Control)picker.AcceptButton!;
                Require(picker.SelectNextControl(list, true, true, true, false) && picker.ActiveControl == accept &&
                    picker.SelectNextControl(accept, false, true, true, false) && picker.ActiveControl == list,
                    "One tab stop for every startup entry");
                CheckListSpace(list);
                picker.Size = picker.MinimumSize;
                CheckLayout(picker);
                picker.Scale(new SizeF(1.5f, 1.5f));
                CheckLayout(picker);
                ((Button)picker.CancelButton!).PerformClick();
                Require(picker.DialogResult == DialogResult.Cancel && picker.Selection == null, "Discard startup changes");
            }
            var changed = shortcut with { Hash = new string('A', 64) };
            var gone = new StartupItem("Gone", false, new string('B', 64));
            using (var picker = Open([run, changed, gone]))
            {
                var list = Controls(picker).OfType<ListView>().Single();
                var rows = list.Items.Cast<ListViewItem>().ToDictionary(r => (StartupItem)r.Tag!);
                Require(rows.Count == 3 && rows[run].Checked && rows[shortcut].Checked &&
                    rows[shortcut].Text == shortcut.Label && rows[gone].Checked &&
                    rows[gone].Text.EndsWith("（已失效，请取消）") && list.FocusedItem == rows[gone],
                    "A rewritten entry stays selected");
                rows[gone].Checked = false;
                ((Button)picker.AcceptButton!).PerformClick();
                Require(picker.DialogResult == DialogResult.OK && picker.Selection!.SequenceEqual(available),
                    "Saving keeps the current version of a rewritten entry");
            }
            using (var picker = Open(null))
            {
                foreach (ListViewItem row in Controls(picker).OfType<ListView>().Single().Items) row.Checked = true;
                ((Button)picker.AcceptButton!).PerformClick();
                Require(picker.DialogResult == DialogResult.OK && picker.Selection!.SequenceEqual(available) &&
                    DeskSettings.Load(path) == settings, "Confirm only stages choices");
                settings = settings with { BlockStartup = picker.Selection };
            }
            settings.Save(path);
            using (var main = new SettingsForm(path) { TopLevel = false })
            {
                host.Controls.Add(main);
                main.Visible = true;
                Require(Controls(main).OfType<Button>().Any(b => b.AccessibleName!.Contains("2 项")), "Selection count");
            }
            var saved = DeskSettings.Load(path).Resolve((1920, 1080, 100));
            Require(saved.Audio && saved.BlockStartup!.SequenceEqual(available) && !File.ReadAllText(path).Contains("autorun"),
                "Selections survive GUI and CLI without storing command lines");
            ExpectInvalid(() => (saved with { BlockStartup = [shortcut with { Name = @"..\other.lnk" }] }).Save(path));
            ExpectInvalid(() => (saved with { BlockStartup = [run, run] }).Save(path));
            StartupFilter.Check(items, saved.BlockStartup);
            Require(StartupFilter.Begin(items, null) == null, "No opt-in");
            Originals();
            using var process = Process.GetCurrentProcess();
            int parent = process.SessionId, child = parent + 1;
            Require(!StartupFilter.Block(parent, parent, parent) && !StartupFilter.Block(child, parent, 0) &&
                !StartupFilter.Block(0, parent, 0) && !StartupFilter.Block(child + 1, parent, child), "Only verified child");
            using (var filter = StartupFilter.Begin(items, [run])!)
            {
                Require(File.ReadAllBytes(linkFile).SequenceEqual(original), "Unselected shortcut untouched");
                ExpectIo(() => StartupFilter.Recover(items));
                ExpectIo(() => StartupFilter.Begin(items, [run]));
            }
            Originals();
            using (File.Open(linkFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                ExpectIo(() => StartupFilter.Begin(items, [run, shortcut]));
            Originals();
            string placeholder;
            byte[] linkMarker, journal;
            using (var filter = StartupFilter.Begin(items, saved.BlockStartup)!)
            {
                placeholder = (string)key.GetValue(run.Name)!;
                linkMarker = File.ReadAllBytes(linkFile);
                string runToken = placeholder.Split(' ')[^1];
                string linkToken = StartupShortcut.Read(linkFile).Arguments.Split(' ')[^1];
                var before = StartupFilter.ResolveLaunch(items, runToken, parent);
                Require(before?.FileName == exe && before.Arguments == "-autorun", "Main session passes through");
                filter.Confirm(child);
                foreach (var token in new[] { runToken, linkToken })
                    Require(StartupFilter.ResolveLaunch(items, token, child) == null, "Skip before starting program");
                var other = StartupFilter.ResolveLaunch(items, linkToken, child + 1);
                Require(other?.FileName == exe && other.WorkingDirectory == root && other.Arguments == "--测试",
                    "Other session preserves Unicode shortcut paths and arguments");
                journal = File.ReadAllBytes(items.Journal);
            }
            Originals();

            key.SetValue(run.Name, placeholder);
            File.WriteAllBytes(linkFile, linkMarker);
            File.WriteAllBytes(items.Journal, journal);
            var moved = new StartupItems(keyName, folder, root, Path.Combine(root, "new", "DeskTandem.Settings.exe"), keyName);
            using (File.Open(items.WritePermit, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ExpectIo(() => StartupFilter.Recover(moved));
                Require(File.Exists(items.Journal), "Keep backup while a helper still holds write permission");
            }
            StartupFilter.Recover(moved);
            Originals();
            var conflict = StartupFilter.Begin(items, available)!;
            key.SetValue(run.Name, command + " -changed");
            Task.Run(() => CheckSession(conflict)).GetAwaiter().GetResult();
            Require(File.ReadAllBytes(linkFile).SequenceEqual(original) && (string?)key.GetValue(run.Name) == command + " -changed" &&
                File.Exists(items.Journal), "Independent rollback and conflict protection");
            StartupFilter.Recover(items);
            conflict.Dispose();
            Require((string?)key.GetValue(run.Name) == command + " -changed" && !File.Exists(items.Journal),
                "Manual recovery keeps external changes");
            key.DeleteValue(run.Name);
            File.WriteAllBytes(items.Journal, journal);
            StartupFilter.Recover(items);
            Require(key.GetValue(run.Name) == null && !File.Exists(items.Journal), "Recovery respects removal");
            // Recreate an interrupted run in the isolated fixture.
            key.SetValue(run.Name, placeholder);
            File.WriteAllBytes(linkFile, linkMarker);
            File.WriteAllBytes(items.Journal, journal);
            using (var picker = Open(available))
            {
                var recover = Controls(picker).OfType<Button>().Single(b => b.AccessibleName == "立即恢复原始启动项");
                recover.PerformClick();
                Require(picker.DialogResult == DialogResult.Retry, "Manual recovery reloads choices");
            }
            Originals();
            // Programs rewrite their own entries, some at every sign-in. The saved choice must still work.
            key.SetValue(run.Name, command + " -changed");
            StartupShortcut.Write(linkFile, exe, "--rewritten", root);
            byte[] rewritten = File.ReadAllBytes(linkFile);
            Require(!rewritten.SequenceEqual(original), "Rewritten shortcut differs from the saved choice");
            using (var filter = StartupFilter.Begin(items, available)!)
            {
                filter.Confirm(child);
                foreach (string text in new[] { (string)key.GetValue(run.Name)!, StartupShortcut.Read(linkFile).Arguments })
                    Require(StartupFilter.ResolveLaunch(items, text.Split(' ')[^1], child) == null, "Rewritten entries are still skipped");
            }
            Require((string?)key.GetValue(run.Name) == command + " -changed" && !File.Exists(items.Journal) &&
                File.ReadAllBytes(linkFile).SequenceEqual(rewritten), "Rewritten entries are restored as they were");
            using (var approved = key.CreateSubKey("Run"))
            {
                approved.SetValue(run.Name, new byte[] { 3, 0, 0, 0 });
                Require(StartupFilter.Begin(items, [run]) == null, "An entry turned off in Windows needs no blocking");
                approved.DeleteValue(run.Name);
            }
            key.SetValue(run.Name, "script.cmd");
            ExpectInvalid(() => StartupFilter.Begin(items, available));
            Require((string?)key.GetValue(run.Name) == "script.cmd" && !File.Exists(items.Journal) &&
                File.ReadAllBytes(linkFile).SequenceEqual(rewritten), "Reject an entry that cannot be blocked before edits");
            key.DeleteValue(run.Name);
            File.Delete(linkFile);
            Require(StartupFilter.Begin(items, available) == null && StartupFilter.Check(items, available).Length == 0 &&
                !File.Exists(items.Journal), "Removed entries need no blocking");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKey(keyName + @"\Run", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKey(keyName, throwOnMissingSubKey: false);
            foreach (string file in new[] { linkFile, exe, items.Journal }) File.Delete(file);
            Directory.Delete(folder);
            Directory.Delete(root);
        }
    }

    private static void ExpectIo(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Expected startup protection");
    }
}
