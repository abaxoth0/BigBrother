using BigBrother.Security;
using Microsoft.Win32;
using System.IO;
using System.Security.Principal;

namespace frontend.Services;

internal static partial class ManagedUpdates
{
    private static void Report(string message)
    {
        using var settings = Registry.LocalMachine.OpenSubKey(Settings, true);
        settings?.SetValue("Status", $"{DateTime.Now:g}  {message}");
    }

    internal static async Task<int> RunAsync(string? work)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem || Folder == null) return 1;
            if (work != null)
            {
                bool reboot = await ClientUpdates.BootstrapAsync(work, Report);
                Report(reboot ? ClientUpdates.RestartMessage : "Операция завершена.");
                return reboot ? 3010 : 0;
            }
            InstalledClient();
            var recovery = ClientUpdates.PendingRecovery();
            if (recovery != null)
            {
                ClientUpdates.Launch(recovery, true);
                return 0;
            }
            if (DriverUpdate.Pending)
            {
                Report(ClientUpdates.RestartMessage);
                return 3010;
            }
            using var ipc = new IpcService();
            var update = await ClientUpdates.CheckAsync(ipc);
            if (update == null || !update.IsNewerThan(ClientUpdates.InstalledVersion))
            {
                Report("Новых обновлений нет.");
                return 0;
            }
            RequireApprovedLocation(update);
            using var settings = Registry.LocalMachine.OpenSubKey(Settings, true)!;
            if (settings.GetValue("LastAttempt") as string == update.Sha256) return 1;
            var approval = await UpdateApproval.ReviewAsync(update, ReleaseChecksums.Enabled(server: false),
                ReleaseChecksums.FetchAsync);
            var staged = await ClientUpdates.PrepareAsync(ipc, approval, Report,
                _ => throw new IOException("Нет доступа к общей папке от имени компьютера."), true);
            settings.SetValue("LastAttempt", update.Sha256);
            ClientUpdates.Launch(staged, true);
            return 0;
        }
        catch (Exception ex)
        {
            Report("Ошибка обновления: " + ex.Message);
            return 1;
        }
    }
}
