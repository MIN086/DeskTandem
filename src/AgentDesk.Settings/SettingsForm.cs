using System.Windows.Forms.Automation;

namespace AgentDesk.Settings;

// Every change is saved at once, like Windows Settings. Invalid dimensions stay unsaved and are explained in the preview.
internal sealed partial class SettingsForm : Form
{
    private static readonly (int Width, int Height)[] Sizes =
        [(1280, 720), (1366, 768), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160)];

    private readonly string path;
    private readonly TabControl tabs = new()
    {
        AccessibleName = "设置分类", TabIndex = 0, Dock = DockStyle.Fill, Padding = new Point(8, 6), Multiline = true
    };
    private readonly (int Width, int Height, int Scale) primary = DeskSettings.PrimaryDisplay();
    private readonly ComboBox resolution = Choice("分辨率");
    private readonly ComboBox scale = Choice("缩放比例");
    private readonly ComboBox window = Choice("登录后的窗口");
    private readonly NumericUpDown pixelsWide = Number("宽度", 640, 8192, 2);
    private readonly NumericUpDown pixelsHigh = Number("高度", 480, 8192);
    private readonly CheckBox audio = Toggle("在主机播放后台声音", "A");
    private readonly CheckBox clipboard = Toggle("与主机共享剪贴板", "C");
    private readonly ComboBox keep = Choice("任务结束后保留桌面");
    private readonly Button defaults = ActionButton("恢复默认值", "D");
    private readonly TextBox account = Status("登录状态");
    private readonly Func<bool> hasLogin;
    private readonly Button login = ActionButton("重新登录", "L");
    private readonly Button manage = new() { AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(160, 32) };
    private StartupItem[]? blocked;
    private bool loading;
    // Asks a yes/no question with No as the default. Checks replace it to answer without a dialog.
    internal Func<string, string, bool> Confirm;
    private readonly Label preview = new() { AutoSize = true, Dock = DockStyle.Fill, TabStop = false };
    private bool previewInvalid;

    internal SettingsForm(string path,
        Func<Task<bool>>? relogin = null, Func<CancellationToken, Task<AgentStatus[]>>? checkAgents = null,
        Func<AgentClient, bool, CancellationToken, Task>? changeAgent = null, Func<bool>? hasLogin = null,
        Func<AgentClient[], SkillPlace[]>? readSkill = null)
    {
        this.path = path;
        this.hasLogin = hasLogin ?? SavedLogin.Exists;
        Confirm = (text, title) => MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        Text = AccessibleName = ProductNames.Settings;
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 600);
        MinimumSize = new Size(540, 440);

        resolution.Items.Add($"跟随主屏（{primary.Width} × {primary.Height}）");
        foreach (var size in Sizes) resolution.Items.Add($"{size.Width} × {size.Height}");
        resolution.Items.Add("自定义");
        scale.Items.Add($"跟随主屏（{primary.Scale}%）");
        foreach (int value in DeskSettings.Scales) scale.Items.Add($"{value}%");
        foreach (var mode in Enum.GetValues<ViewerMode>()) window.Items.Add(new DeskSettings { Window = mode }.WindowDescription());
        foreach (int minutes in DeskSettings.KeepChoices)
            keep.Items.Add(minutes == 0 ? "不保留，任务结束即注销" : minutes == 60 ? "1 小时" : $"{minutes} 分钟");

        AddAgentsPage(checkAgents, changeAgent, readSkill);
        AddDesktopPage();
        AddLoginPage(relogin);
        Controls.Add(tabs);
        Controls.Add(CreateCloseBar());

        resolution.SelectedIndexChanged += (_, _) => { UpdateSize(); Apply(); };
        foreach (var choice in new[] { scale, window, keep }) choice.SelectedIndexChanged += (_, _) => Apply();
        foreach (var number in new[] { pixelsWide, pixelsHigh }) number.ValueChanged += (_, _) => Apply();
        foreach (var box in new[] { audio, clipboard }) box.CheckedChanged += (_, _) => Apply();
        manage.Click += (_, _) => ManageStartup();
        try
        {
            Populate(DeskSettings.Load(path));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Populate(new());
            Shown += (_, _) => MessageBox.Show(this, ex.Message + "\n当前显示默认值，更改任一设置都会替换原文件。",
                "无法读取设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        ActiveControl = tabs;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is (Keys.Control | Keys.Tab) or (Keys.Control | Keys.Shift | Keys.Tab))
        {
            int step = keyData.HasFlag(Keys.Shift) ? -1 : 1;
            tabs.SelectedIndex = (tabs.SelectedIndex + step + tabs.TabCount) % tabs.TabCount;
            tabs.Focus();
            return true;
        }
        if ((keyData & Keys.Modifiers) == Keys.Alt)
        {
            Control? target = (keyData & Keys.KeyCode) switch
            {
                Keys.X => agentSwitches[0], Keys.Q => agentSwitches[1], Keys.G => agentSwitches[2],
                Keys.T => recheckAgents, Keys.P => repairAgents, Keys.Y => copyConfig,
                Keys.I => installSkill, Keys.E => removeSkill,
                Keys.R => resolution, Keys.W => pixelsWide, Keys.H => pixelsHigh, Keys.Z => scale,
                Keys.V => window, Keys.A => audio, Keys.C => clipboard, Keys.U => keep, Keys.D => defaults,
                Keys.L => login, Keys.M => manage,
                _ => null
            };
            if (target != null)
            {
                ShowPageOf(target);
                if (!target.Enabled) return true;
                target.Select();
                if (target is CheckBox box) box.Checked = !box.Checked;
                else if (target is Button button) button.PerformClick();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ShowPageOf(Control control) => tabs.SelectedTab = tabs.TabPages.Cast<TabPage>().Single(p => p.Contains(control));

    private void AddDesktopPage()
    {
        var page = AddPage(tabs, "桌面");
        AddWide(page, Caption("更改立即保存，下次打开桌面时生效。主屏设置保持不变。"));
        var display = AddGroup(page, "显示");
        AddField(display, "分辨率(&R)", resolution);
        var custom = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty,
            TabStop = false, WrapContents = false
        };
        pixelsWide.TabIndex = 0;
        pixelsHigh.TabIndex = 2;
        var heightLabel = Caption("高度(&H)");
        heightLabel.TabIndex = 1;
        heightLabel.Margin = new Padding(15, 8, 3, 0);
        custom.Controls.AddRange([pixelsWide, heightLabel, pixelsHigh]);
        AddField(display, "宽度(&W)", custom);
        AddField(display, "缩放比例(&Z)", scale);
        preview.Margin = new Padding(3, 8, 3, 4);
        AddWide(display, preview);

        var view = AddGroup(page, "窗口");
        AddField(view, "登录后的窗口(&V)", window);
        AddWide(view, Caption("任务栏窗口可用 Alt+Tab 找回，隐藏后可从系统托盘重新显示。\n协助时按 Ctrl+Alt+G 接管，Ctrl+Alt+F10 释放，Ctrl+Alt+F11 完成。"));

        var share = AddGroup(page, "共享");
        AddWide(share, audio);
        AddWide(share, Caption("主机可以听到子会话的程序声音和读屏语音。"));
        AddWide(share, clipboard);
        AddWide(share, Caption("后台程序可以读取和改写主机剪贴板。"));

        var reuse = AddGroup(page, "复用");
        AddField(reuse, "任务结束后保留桌面(&U)", keep);
        AddWide(reuse, Caption("保留期间的新任务直接使用这个桌面，不用等待登录。\n下一任务能看到上一任务留下的窗口。智能体临时改了分辨率等参数时会重建桌面。"));

        AddWide(page, defaults);
        defaults.Click += (_, _) =>
        {
            if (!Confirm("将本页设置恢复为默认值吗？", "恢复默认值")) return;
            Populate(new DeskSettings { BlockStartup = blocked });
            Apply();
            defaults.Select();
        };
    }

    private void AddLoginPage(Func<Task<bool>>? relogin)
    {
        var page = AddPage(tabs, "登录与启动");
        var sign = AddGroup(page, "账户");
        AddWide(sign, account);
        AddWide(sign, login);
        AddWide(sign, Caption($"重新登录会打开“{ProductNames.Login}”，可在其中选择是否记住密码。"));
        var startup = AddGroup(page, "子会话自启动");
        AddWide(startup, Caption("选择登录子会话时需要跳过的程序。主桌面已运行的程序保持打开。"));
        AddWide(startup, manage);
        AddWide(startup, Caption("若上次异常中断，请在管理窗口恢复原始启动项。"));
        ShowAccount();
        login.Click += async (_, _) =>
        {
            if (relogin == null || !login.Enabled) return;
            login.Enabled = false;
            try
            {
                if (await relogin() && !IsDisposed)
                    MessageBox.Show(this, LoginState() switch
                    {
                        true => "登录成功，已记住密码。",
                        false => "登录成功，未保存密码。",
                        null => "登录成功，暂时无法确认密码是否保存。"
                    }, ProductNames.Name);
            }
            catch (Exception ex)
            {
                if (!IsDisposed) MessageBox.Show(this, ex.Message, "重新登录", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (!IsDisposed) { login.Enabled = true; login.Select(); ShowAccount(); }
            }
        };
    }

    private bool? LoginState()
    {
        try { return hasLogin(); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private void ShowAccount() => ShowStatus(account, LoginState() switch
    {
        true => "本机已记住登录，新建桌面时自动使用。",
        false => "未保存密码，新建桌面时先由 Windows 自动登录，失败时再打开登录窗口。",
        null => "暂时无法读取 Windows 凭据，请稍后重试。"
    });

    private Control CreateCloseBar()
    {
        var close = new Button { TabIndex = 0, Text = "关闭", AccessibleName = "关闭", AutoSize = true, MinimumSize = new Size(92, 32) };
        var bar = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(15, 9, 15, 9), TabStop = false, TabIndex = 1
        };
        bar.Controls.Add(close);
        close.Click += (_, _) => Close();
        CancelButton = close;
        return bar;
    }

    private static TableLayoutPanel Grid()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, TabStop = false, TabIndex = 0 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return grid;
    }

    private static TableLayoutPanel AddPage(TabControl tabs, string title)
    {
        var page = new TabPage(title)
        {
            AccessibleName = title, AutoScroll = true, TabIndex = tabs.TabCount, TabStop = false, BackColor = SystemColors.Window
        };
        var grid = Grid();
        grid.Padding = new Padding(14, 12, 14, 12);
        grid.ForeColor = SystemColors.WindowText;
        page.Controls.Add(grid);
        tabs.TabPages.Add(page);
        return grid;
    }

    // A group box gives screen readers the section name when focus enters it.
    private static TableLayoutPanel AddGroup(TableLayoutPanel page, string title)
    {
        var group = new GroupBox
        {
            Text = title, AccessibleName = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 6), Margin = new Padding(3, 3, 3, 9), TabStop = false
        };
        group.Controls.Add(Grid());
        AddWide(page, group);
        return (TableLayoutPanel)group.Controls[0];
    }

    private void Populate(DeskSettings settings)
    {
        loading = true;
        try
        {
            int preset = Array.IndexOf(Sizes, (settings.Width, settings.Height));
            resolution.SelectedIndex = settings.Width == 0 ? 0 : preset >= 0 ? preset + 1 : Sizes.Length + 1;
            if (resolution.SelectedIndex > Sizes.Length)
            {
                pixelsWide.Value = settings.Width;
                pixelsHigh.Value = settings.Height;
            }
            scale.SelectedIndex = settings.Scale == 0 ? 0 : scale.Items.IndexOf($"{settings.Scale}%");
            keep.SelectedIndex = DeskSettings.KeepChoices.ToList().IndexOf(settings.KeepMinutes);
            window.SelectedIndex = (int)settings.Window;
            audio.Checked = settings.Audio;
            clipboard.Checked = settings.Clipboard;
            SetStartup(settings.BlockStartup);
            UpdateSize();
        }
        finally { loading = false; }
        UpdatePreview();
    }

    private void SetStartup(StartupItem[]? selection)
    {
        blocked = selection;
        manage.AccessibleName = $"子会话自启动管理，已禁止 {blocked?.Length ?? 0} 项";
        manage.Text = manage.AccessibleName + "(&M)…";
    }

    private void ManageStartup()
    {
        try
        {
            while (true)
            {
                using var dialog = new StartupForm(StartupItems.User, blocked);
                var result = dialog.ShowDialog(this);
                if (result == DialogResult.Retry) continue;
                if (result == DialogResult.OK)
                {
                    var previous = blocked;
                    SetStartup(dialog.Selection);
                    if (!Apply()) SetStartup(previous);
                }
                break;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "无法读取启动项", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { manage.Focus(); }
    }

    private void UpdateSize()
    {
        int index = resolution.SelectedIndex;
        pixelsWide.Enabled = pixelsHigh.Enabled = index > Sizes.Length;
        if (pixelsWide.Enabled) return;
        var size = index == 0 ? new DeskSettings().Resolve(primary) :
            new DeskSettings { Width = Sizes[index - 1].Width, Height = Sizes[index - 1].Height };
        bool outer = loading;
        loading = true;
        try
        {
            pixelsWide.Value = size.Width;
            pixelsHigh.Value = size.Height;
        }
        finally { loading = outer; }
    }

    private DeskSettings ReadFields() => new()
    {
        Width = resolution.SelectedIndex == 0 ? 0 : (int)pixelsWide.Value,
        Height = resolution.SelectedIndex == 0 ? 0 : (int)pixelsHigh.Value,
        Scale = scale.SelectedIndex <= 0 ? 0 : DeskSettings.Scales[scale.SelectedIndex - 1],
        Window = window.SelectedIndex < 0 ? ViewerMode.Hidden : (ViewerMode)window.SelectedIndex,
        KeepMinutes = DeskSettings.KeepChoices[Math.Max(keep.SelectedIndex, 0)],
        Audio = audio.Checked, Clipboard = clipboard.Checked, BlockStartup = blocked
    };

    private bool UpdatePreview()
    {
        try
        {
            preview.Text = ReadFields().Resolve(primary).DisplaySummary();
            return true;
        }
        catch (InvalidDataException ex)
        {
            preview.Text = ex.Message + "更改尚未保存。";
            return false;
        }
    }

    // Saves what the form shows. Returns false and keeps the file when a value is invalid or cannot be written.
    private bool Apply()
    {
        if (loading) return true;
        if (!UpdatePreview())
        {
            if (!preview.Visible)
                MessageBox.Show(this, preview.Text, "未能保存设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (!previewInvalid) Announce(preview, preview.Text); // once, since this change is not saved
            previewInvalid = true;
            return false;
        }
        previewInvalid = false;
        try
        {
            ReadFields().Save(path);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "未能保存设置", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    // Status boxes change quietly. Only the result of an action the user is waiting for is announced.
    private static void ShowStatus(TextBox box, string text)
    {
        if (box.Text == text) return;
        box.Text = text;
        box.SelectionStart = 0;
    }

    private void Announce(Control source, string text)
    {
        if (source.Visible && ContainsFocus)
            source.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                AutomationNotificationProcessing.MostRecent, text);
    }

    // The owner-drawn style reports unchecked to readers that query BM_GETCHECK.
    internal static CheckBox Toggle(string name, string? key = null) => new()
    {
        Text = key == null ? name : $"{name}(&{key})", AccessibleName = name, UseMnemonic = key != null,
        AutoSize = true, FlatStyle = FlatStyle.System
    };

    internal static Button ActionButton(string name, string key, string suffix = "") => new()
    {
        Text = $"{name}(&{key}){suffix}", AccessibleName = name, AutoSize = true,
        MinimumSize = new Size(90, 32), Anchor = AnchorStyles.Left
    };

    internal static TextBox Status(string name, int lines = 1) => new()
    {
        ReadOnly = true, AccessibleName = name, Dock = DockStyle.Fill, Multiline = lines > 1,
        ScrollBars = lines > 1 ? ScrollBars.Vertical : ScrollBars.None, Height = lines > 1 ? lines * 18 + 8 : 23
    };

    private static ComboBox Choice(string name) => new()
    {
        AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, IntegralHeight = true
    };

    private static NumericUpDown Number(string name, int min, int max, int step = 1) => new QuietNumber
    {
        AccessibleName = name, Minimum = min, Maximum = max, Increment = step, Width = 88
    };

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, TabStop = false, Margin = new Padding(3, 5, 12, 5)
    };

    private static void AddWide(TableLayoutPanel grid, Control control)
    {
        control.TabIndex = grid.Controls.Count;
        grid.Controls.Add(control, 0, grid.RowCount++);
        grid.SetColumnSpan(control, 2);
    }

    private static void AddField(TableLayoutPanel grid, string text, Control control)
    {
        var label = Caption(text);
        label.TabIndex = grid.Controls.Count;
        control.TabIndex = label.TabIndex + 1;
        grid.Controls.Add(label, 0, grid.RowCount);
        grid.Controls.Add(control, 1, grid.RowCount++);
    }
}
