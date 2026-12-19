namespace AgentDesk.Settings;

internal sealed class StartupForm : Form
{
    internal StartupItem[]? Selection { get; private set; }

    internal StartupForm(StartupItems items, StartupItem[]? selected)
    {
        Text = "子会话自启动管理";
        StartPosition = FormStartPosition.CenterParent;
        ShowIcon = false;
        MinimizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(580, 440);
        MinimumSize = new Size(480, 320);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, TabIndex = 0, TabStop = false, AutoScroll = true,
            Padding = new Padding(15), BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, TabIndex = 1, TabStop = false,
            FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12, 8, 12, 8)
        };
        Controls.Add(body);
        Controls.Add(bar);
        var cancel = new Button
        {
            Text = "取消", AccessibleName = "取消", AutoSize = true, MinimumSize = new Size(92, 32),
            DialogResult = DialogResult.Cancel, TabIndex = 1
        };
        bar.Controls.Add(cancel);
        CancelButton = cancel;

        if (File.Exists(items.Journal))
        {
            Hint("发现临时启动项。子会话运行时请等待结束。\n中断后可立即恢复原始入口，保留其他软件的修改和删除。");
            var recover = new Button
            {
                Text = "立即恢复原始启动项(&B)", AccessibleName = "立即恢复原始启动项",
                TabIndex = 1, AutoSize = true, MinimumSize = new Size(160, 32)
            };
            recover.Click += (_, _) =>
            {
                try
                {
                    StartupFilter.Recover(items);
                    DialogResult = DialogResult.Retry;
                    Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "未能恢复启动项", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            Add(recover);
            ActiveControl = recover;
            return;
        }

        Hint("确认目标子会话后，跳过勾选的启动项。\n用上下方向键选择，空格勾选或取消，按确定立即保存。");
        var available = items.List();
        var outdated = (selected ?? []).Except(available).ToArray();
        static bool Same(StartupItem a, StartupItem b) =>
            a.Shortcut == b.Shortcut && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        // One tab stop for any number of entries.
        var list = new CheckList
        {
            View = View.Details, CheckBoxes = true, HeaderStyle = ColumnHeaderStyle.None, FullRowSelect = true,
            MultiSelect = false, HideSelection = false, Dock = DockStyle.Fill, AccessibleName = "禁止自启动的程序",
            AccessibleRole = AccessibleRole.List, // Details view would otherwise be announced as a table.
            MinimumSize = new Size(0, 96), Margin = new Padding(3, 0, 3, 10), Font = new Font("Microsoft YaHei UI", 9F)
        };
        list.Columns.Add("启动项");
        list.Resize += (_, _) => list.Columns[0].Width = Math.Max(list.ClientSize.Width, 100);
        ListViewItem? attention = null;
        // A changed entry shares one unchecked row with its current version; checking it confirms the new target.
        foreach (var item in available.Concat(outdated.Where(o => !available.Any(a => Same(a, o)))))
        {
            bool missing = !available.Contains(item), changed = !missing && outdated.Any(o => Same(o, item));
            var row = list.Items.Add(item.Label + (missing ? "（已失效，请取消）" : changed ? "（入口已变更，请重新确认）" : ""));
            row.Checked = selected?.Contains(item) == true;
            row.Tag = item;
            if (missing || changed) attention ??= row;
        }
        if (list.Items.Count == 0) Hint("未发现可管理的当前用户启动项。");
        else
        {
            Add(new Label { Text = "禁止自启动的程序(&L)：", AutoSize = true, Margin = new Padding(3, 0, 3, 4) });
            Add(list, fill: true);
            var first = attention ?? list.Items[0];
            // Item focus needs the native list, which exists by Load.
            Load += (_, _) =>
            {
                first.Selected = first.Focused = true;
                first.EnsureVisible();
            };
        }
        Hint("子会话运行期间临时替换勾选的启动入口，结束后恢复。\n不关闭已运行的程序。其他入口仍可能启动同一程序。");
        var ok = new Button
        {
            Text = "确定(&O)", AccessibleName = "确定", AutoSize = true, MinimumSize = new Size(92, 32), TabIndex = 0
        };
        ok.Click += (_, _) =>
        {
            var rows = list.CheckedItems.Cast<ListViewItem>().ToArray();
            var chosen = rows.Select(r => (StartupItem)r.Tag!).ToArray();
            if (rows.FirstOrDefault(r => !available.Contains((StartupItem)r.Tag!)) is { } stale)
            {
                MessageBox.Show(this, "请取消已失效的启动项。", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                list.Focus();
                stale.Selected = stale.Focused = true;
                return;
            }
            Selection = chosen.Length == 0 ? null : chosen;
            DialogResult = DialogResult.OK;
            Close();
        };
        bar.Controls.Add(ok);
        AcceptButton = ok;
        ActiveControl = list.Items.Count > 0 ? list : ok;

        void Hint(string message) => Add(new Label { Text = message, AutoSize = true, Margin = new Padding(3, 6, 3, 10) });

        void Add(Control control, bool fill = false)
        {
            control.TabIndex = body.Controls.Count;
            body.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            body.Controls.Add(control, 0, body.RowCount++);
        }
    }

    // Over MSAA the WinForms list drops each check state, and CheckedListBox adds a "True"/"False" value that
    // screen readers read. The system's own MSAA list reports both correctly. UIA stays with WinForms, whose
    // items expose a toggle state; the system's UIA sees only an unnamed pane for this window class.
    private sealed class CheckList : ListView
    {
        protected override void WndProc(ref Message m)
        {
            const int getObject = 0x003D, client = -4;
            if (m.Msg == getObject && unchecked((int)(long)m.LParam) == client) DefWndProc(ref m);
            else base.WndProc(ref m);
        }
    }
}
