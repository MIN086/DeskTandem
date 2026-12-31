using Anode.Daemon;
using System.Windows.Forms.Automation;

internal static partial class Program
{
    private static void CheckLoginWindow(Panel host, bool saved, bool autoFailed)
    {
        const string user = @"TEST\Local";
        using var form = new LoginWindow(user, saved, autoFailed) { TopLevel = false };
        host.Controls.Add(form);
        form.Visible = true;
        Application.DoEvents();
        var controls = Controls(form).ToList();
        var input = controls.OfType<TextBox>().Single();
        var account = controls.OfType<ComboBox>().Single();
        var remember = controls.OfType<CheckBox>().Single();
        var submit = (Button)form.AcceptButton!;
        var cancel = (Button)form.CancelButton!;
        Require(form.Text == "并肩桌面登录" && form.AccessibilityObject.Name == form.Text &&
            form.ShowInTaskbar && form.ActiveControl == input &&
            input.TextLength == 0 && input.TabStop, "Initial empty password focus");
        Require(account.AccessibleName == "当前 Windows 账户" && account.DropDownStyle == ComboBoxStyle.DropDownList &&
            account.Items.Count == 1 && account.Text == user, "Only the current Windows identity");
        var accessible = input.AccessibilityObject;
        Require(accessible.Role == AccessibleRole.Text && accessible.Name == "Windows 账户密码" &&
            accessible.State.HasFlag(AccessibleStates.Protected) && input.UseSystemPasswordChar &&
            input.MaxLength == SavedLogin.PasswordChars, "Native masked password semantics");
        Require(remember.Checked == saved && remember.AccessibleName == "记住密码", "Consent follows existing login");
        Require(controls.Where(c => c.TabStop).All(c => string.IsNullOrEmpty(c.AccessibleDescription) &&
            string.IsNullOrEmpty(c.AccessibilityObject.Description)), "Login controls have no extra descriptions");
        Require(controls.OfType<Label>().Count(c => c.Text.Length > 0) == (autoFailed ? 3 : 2) &&
            controls.OfType<Label>().Any(c => c.Text.Contains("未能自动登录")) == autoFailed, "Reason appears only after automatic sign-in failed");
        CheckLayout(form);
        Require(submit.AccessibleName == "确定" && cancel.AccessibleName == "取消" &&
            cancel.DialogResult == DialogResult.Cancel && controls.OfType<Label>().All(c => !c.TabStop), "Login actions");
        foreach (char key in "APROC")
            Require(controls.Count(c => Control.IsMnemonic(key, c.Text)) == 1, $"Login mnemonic {key}");
        Require(form.SelectNextControl(input, false, true, true, false) && form.ActiveControl == account &&
            form.SelectNextControl(account, true, true, true, false) && form.ActiveControl == input, "Shift+Tab reviews account");
        Require(form.SelectNextControl(input, true, true, true, false) && form.ActiveControl == remember &&
            form.SelectNextControl(remember, true, true, true, false) && form.ActiveControl == submit, "Tab reaches remember and OK");
        Require(form.SelectNextControl(submit, true, true, true, false) && form.ActiveControl == cancel, "Tab reaches cancel");
        Require(controls.OfType<Label>().All(l => l.LiveSetting == AutomationLiveSetting.Off),
            "Errors are announced once, without a live region");
        submit.PerformClick();
        Require(controls.OfType<Label>().Any(l => l.Text.Contains("账户没有密码")) && form.ActiveControl == input &&
            form.DialogResult == DialogResult.None, "Empty password rejected");
        input.Text = "test-only";
        remember.Checked = false;
        CheckSpace(remember);
        remember.Checked = !saved;
        Require(controls.OfType<Label>().Any(c => c.Text.Contains(saved ? "删除" : "读取") &&
            c.LiveSetting == AutomationLiveSetting.Off && !c.TabStop), "Separate notice only for a changed choice");
        form.Size = form.MinimumSize;
        CheckLayout(form);
        form.Scale(new SizeF(1.5f, 1.5f));
        CheckLayout(form);
        submit.PerformClick();
        Require(form.DialogResult == DialogResult.OK && remember.Checked != saved, "Accept with or without remembering");
        form.Close();

        using var cancelled = new LoginWindow(user, saved, autoFailed) { TopLevel = false };
        host.Controls.Add(cancelled);
        cancelled.Visible = true;
        var otherInput = Controls(cancelled).OfType<TextBox>().Single();
        Controls(cancelled).OfType<CheckBox>().Single().Checked = !saved;
        otherInput.Text = "cancel-test";
        bool cleared = false;
        cancelled.FormClosing += (_, _) => cleared = otherInput.TextLength == 0 && !otherInput.CanUndo;
        ((Button)cancelled.CancelButton!).PerformClick();
        Require(cancelled.DialogResult == DialogResult.Cancel, "Cancel bypasses validation");
        cancelled.Close();
        Require(cleared, "Clear password and undo history on close");
    }
}
