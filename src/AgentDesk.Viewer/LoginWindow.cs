using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows.Forms.Automation;

namespace Anode.Daemon;

internal sealed class LoginWindow : Form
{
    private readonly TextBox password = new()
    {
        UseSystemPasswordChar = true, MaxLength = SavedLogin.PasswordChars, AccessibleName = "Windows 账户密码",
        Dock = DockStyle.Top, TabIndex = 3
    };
    private readonly CheckBox remember = new()
    {
        Text = "记住密码(&R)", AccessibleName = "记住密码", FlatStyle = FlatStyle.System,
        AutoSize = true, TabIndex = 4
    };
    private readonly Label error = new()
    {
        Dock = DockStyle.Top, AutoSize = true, TabStop = false, TabIndex = 6
    };
    private readonly string noPassword;
    private SecureString? accepted;

    internal LoginWindow(string account, bool hasSaved, bool autoFailed)
    {
        Text = AccessibleName = ProductNames.Login;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        ShowIcon = false;
        MinimizeBox = MaximizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(450, autoFailed ? 344 : 300);
        MinimumSize = new Size(400, 330);
        var panel = new TableLayoutPanel
        {
            ColumnCount = 1, Dock = DockStyle.Fill, Padding = new Padding(16, 14, 16, 8),
            TabStop = false, TabIndex = 0, AutoScroll = true
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        noPassword = autoFailed ? "请输入 Windows 账户密码。如果账户没有密码，请按“取消”后重试，或先在 Windows 设置中添加密码。"
            : "请输入 Windows 账户密码。如果账户没有密码，请按“取消”，新建桌面时会自动登录。";
        var reason = Note("Windows 未能自动登录，请输入账户密码。用 PIN 登录 Windows 时通常需要这一步，PIN 不能代替密码。", 0);
        if (autoFailed) panel.Controls.Add(reason);
        panel.Controls.Add(Note("当前 Windows 账户(&A)", 0));
        panel.Controls.Add(new ComboBox
        {
            AccessibleName = "当前 Windows 账户", DropDownStyle = ComboBoxStyle.DropDownList,
            Items = { account }, SelectedIndex = 0, Dock = DockStyle.Top, TabIndex = 1
        });
        panel.Controls.Add(Note("Windows 账户密码(&P)", 2));
        panel.Controls.Add(password);
        remember.Checked = hasSaved;
        panel.Controls.Add(remember);
        var change = Note("", 5);
        remember.CheckedChanged += (_, _) => change.Text = remember.Checked == hasSaved ? ""
            : hasSaved ? "登录成功后将删除已保存的密码。" : "同一账户下的其他程序也可能读取保存的密码。";
        panel.Controls.Add(change);
        panel.Controls.Add(error);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true, TabStop = false, TabIndex = 1, Dock = DockStyle.Bottom, Padding = new Padding(14, 6, 14, 12)
        };
        var submit = ActionButton("确定", "O", 0);
        var cancel = ActionButton("取消", "C", 1);
        submit.Click += (_, _) => Submit();
        cancel.DialogResult = DialogResult.Cancel;
        actions.Controls.AddRange([submit, cancel]);
        Controls.Add(panel);
        Controls.Add(actions);
        AcceptButton = submit;
        CancelButton = cancel;
        ActiveControl = password;
        Shown += (_, _) =>
        {
            if (TopLevel) Activate();
            password.Focus();
            if (autoFailed) Announce(reason);
        };
        FormClosing += (_, _) =>
        {
            password.Clear();
            password.ClearUndo();
        };
    }

    private static Label Note(string text, int order) => new()
    {
        Text = text, AutoSize = true, Dock = DockStyle.Top, TabIndex = order, TabStop = false, Margin = new Padding(3, 6, 3, 3)
    };

    private static Button ActionButton(string label, string key, int order) => new()
    {
        Text = $"{label}(&{key})", AccessibleName = label, TabIndex = order, AutoSize = true,
        FlatStyle = FlatStyle.System, MinimumSize = new Size(104, 34)
    };

    // One notification per error. A live region on the label would read the same text a second time.
    private void Explain(Control field, string message)
    {
        error.Text = message;
        field.Select();
        Announce(error);
    }

    private static void Announce(Label label) => label.AccessibilityObject.RaiseAutomationNotification(
        AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, label.Text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetWindowText(nint window, char* buffer, int capacity);

    private unsafe void Submit()
    {
        // Read only our own EDIT into a wipeable buffer instead of creating a managed Text string.
        char* buffer = stackalloc char[SavedLogin.PasswordChars + 2];
        try
        {
            int length = GetWindowText(password.Handle, buffer, SavedLogin.PasswordChars + 2);
            if (length is <= 0 or > SavedLogin.PasswordChars) Explain(password, noPassword);
            else
            {
                accepted = new SecureString(buffer, length);
                accepted.MakeReadOnly();
                DialogResult = DialogResult.OK;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(buffer, (SavedLogin.PasswordChars + 2) * sizeof(char)));
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    internal static SecureString Prompt(bool hasSaved, bool autoFailed, Action<bool> opened, out bool remember)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var dialog = new LoginWindow(user.Name, hasSaved, autoFailed);
        dialog.Shown += (_, _) => opened(GetForegroundWindow() == dialog.Handle && dialog.password.Focused);
        if (dialog.ShowDialog() != DialogResult.OK || dialog.accepted == null) throw new OperationCanceledException();
        remember = dialog.remember.Checked;
        var result = dialog.accepted;
        dialog.accepted = null;
        return result;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) accepted?.Dispose();
        base.Dispose(disposing);
    }
}
