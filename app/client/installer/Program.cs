using frontend.Services;
using System.Text;

namespace frontend;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--execute-v1", var work])
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                ClientUpdates.ApplyTransactionAsync(work, Console.WriteLine).GetAwaiter().GetResult();
                return ClientUpdates.NeedsRestart(work) ? 3010 : 0;
            }
            if (args is ["--managed-update"] or ["--apply-managed-update", _])
                return ManagedUpdates.RunAsync(args.Length == 2 ? args[1] : null).GetAwaiter().GetResult();

            if (args is ["--install-components"] or ["--remove-components"])
            {
                using var updateLock = ClientUpdates.LockUpdates();
                new CompanionManager(ClientUpdates.InstallDirectory).Setup(args[0] == "--remove-components");
                return 0;
            }
            if (args is ["--disable-managed-updates"])
            {
                ManagedUpdates.Configure(null);
                return 0;
            }

            ApplicationConfiguration.Initialize();
            if (args is ["--apply-update", var transaction])
                return RunProgress(transaction);
            if (args.Length != 0) return 1;
            if (ClientUpdates.PendingRecovery() is string recovery)
                ClientUpdates.Launch(recovery);
            else
                Application.Run(new InstallerWindow());
            return 0;
        }
        catch (Exception error)
        {
            if (args.Length == 0) MessageBox.Show(error.Message, "BigBrother", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else if (args is ["--execute-v1", _]) EngineOutput.WriteFailure(Console.Out, error);
            else Console.WriteLine(error.Message);
            return 1;
        }
    }

    private static int RunProgress(string work)
    {
        using var window = new Form {
            Text = "Обновление BigBrother", StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(520, 118), Padding = new Padding(20), ControlBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.Dpi
        };
        InstallerTheme.Apply(window);
        var status = new Label { Dock = DockStyle.Fill, Text = "Проверка обновления…" };
        window.Controls.Add(status);
        window.Controls.Add(new ProgressBar { Dock = DockStyle.Bottom, Style = ProgressBarStyle.Marquee });
        int exit = 1;
        window.Shown += async (_, _) =>
        {
            try
            {
                bool reboot = await ClientUpdates.BootstrapAsync(work, line => status.Text = line);
                MessageBox.Show(window, reboot ? ClientUpdates.RestartMessage : "Операция завершена. Клиент можно открыть снова.",
                    window.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                exit = reboot ? 3010 : 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(window, error.Message, window.Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            window.Close();
        };
        Application.Run(window);
        return exit;
    }
}
