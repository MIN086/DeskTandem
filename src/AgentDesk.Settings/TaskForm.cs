using static AgentDesk.Settings.SettingsForm;

namespace AgentDesk.Settings;

internal sealed partial class TaskForm : Form
{
    private readonly string path;
    private readonly McpTasks ledger;
    private readonly Action<Form> settings;
    private readonly Func<Task<bool>> recover;
    private readonly Func<Task<ResidentStatus?>> readResident;
    private readonly Func<ResidentStatus, CancellationToken, Task> endResident;
    private readonly Func<string, int, int, Task> showViewer;
    internal Func<string, string, bool> Confirm;

    private readonly TaskList tasks = new()
    {
        AccessibleName = "任务", AccessibleRole = AccessibleRole.List,
        View = View.Details, MultiSelect = false, FullRowSelect = true,
        HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, UseCompatibleStateImageBehavior = false,
        Dock = DockStyle.Fill, TabIndex = 1, Sorting = SortOrder.None, MinimumSize = new Size(0, 100)
    };
    private readonly TextBox details = Status("任务详情", 6);
    private readonly ToolStripStatusLabel status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button view = ActionButton("查看桌面", "V");
    private readonly Button assist = ActionButton("协助操作", "K");
    private readonly Button stop = ActionButton("停止任务", "S", "…");
    private readonly Button end = ActionButton("结束桌面", "E", "…");
    private readonly Button resume = ActionButton("重新接收任务", "N");
    private readonly ToolStripMenuItem export = new("导出诊断(&O)…")
        { AccessibleName = "导出诊断", ShortcutKeys = Keys.Alt | Keys.O };
    private readonly ToolStripMenuItem clear = new("清除历史(&B)…")
        { AccessibleName = "清除历史", ShortcutKeys = Keys.Alt | Keys.B };
    private readonly Button options = ActionButton("设置", "P", "…");
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1500 };

    internal TaskForm(string path, McpTasks ledger, Action<Form> settings, Func<Task<bool>> recover,
        Func<Task<ResidentStatus?>> readResident, Func<ResidentStatus, CancellationToken, Task> endResident,
        Func<string, int, int, Task> showViewer)
    {
        this.path = path;
        this.ledger = ledger;
        this.settings = settings;
        this.recover = recover;
        this.readResident = readResident;
        this.endResident = endResident;
        this.showViewer = showViewer;
        Confirm = (message, title) => MessageBox.Show(this, message, title, MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        Text = AccessibleName = ProductNames.Name;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(910, 620);
        MinimumSize = new Size(650, 500);
        tasks.Columns.Add("任务名称");
        tasks.Columns.Add("智能体", 132);
        tasks.Columns.Add("状态", 120);
        tasks.Columns.Add("开始时间", 176);
        tasks.Columns.Add("用时", 122);
        tasks.ClientSizeChanged += (_, _) => FitTitle();
        var menu = new ContextMenuStrip { AccessibleName = "任务操作", ShowImageMargin = false };
        menu.Items.Add(export);
        menu.Items.Add(clear);
        tasks.ContextMenuStrip = menu;

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14, 10, 14, 10),
            TabStop = false, TabIndex = 0, AutoScroll = true
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(body);
        Add(Caption("任务(&I)"));
        Add(tasks, 58);
        Add(Buttons(view, assist, stop, end, resume));
        Add(Caption("任务详情(&D)"));
        details.MinimumSize = new Size(0, 92);
        Add(details, 42);
        var close = new Button { Text = "关闭", AccessibleName = "关闭", AutoSize = true, MinimumSize = new Size(90, 32) };
        Add(Buttons(options, close));
        CancelButton = close;

        var bar = new StatusStrip
        {
            Dock = DockStyle.Bottom, TabStop = false, AccessibleRole = AccessibleRole.StatusBar,
            AutoSize = false, Height = 28, SizingGrip = false, Padding = new Padding(14, 0, 14, 0)
        };
        bar.Items.Add(status);
        Controls.Add(bar);

        close.Click += (_, _) => Close();
        options.Click += (_, _) => OpenSettings();
        tasks.ItemActivate += async (_, _) => await OpenSelected();
        tasks.SelectedIndexChanged += (_, _) => { if (!syncing) Present(); };
        view.Click += async (_, _) => await ViewDesktop(false);
        assist.Click += async (_, _) => await ViewDesktop(true);
        stop.Click += async (_, _) => await StopTask();
        resume.Click += async (_, _) => await Recover();
        end.Click += async (_, _) => await EndDesktop();
        export.Click += async (_, _) => await Export();
        clear.Click += async (_, _) => await ClearHistory();
        timer.Tick += async (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized) return;
            if (Refreshing) return;
            await RefreshTask(includeDesktop: true);
        };
        Shown += async (_, _) =>
        {
            FitTitle();
            tasks.Select();
            await RefreshTask(force: true);
            if (IsDisposed || !TopLevel) return;
            timer.Start();
            await RefreshResident();
        };
        Disposed += (_, _) => { timer.Dispose(); menu.Dispose(); };
        ActiveControl = tasks;

        void Add(Control control, int percent = 0)
        {
            control.TabIndex = body.RowCount;
            body.RowStyles.Add(percent > 0 ? new RowStyle(SizeType.Percent, percent) : new RowStyle(SizeType.AutoSize));
            body.Controls.Add(control, 0, body.RowCount++);
        }
    }

    // UIA keeps the WinForms rows and columns. MSAA readers need the native list's one-based child IDs.
    private sealed class TaskList : ListView
    {
        private const int ListClient = 1;
        private ListClientObject? client;

        protected override void WndProc(ref Message m)
        {
            const int getObject = 0x003D, clientId = -4;
            // WinForms handles OBJID_CLIENT itself. Route only that request through our application object ID.
            if (m.Msg == getObject && unchecked((int)(long)m.LParam) == clientId) m.LParam = ListClient;
            base.WndProc(ref m);
        }

        protected override AccessibleObject? GetAccessibilityObjectById(int objectId)
        {
            if (objectId != ListClient) return base.GetAccessibilityObjectById(objectId);
            if (client == null || client.Handle != Handle) client = new ListClientObject(this);
            return client;
        }

        private sealed class ListClientObject(TaskList list) : ControlAccessibleObject(list)
        {
            // The native child count also includes the column header.
            public override int GetChildCount() => list.Items.Count;

            // Defer accFocus to the native row ID. The managed default reports the list itself (0).
            public override AccessibleObject? GetFocused() => null;
        }
    }

    private void FitTitle()
    {
        // Leave the other columns at their user-chosen widths. Small windows can scroll horizontally.
        int used = tasks.Columns.Cast<ColumnHeader>().Skip(1).Sum(column => column.Width);
        tasks.Columns[0].Width = Math.Max(LogicalToDeviceUnits(150), tasks.ClientSize.Width - used - 2);
    }

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, TabStop = false, Anchor = AnchorStyles.Left, Margin = new Padding(3, 5, 3, 4)
    };

    private static FlowLayoutPanel Buttons(params Button[] buttons)
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, TabStop = false, Margin = new Padding(0, 3, 0, 3), WrapContents = true
        };
        foreach (var button in buttons)
        {
            button.TabIndex = bar.Controls.Count;
            bar.Controls.Add(button);
        }
        return bar;
    }

    internal void OpenSettings()
    {
        if (IsDisposed || !Enabled) return;
        var origin = ActiveControl;
        settings(this);
        if (IsDisposed) return;
        _ = RefreshTask(force: true);
        if (origin?.CanSelect == true) origin.Select();
        else tasks.Select();
    }

    internal void BringBack(bool openSettings)
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (!Enabled)
        {
            OwnedForms.LastOrDefault(f => f.Visible)?.Activate();
            return;
        }
        Activate();
        if (openSettings) OpenSettings();
        else tasks.Select();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (ActiveControl == tasks && keyData is Keys.Apps or (Keys.Shift | Keys.F10))
        {
            int y = tasks.FocusedItem?.Bounds.Bottom ?? 0;
            var menu = tasks.ContextMenuStrip!;
            menu.Show(tasks, 0, Math.Clamp(y, 0, tasks.ClientSize.Height));
            if (menu.Visible && export.Enabled) export.Select();
            return true;
        }
        if (keyData == Keys.Enter && ActiveControl == tasks)
        {
            _ = OpenSelected();
            return true;
        }
        if (keyData == export.ShortcutKeys) { export.PerformClick(); return true; }
        if (keyData == clear.ShortcutKeys) { clear.PerformClick(); return true; }
        if (keyData == Keys.F5) { _ = RefreshTask(force: true, includeDesktop: true); return true; }
        if ((keyData & Keys.Modifiers) == Keys.Alt)
        {
            Control? target = (keyData & Keys.KeyCode) switch
            {
                Keys.I => tasks, Keys.D => details, Keys.V => view, Keys.K => assist, Keys.S => stop,
                Keys.E => end, Keys.N => resume, Keys.P => options, _ => null
            };
            if (target is Button button) { button.PerformClick(); return true; }
            if (target != null) { target.Select(); return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
