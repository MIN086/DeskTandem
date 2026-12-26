using System.Diagnostics;
using Microsoft.VisualBasic.ApplicationServices;

namespace AgentDesk.Settings;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var running = new Mutex(false, ProductNames.InUse);
        if (Uninstall.InProgress) return 1;
        if (args is ["--startup", var token])
        {
            try
            {
                using var self = Process.GetCurrentProcess();
                var start = StartupFilter.ResolveLaunch(StartupItems.User, token, self.SessionId);
                if (start != null) Process.Start(start)?.Dispose();
                return 0;
            }
            catch (Exception) { return 1; }
        }
        if (args is not ([] or ["--settings"])) return 2;
        ApplicationConfiguration.Initialize();
        new DesktopApplication().Run(args);
        return 0;
    }

    // Opening the tray commands again should restore the same selection and any settings dialog.
    private sealed class DesktopApplication : WindowsFormsApplicationBase
    {
        internal DesktopApplication() => IsSingleInstance = true;

        protected override void OnCreateMainForm()
        {
            _ = Task.Run(() =>
            {
                // A packaged client that creates this folder first gets a private copy nobody else can see.
                Directory.CreateDirectory(DeskSettings.DataDirectory);
                SessionLogs.Clean(DeskSettings.DataDirectory);
            });
            var form = new TaskForm(DeskSettings.FilePath, new McpTasks(), ShowSettings,
                () => RunCommand("mcp-recover"), () => ResidentControl.Request("status"), ResidentControl.Stop,
                global::Program.ShowViewer);
            MainForm = form;
            if (CommandLineArgs.Contains("--settings")) form.Shown += (_, _) => form.BeginInvoke(form.OpenSettings);
        }

        protected override void OnStartupNextInstance(StartupNextInstanceEventArgs e)
        {
            base.OnStartupNextInstance(e);
            if (MainForm is TaskForm form) form.BringBack(e.CommandLine.Contains("--settings"));
        }

        private static void ShowSettings(Form owner)
        {
            using var form = new SettingsForm(DeskSettings.FilePath, relogin: () => RunCommand("login"),
                checkAgents: AgentClients.Check, changeAgent: AgentClients.Change, readSkill: AgentSkill.Read);
            form.ShowDialog(owner);
        }
    }

    private static async Task<bool> RunCommand(string command)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ProductNames.CommandFile))
        {
            ArgumentList = { command }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        using var desktop = Process.Start(info) ?? throw new InvalidOperationException($"找不到 {ProductNames.CommandFile}。");
        await SavedLogin.PassForegroundTo(desktop).ConfigureAwait(false);
        string error = await desktop.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await desktop.WaitForExitAsync().ConfigureAwait(false);
        if (desktop.ExitCode == SavedLogin.Cancelled) return false;
        if (desktop.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "请检查桌面连接。" : error);
        return true;
    }
}
