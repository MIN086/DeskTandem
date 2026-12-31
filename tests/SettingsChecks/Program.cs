using AgentDesk.Settings;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static partial class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        CheckUninstall();
        CheckSkill();
        string path = Path.Combine(AppContext.BaseDirectory, $"settings-{Guid.NewGuid():N}.json");
        try
        {
            Require(typeof(DeskSettings).Assembly.GetName().Name == "DeskTandem" &&
                typeof(SettingsForm).Assembly.GetName().Name == "DeskTandem.Settings" &&
                File.Exists(Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile)) &&
                File.Exists(Path.Combine(AppContext.BaseDirectory, ProductNames.SettingsFile)), "DeskTandem executables");
            string dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskTandem");
            Require(DeskSettings.FilePath == Path.Combine(dataDirectory, "settings.json") &&
                StartupItems.User.Journal == Path.Combine(dataDirectory, "startup-backup.json") &&
                StartupItems.Logon.Journal == StartupItems.User.Journal, "Settings and startup recovery share the DeskTandem directory");
            var defaults = DeskSettings.Load(path);
            Require(defaults.Window == ViewerMode.Hidden && defaults.KeepMinutes == 0, "Original window privacy defaults");
            Require(DeskSettings.ViewerPolicy("operate") == "locked" && DeskSettings.ViewerPolicy("resident") == "locked" &&
                DeskSettings.ViewerPolicy("login") == "watch", "Agent desktops lock input");
            File.WriteAllText(path, "{\"Audio\":true,\"Clipboard\":true,\"AllowControl\":true,\"ReuseDesktop\":true,\"StartResident\":true,\"IdleMinutes\":7}");
            Require(DeskSettings.Load(path) == defaults with { Audio = true, Clipboard = true }, "Legacy settings");
            var narrowed = (defaults with { Clipboard = true }).With(new DesktopOptions(1280, 720, 125, true, false));
            Require(narrowed == defaults with { Width = 1280, Height = 720, Scale = 125, Audio = true } &&
                narrowed.Display() == "1280x720@125+audio" && !defaults.With(new DesktopOptions(Clipboard: true)).Clipboard &&
                defaults.With(null) == defaults, "Task options narrow clipboard sharing only");
            File.Delete(path);
            var standard = defaults.Resolve((1920, 1080, 100));
            Require(standard.Width == 1920 && standard.Height == 1080 && standard.Scale == 100 &&
                !standard.Audio && !standard.Clipboard, "Default settings");
            Require(standard.DisplaySummary() == "1920 × 1080，缩放 100%。", "Display preview shows resolution and scale");
            Require(defaults.Resolve((1365, 768, 118)) == standard with { Width = 1364, Height = 768, Scale = 125 },
                "Odd width and nonstandard DPI");
            var hidden = standard.StartArguments();
            Require(hidden.Contains("--hidden") && hidden.Contains("--no-background-rendering") &&
                !hidden.Contains("--sign-in") && !hidden.Contains("--clipboard") && !hidden.Contains("--audio"),
                "Privacy defaults");

            // A child form inside an unshown panel can exercise real button and tab behavior off screen.
            using var host = new Panel { Size = new Size(800, 600) };
            _ = host.Handle;
            SettingsForm Open()
            {
                var form = new SettingsForm(path) { TopLevel = false };
                form.Confirm = (_, _) => throw new InvalidOperationException("Unexpected confirmation");
                host.Controls.Add(form);
                form.Visible = true;
                return form;
            }

            using (var form = Open())
            {
                Require(form.Text == "并肩桌面设置" && form.AccessibilityObject.Name == form.Text,
                    "Settings caption and accessible name match");
                var controls = Controls(form).ToList();
                var focusable = controls.Where(c => c is Button or NumericUpDown or ComboBox or CheckBox).ToArray();
                var tabs = controls.OfType<TabControl>().Single();
                Require(tabs.AccessibleName == "设置分类" && tabs.TabPages.Cast<TabPage>().Select(p => p.Text)
                    .SequenceEqual(["智能体", "桌面", "登录与启动"]), "Settings tab categories");
                string[] names = ["Codex", "Claude Code", "Antigravity", "重新检测", "修复", "安装 Skill", "移除 Skill", "复制配置",
                    "分辨率", "宽度", "高度", "缩放比例", "登录后的窗口",
                    "在主机播放后台声音", "与主机共享剪贴板", "任务结束后保留桌面", "恢复默认值", "重新登录", "子会话自启动管理，已禁止 0 项", "关闭"];
                Require(focusable.Select(c => c.AccessibleName).SequenceEqual(names), "Accessible names and tab order");
                Require(focusable.All(c => string.IsNullOrEmpty(c.AccessibleDescription)), "No extra settings descriptions");
                Require(focusable.All(c => c.TabStop) && controls.OfType<Label>().All(c => !c.TabStop), "Tab stops");
                Require(controls.OfType<GroupBox>().Select(g => g.AccessibleName)
                    .SequenceEqual(["使用说明（Skill）", "其他客户端", "显示", "窗口", "共享", "复用", "账户", "子会话自启动"]), "Named groups");
                Require(form.AcceptButton == null && form.CancelButton == focusable[^1], "Escape closes, Enter saves nothing");
                Require(focusable.Take(7).All(c => !c.Enabled) &&
                    controls.OfType<TextBox>().Take(3).All(t => t.Text == "未检测。" && t.ReadOnly && t.TabStop),
                    "Agent switches stay idle without detection");
                Require(!focusable[9].Enabled && !focusable[10].Enabled, "Disabled dimensions when following primary");
                Require(form.ActiveControl == tabs && tabs.SelectedIndex == 0, "Initial category focus");
                Require(Shortcut(form, Keys.Control | Keys.Tab) && tabs.SelectedIndex == 1 &&
                    Shortcut(form, Keys.Control | Keys.Shift | Keys.Tab) && tabs.SelectedIndex == 0,
                    "Switch tabs with Ctrl+Tab and Ctrl+Shift+Tab");
                Require(Shortcut(form, Keys.Control | Keys.Shift | Keys.Tab) && tabs.SelectedTab?.Text == "登录与启动" &&
                    Shortcut(form, Keys.Control | Keys.Tab) && tabs.SelectedIndex == 0, "Wrap through the last page");
                tabs.SelectedIndex = 1;
                Require(form.SelectNextControl(tabs, true, true, true, false) && form.ActiveControl == focusable[8], "Tab enters page");
                Require(form.SelectNextControl(focusable[8], true, true, true, false) && form.ActiveControl == focusable[11],
                    "Tab skips fixed dimensions");
                Require(controls.OfType<ComboBox>().Take(2).All(c => c.SelectedIndex == 0 && c.Text.StartsWith("跟随主屏")),
                    "Follow primary labels");
                foreach (char key in "XQGTPIEYRWHZVACUDLM")
                    Require(controls.Count(c => Control.IsMnemonic(key, c.Text)) == 1, $"Mnemonic {key}");
                Require(!File.Exists(path), "Opening and browsing do not save");
                var size = (ComboBox)focusable[8];
                size.SelectedIndex = 1;
                Require(DeskSettings.Load(path) == defaults with { Width = 1280, Height = 720 }, "Preset saved at once");
                size.SelectedIndex = size.Items.Count - 1;
                Require(focusable[9].Enabled && focusable[10].Enabled, "Custom dimensions");
                Require(form.SelectNextControl(size, true, true, true, false) && form.ActiveControl == focusable[9],
                    "Tab reaches custom width");
                ((NumericUpDown)focusable[9]).Value = 1780;
                ((NumericUpDown)focusable[10]).Value = 960;
                ((ComboBox)focusable[11]).SelectedItem = "150%";
                var preview = controls.OfType<Label>().Single(l => l.Text.StartsWith("1780 × 960"));
                ((NumericUpDown)focusable[9]).Value = 1779;
                Require(preview.Text.Contains("尚未保存") && DeskSettings.Load(path).Width == 1780, "Invalid width stays unsaved");
                ((NumericUpDown)focusable[9]).Value = 1780;
                Require(DeskSettings.Load(path) == defaults with { Width = 1780, Height = 960, Scale = 150 }, "Custom size saved");
                Require(form.SelectNextControl(focusable[11], true, true, true, false) && form.ActiveControl == focusable[12],
                    "Tab reaches first window option");
                var window = (ComboBox)focusable[12];
                Require(window.Text == "隐藏到托盘" && window.Items.Count == 3, "Window modes");
                window.SelectedIndex = 1;
                CheckSpace((CheckBox)focusable[13]);
                CheckSpace((CheckBox)focusable[14]);
                tabs.SelectedIndex = 2;
                Require(Shortcut(form, Keys.Alt | Keys.U) && tabs.SelectedIndex == 1 && form.ActiveControl == focusable[15],
                    "Keep time shortcut");
                var keep = (ComboBox)focusable[15];
                Require(keep.SelectedIndex == 0 && keep.Items.Count == 5, "No implicit keeping");
                Require(controls.OfType<Label>().All(l => l.LiveSetting == System.Windows.Forms.Automation.AutomationLiveSetting.Off),
                    "No live regions repeat what the screen reader reads");
                CheckQuietNumber((NumericUpDown)focusable[9]);
                keep.SelectedIndex = 3;
                Require(DeskSettings.Load(path).KeepMinutes == 30, "Keep time saves immediately without starting a desktop");
                form.Size = form.MinimumSize;
                CheckLayout(form);
                form.Scale(new SizeF(1.5f, 1.5f));
                CheckLayout(form);
                ((Button)form.CancelButton!).PerformClick();
            }
            var saved = DeskSettings.Load(path);
            Require(saved == new DeskSettings { Width = 1780, Height = 960, Scale = 150, Audio = true, Clipboard = true,
                Window = ViewerMode.Minimized, KeepMinutes = 30 }, "Changes saved at once");
            Require(!saved.StartArguments().Contains("--hidden"), "Taskbar mode starts visible");
            Require(!(saved with { Window = ViewerMode.Normal }).StartArguments().Contains("--hidden"),
                "Normal mode starts visible");
            var custom = saved.Resolve((2560, 1440, 100)).StartArguments();
            Require(custom.SequenceEqual(new[] { "up", "--no-background-rendering",
                "--width", "1780", "--height", "960", "--scale", "150", "--audio", "--clipboard" }),
                "Settings to Anode arguments");
            using (var form = Open())
            {
                var reset = Controls(form).OfType<Button>().Single(b => b.AccessibleName == "恢复默认值");
                Require(Controls(form).OfType<NumericUpDown>().Select(n => n.Value).SequenceEqual([1780m, 960m]), "Reload");
                string? question = null;
                form.Confirm = (text, _) => { question = text; return false; };
                Require(Shortcut(form, Keys.Alt | Keys.D) && question != null && DeskSettings.Load(path) == saved, "Declined reset keeps settings");
                form.Confirm = (_, _) => true;
                Require(Shortcut(form, Keys.Alt | Keys.D) && form.ActiveControl == reset && DeskSettings.Load(path) == defaults,
                    "Reset restores the page defaults");
            }
            defaults.Save(path);
            using (var form = Open())
            {
                var tabs = Controls(form).OfType<TabControl>().Single();
                tabs.SelectedIndex = 2;
                Require(Shortcut(form, Keys.Alt | Keys.A) && tabs.SelectedIndex == 1 &&
                    Controls(form).OfType<CheckBox>().Single(b => b.AccessibleName == "在主机播放后台声音").Checked,
                    "Audio mnemonic from another tab");
                Controls(form).OfType<ComboBox>().Single(c => c.AccessibleName == "登录后的窗口").SelectedIndex = 2;
                Require(DeskSettings.Load(path) == defaults with { Window = ViewerMode.Normal, Audio = true }, "Window mode saved");
            }
            defaults.Save(path);
            using (var form = Open())
                Controls(form).OfType<ComboBox>().First().SelectedItem = "1920 × 1080";
            var preset = DeskSettings.Load(path);
            Require(preset.Resolve((2560, 1440, 125)) == standard with { Scale = 125 }, "Preset and automatic scale");
            defaults.Save(path);
            foreach (var invalid in new[] { saved with { Width = 1779 }, saved with { Height = 0 }, saved with { Scale = 103 },
                saved with { Window = (ViewerMode)99 }, saved with { KeepMinutes = 7 }, saved with { KeepMinutes = -1 } })
                ExpectInvalid(() => invalid.Save(path));
            Require(DeskSettings.Load(path) == defaults, "Failed save preserves file");
            File.WriteAllText(path, "{broken");
            ExpectInvalid(() => DeskSettings.Load(path));
            Require(File.ReadAllText(path) == "{broken", "Invalid file preserved");
            CheckStartup(host, path);
            CheckStartupHelper();
            Task.Run(() => CheckMcp(Path.ChangeExtension(path, "mcp"))).GetAwaiter().GetResult();
            CheckResident();
            // WinForms uninstalls the synchronization context after the outermost message loop.
            // Keep a real loop alive for the entire async task-window check, without showing a form.
            using var context = new ApplicationContext();
            Exception? uiFailure = null;
            host.BeginInvoke(() =>
            {
                try
                {
                    Control.CheckForIllegalCrossThreadCalls = true;
                    CheckTasks(host, path);
                }
                catch (Exception ex) { uiFailure = ex; }
                finally { context.ExitThread(); }
            });
            Application.Run(context);
            if (uiFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(uiFailure).Throw();
            CheckAgents(host, path);
            CheckSkillPage(host, path);
            CheckLogin(host, path);
            CheckLoginWindow(host, false, false);
            CheckLoginWindow(host, true, false);
            CheckLoginWindow(host, false, true);
            Console.WriteLine("Login modes, protected input, initial focus, consent, layout and keyboard order passed.");
            Console.WriteLine("Native checkbox state, accessibility notifications and isolated startup checks passed.");
            Console.WriteLine("Settings UI, keyboard order, instant save, reset, CLI arguments and invalid input passed.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CheckLogin(Panel parent, string path)
    {
        static void Scenario(bool saved, bool force, bool unattended, int[] results, int expected, params string[] modes)
        {
            var calls = new List<string>();
            int result = SavedLogin.Run(force, unattended, saved, mode =>
            {
                calls.Add(mode);
                return Task.FromResult(results[calls.Count - 1]);
            }).GetAwaiter().GetResult();
            Require(result == expected && calls.SequenceEqual(modes), "Login attempts " + string.Join(",", modes));
        }
        const int required = SavedLogin.Required, cancelled = SavedLogin.Cancelled;
        Scenario(false, false, false, [0], 0, "auto");
        Scenario(false, false, true, [0], 0, "auto");
        Scenario(false, false, true, [required], required, "auto");
        Scenario(false, false, false, [required, 0], 0, "auto", "prompt");
        Scenario(false, false, false, [required, cancelled], cancelled, "auto", "prompt");
        Scenario(false, false, false, [1], 1, "auto");
        Scenario(true, false, true, [0], 0, "saved");
        Scenario(true, false, false, [1], 1, "saved");
        Scenario(true, false, false, [required, 0], 0, "saved", "auto");
        Scenario(true, false, false, [required, required, 0], 0, "saved", "auto", "prompt");
        Scenario(true, false, true, [required, required], required, "saved", "auto");
        Scenario(true, true, false, [cancelled], cancelled, "manual");
        Scenario(false, true, false, [required], required, "manual");

        using (var unavailable = new SettingsForm(path, relogin: () => Task.FromResult(false),
            hasLogin: () => throw new System.ComponentModel.Win32Exception(5)) { TopLevel = false })
        {
            parent.Controls.Add(unavailable);
            unavailable.Visible = true;
            var account = Controls(unavailable).OfType<TextBox>().Single(box => box.AccessibleName == "登录状态");
            Require(account.Text.Contains("无法读取") && Shortcut(unavailable, Keys.Alt | Keys.L) &&
                unavailable.ActiveControl is Button { Enabled: true, AccessibleName: "重新登录" } &&
                account.Text.Contains("无法读取"), "Account lookup failure leaves settings and relogin usable");
        }

        int attempts = 0;
        var pending = new TaskCompletionSource<bool>();
        using var form = new SettingsForm(path, relogin: () => { attempts++; return pending.Task; }) { TopLevel = false };
        form.Confirm = (_, _) => true;
        parent.Controls.Add(form);
        form.Visible = true;
        var controls = Controls(form).ToList();
        var tabs = controls.OfType<TabControl>().Single();
        var buttons = controls.OfType<Button>().ToDictionary(b => b.AccessibleName!);
        var login = buttons["重新登录"];
        for (int i = 0; i < tabs.TabCount; i++) tabs.SelectedIndex = i;
        buttons["恢复默认值"].PerformClick();
        Require(login.Enabled && attempts == 0, "Opening, browsing and resetting settings do not prompt");
        Require(controls.OfType<TextBox>().Single(t => t.AccessibleName == "登录状态").Text.Contains("登录"), "Account status");
        tabs.SelectedIndex = 0;
        Require(Shortcut(form, Keys.Alt | Keys.L) && tabs.SelectedTab?.Text == "登录与启动" && !login.Enabled, "Relogin from any tab");
        Require(Shortcut(form, Keys.Alt | Keys.L) && attempts == 1, "Only one login at a time");
        pending.SetResult(false);
        Application.DoEvents();
        Require(login.Enabled && form.ActiveControl == login, "Cancel returns focus to relogin");
    }

    private static void CheckResident()
    {
        var desktop = new ResidentStatus("ad-first", 3, 35, 22, "idle", 1, Display: "1280x720@100");
        var granted = desktop with { State = "operate", Accepted = true };
        Require(granted.Matches(desktop) && !ResidentDesktop.CanGrant(desktop, "operate"), "Only bound reservations");
        foreach (var other in new[] { desktop with { Display = desktop.Display + "+clipboard" },
            desktop with { Channel = "ad-other" }, desktop with { Viewer = 99 }, desktop with { Session = 8 } })
            Require(!granted.Matches(other) && !ResidentDesktop.CanGrant(other, desktop.Reservation),
                "Rejected changed desktop and clipboard options");
        Require(ResidentDesktop.CanGrant(desktop, desktop.Reservation) && !ResidentDesktop.CanGrant(desktop, "verify") &&
            ResidentDesktop.CanGrant(desktop, desktop.StopRequest) && !ResidentDesktop.CanGrant(desktop, "stop ad-first 99 22") &&
            !ResidentDesktop.CanGrant(desktop, "exec"), "Bounded commands and stale stop");
        foreach (string state in new[] { "operate", "busy", "starting", "unavailable", "stopping" })
        {
            Require(!ResidentDesktop.CanGrant(desktop with { State = state }, desktop.Reservation) &&
                !ResidentDesktop.CanGrant(desktop with { State = state }, desktop.StopRequest) &&
                !ResidentDesktop.Expired(1, TimeSpan.FromMinutes(5), state), "No takeover or expiry during " + state);
        }
        Require(!ResidentDesktop.Expired(0, TimeSpan.FromDays(7), "idle") &&
            !ResidentDesktop.Expired(1, TimeSpan.FromSeconds(59), "idle") &&
            ResidentDesktop.Expired(1, TimeSpan.FromMinutes(1), "idle"), "Idle deadline and disabled default");
        var sample = new { state = "ready", channel = "ad-first", parentSession = 1, session = 3, seat = new { session = 3, pid = 35 },
            agentReady = true, viewerVisible = false, viewOnly = true, agentDeskWindow = "hidden",
            pointerGuard = new { installed = true, forwarded = 0 } };
        var shown = sample with { viewerVisible = true, agentDeskWindow = "normal" };
        foreach (var item in new[] { sample, shown, shown with { agentDeskWindow = "minimized" } })
            Require(Guard.Check(JsonSerializer.SerializeToElement(item), "ad-first", 1, 3, residentHost: 35) == 3, "Read-only viewing");
        foreach (var item in new[] { shown with { viewOnly = false }, shown with { seat = new { session = 3, pid = 36 } },
            shown with { pointerGuard = new { installed = true, forwarded = 1 } }, shown with { agentDeskWindow = "hidden" } })
        {
            try { Guard.Check(JsonSerializer.SerializeToElement(item), "ad-first", 1, 3, residentHost: 35); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Unsafe resident attachment");
        }
        // A help request lets the user hold input; afterwards input is locked again and only their pointer moves are allowed.
        object Assisted(bool active, int counted, bool viewOnly, int forwarded) => new
        {
            state = "ready", channel = "ad-first", parentSession = 1, session = 3, seat = new { session = 3, pid = 35 },
            agentReady = true, viewerVisible = true, viewOnly, agentDeskWindow = "normal",
            pointerGuard = new { installed = true, forwarded }, agentDeskAssist = new { active, forwarded = counted }
        };
        foreach (var item in new[] { Assisted(true, 0, false, 4), Assisted(false, 4, true, 4) })
            Require(Guard.Check(JsonSerializer.SerializeToElement(item), "ad-first", 1, 3) == 3 &&
                Guard.Check(JsonSerializer.SerializeToElement(item), "ad-first", 1, 3, residentHost: 35) == 3, "Help request input");
        foreach (var item in new[] { Assisted(false, 4, false, 4), Assisted(false, 4, true, 5) })
        {
            try { Guard.Check(JsonSerializer.SerializeToElement(item), "ad-first", 1, 3); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Input stays unlocked after a help request");
        }
        JsonElement Handoff(string id, bool active, bool viewOnly) => JsonSerializer.SerializeToElement(new
        {
            agentDeskAssist = new { id, active }, viewOnly
        });
        Require(!Guard.InputReturned(Handoff("old", false, true), "new") &&
            !Guard.InputReturned(Handoff("new", true, true), "new") &&
            !Guard.InputReturned(Handoff("new", false, false), "new") &&
            Guard.InputReturned(Handoff("new", false, true), "new"), "Only this assistance can acknowledge release");
        Console.WriteLine("Resident reservation, login identity, read-only viewing and idle expiry passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool Shortcut(Form form, Keys keys)
    {
        var method = form.GetType().GetMethod("ProcessCmdKey",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        bool handled = (bool)method.Invoke(form, [new Message(), keys])!;
        if (form is TaskForm tasks) WaitForRefresh(tasks);
        return handled;
    }

    private delegate void EventCallback(nint hook, uint type, nint window, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module,
        EventCallback callback, int process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    private static void CheckSpace(CheckBox box)
    {
        box.Select();
        var form = box.FindForm()!;
        Require(form.ActiveControl == box, "Focus the checkbox");
        var window = box.Handle;
        var accessible = box.AccessibilityObject;
        Require(accessible.Role == AccessibleRole.CheckButton && accessible.Name == box.AccessibleName, "Checkbox semantics");
        int events = 0;
        EventCallback callback = (_, _, hwnd, obj, child, _, _) =>
        {
            if (hwnd == window && obj == -4 && child == 0) events++;
        };
        const uint stateChange = (uint)AccessibleEvents.StateChange;
        var hook = SetWinEventHook(stateChange, stateChange, 0, callback, Environment.ProcessId, 0, 0);
        Require(hook != 0, "Observe state changes");
        try
        {
            foreach (var expected in new[] { true, false, true })
            {
                events = 0;
                SendMessageW(window, 0x100, (int)Keys.Space, 1);
                SendMessageW(window, 0x101, (int)Keys.Space, unchecked((int)0xc0000001));
                Application.DoEvents();
                const uint getCheck = 0xF0;
                Require(SendMessageW(window, getCheck, 0, 0) == (expected ? 1 : 0), "Native checkbox state");
                Require(box.Checked == expected && accessible.State.HasFlag(AccessibleStates.Checked) == expected,
                    "Space and accessible state");
                Require(events > 0 && form.ActiveControl == box, "Checkbox state event and stable focus");
            }
        }
        finally
        {
            UnhookWinEvent(hook);
            GC.KeepAlive(callback);
        }
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid settings accepted");
    }

    private static IEnumerable<Control> Controls(Control root)
    {
        foreach (var c in root.Controls.Cast<Control>().OrderBy(c => c.TabIndex))
        {
            yield return c;
            foreach (var child in Controls(c)) yield return child;
        }
    }

    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint window, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.IUnknown)] out object accessible);

    private static Accessibility.IAccessible ReadListAccessibility(ListView list)
    {
        var iid = typeof(Accessibility.IAccessible).GUID;
        Require(AccessibleObjectFromWindow(list.Handle, 0xFFFFFFFC, ref iid, out var raw) == 0, "System list accessibility");
        return (Accessibility.IAccessible)raw;
    }

    // Space toggles only the focused entry. Screen readers get the system's report: name, check state and no value.
    private static void CheckListSpace(ListView list)
    {
        list.Select();
        var form = list.FindForm()!;
        Require(form.ActiveControl == list, "Focus the list");
        var window = list.Handle;
        var system = ReadListAccessibility(list);
        int events = 0;
        EventCallback callback = (_, _, hwnd, obj, child, _, _) =>
        {
            if (hwnd == window && obj == -4 && child > 0) events++;
        };
        const uint stateChange = (uint)AccessibleEvents.StateChange;
        var hook = SetWinEventHook(stateChange, stateChange, 0, callback, Environment.ProcessId, 0, 0);
        Require(hook != 0, "Observe list state changes");
        try
        {
            foreach (ListViewItem row in list.Items)
            {
                row.Selected = row.Focused = true;
                object child = row.Index + 1;
                Require(system.get_accName(child) == row.Text && string.IsNullOrEmpty(system.get_accValue(child)),
                    "List entry is read by name, without a True or False value");
                foreach (bool expected in new[] { !row.Checked, row.Checked })
                {
                    events = 0;
                    // A real key press also yields WM_CHAR.
                    SendMessageW(window, 0x100, (int)Keys.Space, 1);
                    SendMessageW(window, 0x102, ' ', 1);
                    SendMessageW(window, 0x101, (int)Keys.Space, unchecked((int)0xc0000001));
                    Application.DoEvents();
                    const int systemChecked = 0x10;
                    Require(row.Checked == expected && ((int)system.get_accState(child) & systemChecked) != 0 == expected &&
                        list.CheckedItems.Count == (expected ? 1 : 0), "Space toggles the focused entry and its reported state");
                    Require(events > 0 && form.ActiveControl == list && list.FocusedItem == row, "List state event and stable focus");
                }
            }
        }
        finally
        {
            UnhookWinEvent(hook);
            GC.KeepAlive(callback);
        }
    }

    // Arrow keys change the value through the native edit text, whose value event screen readers read.
    private static void CheckQuietNumber(NumericUpDown number)
    {
        var edit = number.Controls.OfType<TextBox>().Single();
        number.Select();
        var window = edit.Handle;
        int events = 0;
        EventCallback callback = (_, _, hwnd, _, _, _, _) =>
        {
            if (hwnd == window) events++;
        };
        const uint valueChange = (uint)AccessibleEvents.ValueChange;
        var hook = SetWinEventHook(valueChange, valueChange, 0, callback, Environment.ProcessId, 0, 0);
        Require(hook != 0, "Observe value changes");
        try
        {
            decimal start = number.Value;
            void Press(Keys key)
            {
                SendMessageW(window, 0x100, (int)key, 1);
                SendMessageW(window, 0x101, (int)key, unchecked((int)0xc0000001));
                Application.DoEvents();
            }
            Press(Keys.Up);
            Require(number.Value == start + number.Increment && edit.Text == number.Value.ToString() && events > 0,
                "Arrow key updates the value with the native value event");
            edit.Text = (start + 5).ToString();
            Press(Keys.Down);
            Require(number.Value == start + 5 - number.Increment && edit.Text == number.Value.ToString(),
                "Typed value is parsed before the arrow key");
            number.Value = start;
            Require(edit.Text == start.ToString() && number.FindForm()!.ActiveControl == number, "Value restored and focus kept");
        }
        finally
        {
            UnhookWinEvent(hook);
            GC.KeepAlive(callback);
        }
    }

    private static void CheckLayout(Form form)
    {
        var tabs = Controls(form).OfType<TabControl>().SingleOrDefault();
        for (int index = 0; index < (tabs?.TabCount ?? 1); index++)
        {
            if (tabs != null) tabs.SelectedIndex = index;
            form.PerformLayout();
            foreach (var c in Controls(form).Where(c => c.Visible && c is Button or NumericUpDown or ComboBox or CheckBox or ListView))
            {
                Require(c.Width > 0 && c.Height > 0 && c.Parent!.ClientRectangle.Contains(c.Bounds),
                    $"Layout clipped {c.AccessibleName}");
            }
        }
    }
}
