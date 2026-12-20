using BigBrother.Security;
using Microsoft.Win32;
using System.IO;
using System.Security.Principal;

namespace frontend.Services;

internal static class ManagedUpdates
{
    private const string Settings = @"SOFTWARE\BigBrother\Updates\Managed";
    private const string TaskName = "BigBrother Client Updates";
    private const string Installer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{23D8A0D8-6A0C-4D53-80D8-050C4CD2C1AB}_is1";

    internal static string? Folder => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + Settings, "Folder", null) as string;
    internal static string? Status => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + Settings, "Status", null) as string;

    private static string InstalledClient()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Installer);
        if (key?.GetValue("InstallLocation") is not string path)
            throw new IOException("Не найден каталог установленного клиента.");
        var exe = UpdateSnapshot.SafePath(path, "GUI/BigBrother Client.exe");
        ClientUpdates.RequireLocal(exe);
        if (!UpdatePlan.Names.Equals(exe, Environment.ProcessPath) || exe.Contains('%') ||
            !exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + "\\",
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("Для автообновлений запустите установленный клиент из Program Files.");
        return exe;
    }

    internal static void Configure(string? folder)
    {
        if (folder == null)
        {
            Registry.LocalMachine.DeleteSubKeyTree(Settings, false);
            UpdateSchedule.Remove(TaskName);
            return;
        }

        var client = InstalledClient();
        folder = PublicationFolder.Validate(folder);
        using var trusted = BigBrother.Security.ReleaseSignature.OpenTrustedKey();
        UpdateSchedule.Register(TaskName, client);
        using var settings = Registry.LocalMachine.CreateSubKey(Settings);
        settings.SetValue("Folder", folder);
        settings.DeleteValue("Status", false);
        settings.DeleteValue("LastAttempt", false);
    }

    internal static void RequireApprovedLocation(ClientUpdate update) =>
        PublicationFolder.RequireMatch(Folder ?? throw new IOException("Автообновления отключены."), update);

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
                await ClientUpdates.ApplyAsync(work, Report);
                bool reboot = ClientUpdates.NeedsRestart(work);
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
