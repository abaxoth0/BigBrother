using BigBrother.Security;
using Microsoft.Win32;
using System.IO;
using System.Security.Principal;

namespace frontend.Services;

internal static partial class ManagedUpdates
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
        var exe = UpdateSnapshot.SafePath(path, ClientUpdates.MaintenancePath);
        ClientUpdates.RequireLocal(exe);
        if (!UpdatePlan.Names.Equals(exe, UpdateSnapshot.SafePath(ClientUpdates.InstallDirectory, ClientUpdates.MaintenancePath)) ||
            !File.Exists(exe) || exe.Contains('%') ||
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
}
