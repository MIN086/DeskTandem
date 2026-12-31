using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentDesk.Settings;
using Anode.Daemon;

internal static partial class Program
{
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);

    private static void WaitForRefresh(TaskForm form)
    {
        var timeout = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (!form.Refreshing) { form.PendingRefresh.GetAwaiter().GetResult(); return; }
            Thread.Sleep(1);
        }
        while (timeout.Elapsed < TimeSpan.FromSeconds(5));
        throw new TimeoutException("Task window refresh did not finish");
    }

    private static void CheckTaskPosition(ListView list, int position)
    {
        var accessible = ReadListAccessibility(list);
        Require(list.AccessibleRole == AccessibleRole.List && (int)accessible.get_accRole(0) == (int)AccessibleRole.List &&
            accessible.get_accName(0) == "任务" && accessible.accChildCount == list.Items.Count,
            "Task list reports its role and exact count without the header");
        var row = list.Items[position - 1];
        Require(Equals(accessible.accSelection, position) &&
            (int)accessible.get_accRole(position) == (int)AccessibleRole.ListItem &&
            accessible.get_accName(position) == row.Text &&
            (row.Tag == null || accessible.get_accDescription(position)?.Contains(row.SubItems[1].Text) == true),
            $"Task row {position} reports its one-based position, title and other columns");
    }

    private static void CheckViewerSummary(Panel host)
    {
        using var viewer = new Form { TopLevel = false, Size = new Size(560, 360) };
        host.Controls.Add(viewer);
        var summary = new ViewerSummary { TabIndex = 0 };
        var take = new Button { TabIndex = 1, Text = "接管键鼠(&K)", Top = 200 };
        viewer.Controls.AddRange([summary, take]);
        viewer.Visible = true;
        summary.Select();
        var accessible = summary.AccessibilityObject;
        string prompt = ViewerSummary.HelpText("请核对 A&B。");
        summary.SetMessage(prompt);
        Require(prompt == "智能体请求协助，请核对 A&B。按 Ctrl+Alt+G 接管键鼠" &&
            prompt == ViewerSummary.HelpText("请核对 A&B") && accessible.Name == prompt && summary.Text == prompt &&
            accessible.Role == AccessibleRole.StaticText && string.IsNullOrEmpty(accessible.Value) &&
            string.IsNullOrEmpty(accessible.Description), "One plain request without edit state or duplicated text");
        Require(accessible.State.HasFlag(AccessibleStates.Focusable) && !accessible.State.HasFlag(AccessibleStates.ReadOnly),
            "MSAA reports a focusable message");
        Require(summary.CanSelect && summary.TabStop && viewer.ActiveControl == summary &&
            viewer.SelectNextControl(summary, true, true, true, false) && viewer.ActiveControl == take &&
            viewer.SelectNextControl(take, false, true, true, false) && viewer.ActiveControl == summary,
            "Tab reaches takeover and Shift+Tab rereads the request");
        Require(ViewerSummary.HelpText("按 ctrl+alt+g 接管。") == "智能体请求协助，按 ctrl+alt+g 接管。",
            "An existing shortcut is not appended again");
        int shortHeight = summary.Height;
        string longPrompt = ViewerSummary.HelpText(new string('长', 200));
        summary.SetMessage(longPrompt);
        int fullHeight = summary.Height;
        Require(fullHeight > shortHeight && accessible.Name == longPrompt, "Long reasons wrap and keep their full name");
        summary.SetMessage("已接管", captured: true);
        Require(summary.Height == fullHeight && accessible.Name == "已接管", "Capture does not move the remote surface");
        summary.SetMessage("仅查看");
        Require(summary.Height == shortHeight && accessible.Name == "仅查看", "Completion removes the previous request");
    }

    private static void CheckAssistKeys()
    {
        var keys = new AssistKeys();
        Require(keys.Match(Keys.F11, true) == 0 && keys.Match(Keys.LControlKey, true) == 0 &&
            keys.Match(Keys.F10, true) == 0 && keys.Match(Keys.LMenu, true) == 0 &&
            keys.Match(Keys.F10, true) == AssistKeys.Release && keys.Match(Keys.F10, false) == 0,
            "Only Ctrl+Alt+F10 keydown requests release");
        Require(keys.Match(Keys.G, true) == 0 && keys.Match(Keys.Left, true) == 0 && keys.Match(Keys.Right, true) == 0 &&
            keys.Match(Keys.RShiftKey, true) == 0 && keys.Match(Keys.F11, true) == 0 &&
            keys.Match(Keys.RShiftKey, false) == 0 && keys.Match(Keys.F11, true) == AssistKeys.Finish,
            "Only Ctrl+Alt+F11 completes, leaving screen reader and other shortcuts alone");
        keys.Stop();
        Require(keys.Match(Keys.F11, true) == 0 && keys.Match(Keys.RMenu, true) == 0 &&
            keys.Match(Keys.RControlKey, true) == 0 && keys.Match(Keys.F10, true) == AssistKeys.Release &&
            keys.Match(Keys.RControlKey, false) == 0 && keys.Match(Keys.F11, true) == 0,
            "Release resets the modifier state and both sides work");
    }

    private static void CheckQueuedTasks(Panel host, string path)
    {
        var folder = Directory.CreateTempSubdirectory("DeskTandem.QueueRows.");
        try
        {
            var ledger = new McpTasks(folder.FullName);
            using var self = Process.GetCurrentProcess();
            var worker = WorkerId.From(self);
            Guid running = Guid.NewGuid(), first = new(1, 0, 0, new byte[8]), second = new(2, 0, 0, new byte[8]);
            void Add(Guid id, string title) => DeskSettings.WriteJson(Path.Combine(folder.FullName, $"{id:N}.queued"),
                new TaskEntry(id, "digest", worker, new("queued"), Title: title));
            DeskSettings.WriteJson(Path.Combine(folder.FullName, "active.json"),
                new TaskEntry(running, "digest", worker, new("ready", Session: 7), Title: "运行中"));
            using var form = new TaskForm(path, ledger, _ => { }, () => Task.FromResult(true),
                () => Task.FromResult<ResidentStatus?>(null), (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask) { TopLevel = false };
            host.Controls.Add(form);
            form.Visible = true;
            WaitForRefresh(form);
            var list = Controls(form).OfType<ListView>().Single();
            var stop = Controls(form).OfType<Button>().Single(b => b.AccessibleName == "停止任务");
            string Status() => form.Controls.OfType<StatusStrip>().Single().Items[0].Text!;
            string Rows() => string.Join("|", list.Items.Cast<ListViewItem>().Select(i => i.Text + "," + i.SubItems[2].Text));
            Add(first, "甲");
            Add(second, "乙");
            Require(Shortcut(form, Keys.F5), "Refresh the queue");
            WaitForRefresh(form);
            Require(Rows() == "运行中,正在运行|甲,排队第 1 位|乙,排队第 2 位" && Status().Contains("2 项任务在排队") &&
                list.SelectedIndices[0] == 0, "Queued tasks follow the running task. " + Rows());
            list.Items[1].Selected = true;
            string? question = null;
            form.Confirm = (text, _) => { question = text; return true; };
            Require(stop.Enabled && Shortcut(form, Keys.Alt | Keys.S), "A queued task can be stopped");
            WaitForRefresh(form);
            Require(question!.Contains("还在排队") && ledger.Current() is { Cancel: false } && ledger.Waiting().Single().Request == second &&
                Rows() == "运行中,正在运行|乙,排队第 1 位|甲,用户已停止" && !stop.Enabled, "Only the chosen task leaves. " + Rows());
            list.Items[1].Selected = true;
            ledger.Update(running, _ => new("completed", true, "complete"));
            Require(ledger.Advance(second, worker, "available") == "active", "The queued task starts");
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(Rows().StartsWith("乙,正在启动|") && list.SelectedIndices[0] == 0 && !Status().Contains("排队"),
                "The selection follows a task out of the queue. " + Rows());
            host.Controls.Remove(form);
        }
        finally { folder.Delete(true); }
    }

    private static void CheckTasks(Panel host, string path)
    {
        CheckQueuedTasks(host, path);
        CheckViewerSummary(host);
        CheckAssistKeys();
        string directory = Path.Combine(Path.GetTempPath(), "DeskTandem.TaskChecks." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var ledger = new McpTasks(directory);
            string active = Path.Combine(directory, "active.json");
            using var self = Process.GetCurrentProcess();
            int recovered = 0, opened = 0, ended = 0;
            ResidentStatus? kept = null;
            (string Channel, int Session, int Viewer)? viewed = null;
            TaskForm Open() => new(path, ledger, _ => opened++, () =>
            {
                recovered++;
                File.Delete(active);
                return Task.FromResult(true);
            }, () => Task.FromResult(kept), (target, _) =>
            {
                Require(target == kept, "End only the confirmed idle desktop");
                kept = null;
                ended++;
                return Task.CompletedTask;
            }, (channel, session, viewer) =>
            {
                viewed = (channel, session, viewer);
                return Task.CompletedTask;
            }) { TopLevel = false };
            using var form = Open();
            host.Controls.Add(form);
            form.Visible = true;
            WaitForRefresh(form);
            var controls = Controls(form).ToList();
            var list = controls.OfType<ListView>().Single();
            var details = controls.OfType<TextBox>().Single();
            var bar = form.Controls.OfType<StatusStrip>().Single();
            var status = bar.Items.OfType<ToolStripStatusLabel>().Single();
            string ReadStatus()
            {
                var text = status.AccessibilityObject.Name;
                Require(!string.IsNullOrEmpty(text) && text == status.Text, "Status text is available through object navigation");
                return text!;
            }
            Require(!bar.TabStop && bar.Dock == DockStyle.Bottom && bar.AccessibilityObject.Role == AccessibleRole.StatusBar &&
                bar.Items.Count == 1 && !status.CanSelect && status.AccessibilityObject.Role == AccessibleRole.StaticText &&
                ReadStatus().Contains("没有运行中的任务"), "Non-focusable status bar with one readable message");
            var buttons = controls.OfType<Button>().ToDictionary(b => b.AccessibleName!);
            var menu = list.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>().ToArray();
            Require(menu.Select(item => item.AccessibleName).SequenceEqual(["导出诊断", "清除历史"]) &&
                menu[0].Enabled && !menu[1].Enabled && menu[0].ShortcutKeys == (Keys.Alt | Keys.O) &&
                menu[1].ShortcutKeys == (Keys.Alt | Keys.B) && Control.IsMnemonic('O', menu[0].Text) &&
                Control.IsMnemonic('B', menu[1].Text), "Task menu and shortcuts with empty history");
            var stop = buttons["停止任务"];
            var recover = buttons["重新接收任务"];
            var end = buttons["结束桌面"];
            var assist = buttons["协助操作"];
            void CheckEmptyTasks()
            {
                Require(list.Items.Count == 1 && list.FocusedItem == list.Items[0] &&
                    list.Items[0] is { Text: "暂无任务", Tag: null } && details.Text.Contains("Alt+P"),
                    "An empty list has one focused placeholder and keeps the setup hint");
                CheckTaskPosition(list, 1);
                Require(list.AccessibilityObject.GetChild(0)?.Name == "暂无任务",
                    "The WinForms accessibility provider exposes the empty row");
                Require(!stop.Enabled && !assist.Enabled && !buttons["查看桌面"].Enabled && !menu[1].Enabled &&
                    form.Diagnostics().Contains("任务历史 0 项"), "The placeholder is not a task or history entry");
            }
            Require(form.Text == ProductNames.Name && form.ActiveControl == list && list.View == View.Details &&
                !list.MultiSelect && list.Columns.Count == 5 && !end.Enabled && !recover.Enabled &&
                form.CancelButton == buttons["关闭"], "Empty task window");
            CheckEmptyTasks();
            var placeholder = list.Items[0];
            Require(Shortcut(form, Keys.Enter) && form.ActiveControl == list && viewed == null &&
                Shortcut(form, Keys.F5) && list.FocusedItem == placeholder, "Enter is inert and refresh keeps the empty row");
            Require(controls.Where(c => c.TabStop && c is ListView or Button or TextBox).Select(c => c.AccessibleName)
                .SequenceEqual(["任务", "查看桌面", "协助操作", "停止任务", "结束桌面", "重新接收任务", "任务详情",
                    "设置", "关闭"]) &&
                details.ReadOnly && controls.All(c => string.IsNullOrEmpty(c.AccessibleDescription)),
                "Keyboard order, short accessible names and reviewable status");
            Require(form.SelectNextControl(details, true, true, true, false) && form.ActiveControl == buttons["设置"] &&
                form.SelectNextControl(buttons["设置"], false, true, true, false) && form.ActiveControl == details,
                "Tab and Shift+Tab move directly between task details and settings");
            list.Select();
            int openings = 0;
            list.ContextMenuStrip.Opening += (_, e) => { openings++; e.Cancel = true; };
            Require(Shortcut(form, Keys.Apps) && openings == 1 && form.ActiveControl == list,
                "The menu key opens the task menu even with no tasks");
            Require(Shortcut(form, Keys.Alt | Keys.P) && opened == 1 && form.ActiveControl == list, "Return from settings");
            buttons["设置"].Select();
            Require(!Shortcut(form, Keys.Apps) && openings == 1, "The menu key is local to the list");
            list.Select();
            foreach (char key in "IVKSENDP")
                Require(controls.Count(c => Control.IsMnemonic(key, c.Text)) == 1, $"Task mnemonic {key}");
            var request = Guid.NewGuid();
            DeskSettings.WriteJson(active, new TaskEntry(request, "digest", WorkerId.From(self), new("starting"),
                Client: "codex-mcp-client", Title: "验证桌面窗口"));
            var worker = new McpWorker(ledger, new(request, WorkerId.From(self), true));
            worker.Ready(new TaskDesktop(7, false, "1600 × 900，缩放 125%", "ad-test", 11));
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(list.Items.Count == 1 && list.SelectedIndices[0] == 0 && list.Items[0].Text == "验证桌面窗口" &&
                list.Items[0].SubItems[1].Text == "Codex" && details.Text.Contains("1600 × 900") &&
                ReadStatus().Contains("子会话 7（一次性桌面）") && stop.Enabled && !assist.Enabled && viewed == null,
                "Selecting a running task only shows its details");
            CheckTaskPosition(list, 1);
            Require(Shortcut(form, Keys.Enter) && viewed == ("ad-test", 7, 11), "Enter views the selected live desktop");
            viewed = null;
            var first = list.Items[0];
            worker.Asking();
            // Older MCP clients reserialize task records without the desktop field.
            DeskSettings.WriteJson(active, ledger.Current()! with { Desktop = null, Actions = 5 });
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(!assist.Enabled && !buttons["查看桌面"].Enabled && !ReadStatus().Contains("Alt+K") &&
                ReadStatus().Contains("托盘"), "No unavailable shortcuts while the viewer is unknown");
            var restored = ledger.Update(request, entry => entry.View);
            Require(restored is { Actions: 5, Desktop.Viewer: 11 } && restored.View.Status == "waiting_for_user",
                "Worker heartbeat restores only the lost desktop metadata");
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(list.Items[0] == first && first.SubItems[2].Text == "请求协助" && assist.Enabled && viewed == null &&
                Shortcut(form, Keys.Alt | Keys.K) && viewed == ("ad-test", 7, 11), "Help requires user action");
            worker.Answered("done");
            _ = form.RefreshTask();
            WaitForRefresh(form);
            string? question = null;
            form.Confirm = (text, _) => { question = text; return false; };
            Require(!assist.Enabled && Shortcut(form, Keys.Alt | Keys.S) && question!.Contains("一次性桌面会注销") &&
                !ledger.Current()!.Cancel, "Declined stop changes nothing");
            form.Confirm = (_, _) => true;
            Require(Shortcut(form, Keys.Alt | Keys.S) && ledger.Current() is { Cancel: true, ByUser: true, View.Status: "cancelling" } &&
                ReadStatus().Contains("正在停止") && !stop.Enabled && form.ActiveControl == list, "Stop asks the worker to cancel");
            ledger.Update(request, entry => worker.Finish(1, entry.Cancel, entry.ByUser));
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(!File.Exists(active) && ledger.Archive().Single().Entry.Desktop is { Channel: null, Viewer: 0, Session: 7 } &&
                details.Text.Contains("用户已停止") && details.Text.Contains("一次性桌面已注销") && !stop.Enabled &&
                !form.Diagnostics().Contains("验证桌面窗口"), "Archive keeps display data, diagnostics omit free text");
            Require(Shortcut(form, Keys.Alt | Keys.I) && Shortcut(form, Keys.Enter) && form.ActiveControl == details,
                "Enter reviews history");
            DeskSettings.WriteJson(active, new TaskEntry(Guid.NewGuid(), "digest", WorkerId.From(self) with { Started = 0 },
                new("ready", Session: 8, Reused: true)));
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(ReadStatus().Contains("执行进程意外退出") && !stop.Enabled && recover.Enabled &&
                list.SelectedIndices[0] == 1 && form.ActiveControl == details, "Lost worker does not interrupt reading");
            Require(Shortcut(form, Keys.Alt | Keys.N) && recovered == 1 && !recover.Enabled && list.Items.Count == 1 && form.ActiveControl == details,
                "Recovery clears the blocked ledger");

            DeskSettings.WriteJson(active, new TaskEntry(Guid.NewGuid(), "digest", WorkerId.From(self) with { Started = 0 },
                new("completed", true, "complete")));
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(recover.Enabled && ReadStatus().Contains("尚未归档"), "Stranded terminal record enables recovery");
            kept = new ResidentStatus("ad-recover", 9, 10, 11, "idle", 5);
            Require(Shortcut(form, Keys.F5) && end.Enabled && !recover.Enabled && ReadStatus().Contains("Alt+E"),
                $"Allow ending the idle desktop before recovery. End={end.Enabled}, Recover={recover.Enabled}, state={ReadStatus()}");
            Require(Shortcut(form, Keys.Alt | Keys.E) && ended == 1 && recover.Enabled &&
                Shortcut(form, Keys.Alt | Keys.N) && recovered == 2 && !File.Exists(active),
                "Recovery after a stranded terminal record");
            ended = 0;
            var now = DateTime.UtcNow;
            var borrowed = new TaskEntry(Guid.NewGuid(), "digest", new WorkerId(1, now.AddMinutes(-65).Ticks),
                new("cleaning_up", Session: 4, Reused: true));
            var returned = new TaskRow(borrowed with { View = new("completed", true, "released") }, now);
            Require(!McpTasks.Cancellable(borrowed) && returned.Details().Contains("桌面已交还") &&
                returned.Columns(now)[4] == "1 小时 5 分" && returned.Title == "未命名任务", "Legacy borrowed desktop");

            string token = new string('a', 32) + "." + new string('b', 64);
            var noted = Guid.NewGuid();
            DeskSettings.WriteJson(active, new TaskEntry(noted, Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))),
                WorkerId.From(self), new("ready", Session: 5), Client: McpTasks.Clean(" claude-code\n")));
            ledger.Note(token, "desktop_windows", null);
            for (int i = 0; i < 25; i++) ledger.Note(token, "desktop_type", "target_not_foreground");
            ledger.Note(token.Replace('b', 'c'), "desktop_key", "forged");
            var live = ledger.Current()!;
            Require(live is { Client: "claude-code", Actions: 26, Failures.Length: 20 } && live.Failures[^1].Tool == "desktop_type" &&
                McpTasks.Clean(new string('x', 80))!.Length == 64 && McpTasks.Clean(" \t") == null,
                "Tool calls are counted, recent failures kept and forged tokens ignored");
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(list.Items[0].SubItems[1].Text == "Claude Code" && list.SelectedIndices[0] == 1 &&
                !stop.Enabled && details.Text.Contains("验证桌面窗口"), "New task pinned without switching the selection");
            CheckTaskPosition(list, 2);
            Require(Shortcut(form, Keys.Alt | Keys.I) && form.ActiveControl == list, "Return to task rows");
            viewed = null;
            // Only the hidden test window's thread receives keyboard focus.
            nint previous = SetFocus(list.Handle);
            try
            {
                var reader = ReadListAccessibility(list);
                foreach (var (key, position) in new[] { (Keys.Up, 1), (Keys.Down, 2), (Keys.Home, 1), (Keys.End, 2) })
                {
                    SendMessageW(list.Handle, 0x100, (int)key, 1);
                    SendMessageW(list.Handle, 0x101, (int)key, unchecked((int)0xc0000001));
                    Application.DoEvents();
                    CheckTaskPosition(list, position);
                    // An inactive desktop may report no MSAA keyboard focus even when our thread has it.
                    var focus = reader.accFocus;
                    bool focused = ((int)reader.get_accState(position) & (int)AccessibleStates.Focused) != 0;
                    Require((focus == null ? !focused : Equals(focus, position)) && list.Focused && list.FocusedItem?.Index == position - 1 && viewed == null,
                        $"Task {key} expected position {position}, MSAA focus {focus ?? "none"}");
                }
            }
            finally { SetFocus(previous); }
            Require(Shortcut(form, Keys.Shift | Keys.F10) && openings == 2 && list.SelectedIndices[0] == 1,
                "Shift+F10 opens the menu without switching tasks");
            bool asked = false;
            form.Confirm = (_, _) => { asked = true; return false; };
            menu[1].PerformClick();
            Require(menu[1].Enabled && asked && ledger.Archive().Count == 1 && list.SelectedIndices[0] == 1 &&
                form.ActiveControl == list, "Declining clear from the task menu keeps history and selection");
            form.Confirm = (_, _) =>
            {
                ledger.Update(noted, _ => new McpWorker(ledger, new(noted, WorkerId.From(self), true)).Finish(0, false));
                ledger.Note(token, "desktop_key", "late");
                return true;
            };
            Require(Shortcut(form, Keys.Alt | Keys.B) && ledger.Archive().Single().Entry.Request == noted &&
                details.Text.Contains("操作 26 次，出错至少 20 次") && details.Text.Contains("target_not_foreground") &&
                !details.Text.Contains("late"), "Clear only confirmed rows, keep tasks finished during confirmation");
            CheckTaskPosition(list, 1);
            var next = Guid.NewGuid();
            DeskSettings.WriteJson(active, new TaskEntry(next, "digest", WorkerId.From(self), new("ready")));
            int confirmed = 0;
            form.Confirm = (_, _) => { confirmed++; return true; };
            Require(Shortcut(form, Keys.Alt | Keys.B) && confirmed == 1 && ledger.Archive().Count == 0 && File.Exists(active) &&
                list.Items.Count == 1 && stop.Enabled && !menu[1].Enabled && form.ActiveControl == list,
                $"Clearing history keeps the running task. Confirmed={confirmed} Archive={ledger.Archive().Count} active={File.Exists(active)} count={list.Items.Count} stop={stop.Enabled} clear={menu[1].Enabled} focus={form.ActiveControl?.AccessibleName}");
            form.Confirm = (_, _) =>
            {
                ledger.Update(next, _ => new("completed", true, "complete"));
                DeskSettings.WriteJson(active, new TaskEntry(Guid.NewGuid(), "digest", WorkerId.From(self), new("ready")));
                return true;
            };
            Require(Shortcut(form, Keys.Alt | Keys.S) && ledger.Current() is { Cancel: false } && list.SelectedIndices[0] == 1,
                "A replacement task cannot be stopped with the previous confirmation");
            File.WriteAllText(Path.Combine(directory, "damaged.json"), "{}");
            using (var another = Open())
            {
                host.Controls.Add(another);
                another.Visible = true;
                WaitForRefresh(another);
                var running = Controls(another).OfType<ListView>().Single();
                Require(another.ActiveControl == running && running.SelectedIndices.Count == 1 &&
                    running.SelectedIndices[0] == 0 && running.Items.Count == 2 &&
                    Controls(another).OfType<Button>().Single(b => b.AccessibleName == "停止任务").Enabled,
                    "Open on the running task with history, skip an invalid record");
            }
            File.Delete(active);
            _ = form.RefreshTask();
            WaitForRefresh(form);
            var quick = Guid.NewGuid();
            DeskSettings.WriteJson(active, new TaskEntry(quick, "digest", WorkerId.From(self), new("ready"), Title: "短任务"));
            ledger.Update(quick, _ => new("completed", true, "complete"));
            _ = form.RefreshTask();
            WaitForRefresh(form);
            Require(list.Items.Count == 2 && list.Items[0].Text == "短任务" && list.SelectedIndices[0] == 1,
                "A task that finishes between timer ticks still appears");
            kept = new ResidentStatus("ad-first", 9, 10, 11, "idle", 5, RemainingMinutes: 3);
            Require(Shortcut(form, Keys.F5) && end.Enabled && ReadStatus().Contains("空闲") && ReadStatus().Contains("3 分钟") &&
                Shortcut(form, Keys.Alt | Keys.V) && viewed == ("ad-first", 9, 11), "View idle desktop and remaining time");
            kept = kept with { State = "operate" };
            Require(Shortcut(form, Keys.F5) && !end.Enabled && ReadStatus().Contains("智能体"), "No end while busy");
            kept = kept with { State = "idle" };
            details.Select();
            Require(!Shortcut(form, Keys.Alt | Keys.F) && Shortcut(form, Keys.F5) &&
                form.ActiveControl == details && ReadStatus().Contains("空闲"), "F5 refreshes without moving focus");
            form.Confirm = (_, _) => true;
            Require(Shortcut(form, Keys.Alt | Keys.E) && ended == 1 && !end.Enabled && ReadStatus().Contains("没有"),
                "End idle desktop");
            Require(Shortcut(form, Keys.Alt | Keys.I) && Shortcut(form, Keys.Alt | Keys.B) && form.ActiveControl == list,
                "Clearing the last history entries leaves focus on the list");
            CheckEmptyTasks();
            form.Size = form.MinimumSize;
            CheckLayout(form);
            form.Scale(new SizeF(1.5f, 1.5f));
            CheckLayout(form);
        }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine("Task window, accessible navigation, history, stop, recovery and idle desktop passed.");
    }
}
