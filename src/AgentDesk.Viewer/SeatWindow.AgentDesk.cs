using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Anode.Core.Native;
using Anode.Core.Util;

namespace Anode.Daemon;

internal sealed partial class SeatWindow
{
    private readonly AssistKeys _exitKeys = new();
    private const uint ShortcutModifiers = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
    private Rectangle _clip;
    private Point _previousPointer;
    private readonly string? _policy = Environment.GetEnvironmentVariable("AGENTDESK_VIEWER");
    private bool ManagedViewer => _policy is "watch" or "locked";
    private bool _keysRegistered;
    private volatile string? _windowStatus;
    internal string? WindowStatus => _windowStatus;
    private Button? _take;
    private Button? _done;
    private ViewerSummary? _summary;
    // Input is locked except while the agent's help request is open. Pointer moves the user caused then are counted out.
    private readonly object _assistLock = new();
    private bool _assisting;
    private string? _assistId;
    private long _assistForwarded;
    private string? _reason;
    private TaskCompletionSource? _finished;

    internal JsonObject? AssistStatus
    {
        get { lock (_assistLock) return _assistId == null ? null : new JsonObject { ["id"] = _assistId, ["active"] = _assisting, ["forwarded"] = _assistForwarded }; }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint source, uint target, bool attach);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(Keys key);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int pid);

    private void ConfigureAgentDesk()
    {
        if (!ManagedViewer) return;
        Text = AccessibleName = ProductNames.Name;
        ShowInTaskbar = true;
        _toolbar.Visible = _toolbar.TabStop = _statusBar.Visible = false;
        _seatArea.TabStop = Viewer.TabStop = false;
        Viewer.AccessibleName = "子会话画面";
        var bar = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(6), TabStop = false, TabIndex = 0,
            BackColor = SystemColors.Control, ForeColor = SystemColors.ControlText
        };
        _summary = new ViewerSummary { TabIndex = 0 };
        bar.Controls.Add(_summary);
        _take = AddAction("接管键鼠", "K", TakeInput);
        _take.Enabled = _take.Visible = false;
        _done = AddAction("完成协助", "D", FinishAssist);
        _done.Visible = false;
        AddAction("最小化", "M", () => WindowState = FormWindowState.Minimized);
        Button? end = null;
        end = AddAction("结束桌面", "E", async () =>
        {
            uint session = Viewer.ConfirmedSession;
            if (MessageBox.Show(this, "结束后将停止智能体任务并注销子会话，其中未保存的工作会丢失。确定结束吗？",
                "结束桌面", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            end!.Enabled = false;
            _summary!.SetMessage("正在停止任务并结束桌面");
            // The agent then reads stopped_by_user instead of a lost desktop. Without a task or kept desktop, stop here.
            int outcome = await StopThroughTasks(session);
            if (outcome == 1 && _policy == "watch" && session == Viewer.ConfirmedSession) StopSeatRequested?.Invoke();
            else if (outcome != 0 && !IsDisposed)
            {
                end.Enabled = true;
                _summary.SetMessage("未确认原桌面已结束，请在任务列表中检查状态。");
                _summary.Focus();
            }
        });
        Controls.Add(bar);
        ActiveControl = _summary;
        foreach (ToolStripItem item in TrayMenu.Items) item.Available = false;
        TrayMenu.Items[0].Available = true;
        TrayMenu.Items[0].Text = "查看桌面(&V)";
        TrayMenu.Items.Add("打开并肩桌面(&T)", null, (_, _) => OpenApplication(false));
        TrayMenu.Items.Add("设置(&P)…", null, (_, _) => OpenApplication(true));
        _tray.BalloonTipClicked += (_, _) => { if (_assisting && ViewOnly) ShowViewer(); };
        Deactivate += (_, _) => ReleaseInput();
        VisibleChanged += (_, _) => RecordWindow();
        Resize += (_, _) => RecordWindow();
        Viewer.Disconnected += _ => ReleaseInput();
        Viewer.Leave += (_, _) => ReleaseInput();
        Viewer.SizeChanged += (_, _) => ReleaseInput();
        Viewer.LocationChanged += (_, _) => ReleaseInput();
        LocationChanged += (_, _) => ReleaseInput();
        HandleDestroyed += (_, _) => ReleaseInput();
        if (_policy == "locked")
        {
            Viewer.FocusReleased += OnFocusReleased;
            _ = Task.Run(ServeHelpAsync);
        }

        Button AddAction(string label, string key, Action action)
        {
            var button = new Button
            {
                AutoSize = true, Text = $"{label}(&{key})", AccessibleName = label,
                TabIndex = bar.Controls.Count, MinimumSize = new Size(82, 30)
            };
            button.Click += (_, _) => action();
            bar.Controls.Add(button);
            return button;
        }
    }

    private void OpenApplication(bool settings)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "DeskTandem", ProductNames.SettingsFile));
            var info = new ProcessStartInfo(path) { UseShellExecute = true };
            if (settings) info.ArgumentList.Add("--settings");
            Process.Start(info)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, ex.Message, "无法打开并肩桌面", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static async Task<int> StopThroughTasks(uint session)
    {
        string command = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "DeskTandem", ProductNames.CommandFile));
        try
        {
            // Do not inherit the worker's pipe. Only the requesting viewer can be stopped.
            using var process = Process.Start(new ProcessStartInfo(command)
            {
                ArgumentList = { "desktop-stop", Env.Channel, session.ToString(), Environment.ProcessId.ToString() },
                UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden
            });
            if (process == null) return 2;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return 2;
        }
    }

    private void UpdateAgentDesk()
    {
        if (!ManagedViewer) return;
        if (_state != "ready") ReleaseInput();
        if (_state == "ready" && _windowStatus == null)
        {
            ClearNoActivate();
            switch (Environment.GetEnvironmentVariable("AGENTDESK_WINDOW"))
            {
                case "Minimized": WindowState = FormWindowState.Minimized; break;
                case "Hidden": Hide(); break;
            }
            RecordWindow();
        }
        UpdateInputText();
    }

    private void RecordWindow()
    {
        if (!Visible || WindowState == FormWindowState.Minimized) ReleaseInput();
        if (_state == "ready")
            _windowStatus = !Visible ? "hidden" : WindowState == FormWindowState.Minimized ? "minimized" : "normal";
    }

    private bool MinimizeOnClose(FormClosingEventArgs e)
    {
        if (!ManagedViewer || _reallyClosing || e.CloseReason != CloseReason.UserClosing) return false;
        e.Cancel = true;
        WindowState = FormWindowState.Minimized;
        return true;
    }

    private bool CanTakeControl() => !ManagedViewer || _assisting && _state == "ready" &&
        _keysRegistered && Visible && WindowState != FormWindowState.Minimized && GetForegroundWindow() == Handle;

    // One request at a time, from the DeskTandem worker of this channel. The request lasts while its pipe stays open.
    private async Task ServeHelpAsync()
    {
        string worker = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "DeskTandem", ProductNames.CommandFile));
        while (!IsDisposed)
        {
            try
            {
                using var pipe = new NamedPipeServerStream("DeskTandem.Help.v1." + Env.Channel, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) continue;
                using (var client = Process.GetProcessById(pid))
                    if (!string.Equals(client.MainModule?.FileName, worker, StringComparison.OrdinalIgnoreCase)) continue;
                using var reader = new StreamReader(pipe);
                using var first = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var parts = (await reader.ReadLineAsync(first.Token))?.Split(' ', 2);
                if (parts is not [var id, var reason] || !Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(reason)) continue;
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                BeginInvoke(new Action(() => BeginAssist(id, reason.Length > 200 ? reason[..200] : reason, finished)));
                var withdrawn = reader.ReadLineAsync();
                try
                {
                    if (await Task.WhenAny(finished.Task, withdrawn) == finished.Task)
                    {
                        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                        await writer.WriteLineAsync("done");
                        await Task.WhenAny(withdrawn, Task.Delay(2000));
                    }
                }
                finally { BeginInvoke(new Action(() => EndAssist(finished))); }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or
                InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { }
        }
    }

    private void BeginAssist(string id, string reason, TaskCompletionSource finished)
    {
        lock (_assistLock)
        {
            _assistId = id;
            _assisting = true;
        }
        _reason = reason;
        _finished = finished;
        _take!.Visible = _done!.Visible = true;
        UpdateInputText();
        nint previous = GetForegroundWindow();
        ActiveControl = _summary;
        ShowViewer();
        // Finish restoring before checking the foreground. Never follow a later user switch.
        BeginInvoke(new Action(() =>
        {
            if (_finished != finished || !ViewOnly || !Visible || WindowState == FormWindowState.Minimized) return;
            if (previous != 0 && previous != Handle && GetForegroundWindow() == previous)
                ActivateForHelp(previous);
            if (GetForegroundWindow() == Handle && (_summary!.Focused || _summary.Focus())) return;
            _tray.ShowBalloonTip(10000, ProductNames.Name, "智能体请求协助：" + reason, ToolTipIcon.Info);
        }));
    }

    private void ActivateForHelp(nint previous)
    {
        // A background MCP worker may have no foreground permission to pass on. Avoid
        // joining an unresponsive queue and detach before accepting any user input.
        const uint block = 0x01, abortIfHung = 0x02, wmNull = 0;
        uint current = GetWindowThreadProcessId(Handle, out _);
        uint foreground = GetWindowThreadProcessId(previous, out _);
        if (foreground == 0 || foreground == current ||
            SendMessageTimeoutW(previous, wmNull, 0, 0, block | abortIfHung, 100, out _) == 0 ||
            GetForegroundWindow() != previous || !AttachThreadInput(current, foreground, true)) return;
        try { Native.SetForegroundWindow(Handle); }
        finally { AttachThreadInput(current, foreground, false); }
    }

    private void FinishAssist()
    {
        if (_finished is not { } request || _state != "ready") return;
        // Restore view-only and the pointer guard before the worker can receive "done".
        EndAssist(request, completed: true);
        request.TrySetResult();
    }

    private void EndAssist(TaskCompletionSource request, bool completed = false)
    {
        if (_finished != request) return;
        ReleaseInput(completed);
        lock (_assistLock)
        {
            _assisting = false;
            _assistForwarded = PointerGuard.Forwarded;
        }
        _reason = null;
        _finished = null;
        bool focused = _take!.Focused || _done!.Focused;
        _take.Visible = _done!.Visible = false;
        if (focused) ActiveControl = _summary;
        UpdateInputText();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (ManagedViewer && ViewOnly && _assisting && keyData == (Keys.Control | Keys.Alt | Keys.G))
        {
            if ((msg.LParam.ToInt64() & 0x40000000) == 0) TakeInput();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void TakeInput()
    {
        if (!ViewOnly || !_assisting || GetForegroundWindow() != Handle || _state != "ready" || !Viewer.Visible) return;
        if (!Viewer.AssistKeysReady || !BindKeys())
        {
            MessageBox.Show(this, "无法启用 Ctrl+Alt+F10 和 Ctrl+Alt+F11，已保持仅查看。", Text);
            return;
        }
        _previousPointer = Cursor.Position;
        ViewOnly = false;
        if (ViewOnly || (!Viewer.Focus() && !Viewer.ContainsFocus) || !CanTakeControl())
        {
            ReleaseInput();
            return;
        }
        if (!_exitKeys.Start(Handle))
        {
            ReleaseInput();
            MessageBox.Show(this, "无法启用退出快捷键，已保持仅查看。", Text);
            return;
        }
        var bounds = Rectangle.Intersect(Viewer.RectangleToScreen(Viewer.ClientRectangle), Screen.FromControl(Viewer).Bounds);
        if (bounds.Width > 0 && bounds.Height > 0)
        {
            Cursor.Clip = bounds;
            _clip = bounds;
        }
        if (_clip.IsEmpty || Cursor.Clip != _clip)
        {
            ReleaseInput();
            MessageBox.Show(this, "无法限制鼠标范围，已保持仅查看。", Text);
            return;
        }
        UpdateInputText();
        Cue(520, 850);
    }

    private bool BindKeys()
    {
        if (!Native.RegisterHotKey(Handle, AssistKeys.Release, ShortcutModifiers, (uint)Keys.F10)) return false;
        if (Native.RegisterHotKey(Handle, AssistKeys.Finish, ShortcutModifiers, (uint)Keys.F11)) return _keysRegistered = true;
        Native.UnregisterHotKey(Handle, AssistKeys.Release);
        return false;
    }

    private void UpdateInputText()
    {
        if (_take == null || _summary == null) return;
        // While captured even the viewer's own mnemonics belong to the child.
        _take.Parent!.Enabled = ViewOnly;
        _take.Enabled = _done!.Enabled = _state == "ready" && _assisting;
        _summary.SetMessage(_state switch
        {
            "ready" when !ViewOnly => "已接管。Ctrl+Alt+F10 释放，Ctrl+Alt+F11 完成协助",
            "ready" when _assisting => ViewerSummary.HelpText(_reason!),
            "ready" => "仅查看，键鼠输入已隔离",
            "stopping" or "stopped" => "正在结束桌面",
            "signing-in" => "正在登录",
            "error" or "logon-error" or "detached" => "桌面连接中断",
            _ => "正在连接"
        }, captured: !ViewOnly);
        string state = _state == "ready" ? (!ViewOnly ? "已接管" : _assisting ? "智能体请求协助" : "仅查看") : _summary.Text;
        Text = AccessibleName = _tray.Text = ProductNames.Name + " · " + state;
    }

    private void ReleaseInput(bool completed = false)
    {
        _exitKeys.Stop();
        if (_keysRegistered && IsHandleCreated)
        {
            Native.UnregisterHotKey(Handle, AssistKeys.Release);
            Native.UnregisterHotKey(Handle, AssistKeys.Finish);
        }
        _keysRegistered = false;
        bool captured = !_clip.IsEmpty;
        if (!ViewOnly && IsHandleCreated && !Disposing)
        {
            ViewOnly = true;
            UpdateInputText();
        }
        if (captured)
        {
            if (Cursor.Clip == _clip)
            {
                Cursor.Clip = Rectangle.Empty;
                if (IsHandleCreated && GetForegroundWindow() == Handle) Cursor.Position = _previousPointer;
            }
            _clip = Rectangle.Empty;
        }
        if (completed) Cue(850, 650, 430);
        else if (captured) Cue(850, 520);
    }

    // These local cues stay distinct even with system event sounds disabled and guest audio muted.
    private static void Cue(params int[] notes)
    {
        const int rate = 16000, length = 1600, pause = 560;
        int size = notes.Length * (length + pause) * 2;
        var stream = new MemoryStream(44 + size);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(size + 36); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(size);
        foreach (int hz in notes)
        {
            for (int i = 0; i < length; i++)
            {
                double gain = Math.Min(1, Math.Min(i, length - i) / 150.0);
                writer.Write((short)(5200 * gain * Math.Sin(2 * Math.PI * hz * i / rate)));
            }
            writer.Write(new byte[pause * 2]);
        }
        stream.Position = 0;
        try { new System.Media.SoundPlayer(stream).Play(); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException) { }
    }

    // The ActiveX client can consume the chord before WM_HOTKEY. Never infer completion
    // from focus loss, a direction value or an ambiguous release event.
    private void OnFocusReleased() => ExitInput(GetKeyState(Keys.F11) < 0 && GetKeyState(Keys.F10) >= 0);

    private void ExitInput(bool finish)
    {
        if (ViewOnly || !_keysRegistered) return;
        if (finish && CanTakeControl() && Viewer.ContainsFocus) FinishAssist();
        else ReleaseInput();
        if (GetForegroundWindow() == Handle)
        {
            if (_assisting) _take?.Focus();
            else _summary?.Focus();
        }
    }

    private bool ReleaseShortcut(Message m)
    {
        if (!ManagedViewer || m.Msg != Native.WM_HOTKEY || m.WParam.ToInt32() is not (AssistKeys.Release or AssistKeys.Finish)) return false;
        ExitInput(m.WParam.ToInt32() == AssistKeys.Finish);
        return true;
    }
}
