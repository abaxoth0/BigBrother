using Microsoft.Win32;
using System.Security.Principal;
using System.Windows;

namespace frontend;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (!HasServerAccess())
        {
            MessageBox.Show("Для управления сервером нужна учётная запись из локальной группы BigBrother Operators. " +
                "Если вас уже добавили в группу, выйдите из Windows и войдите снова.",
                "BigBrother — нет доступа", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }
        AppearanceSettings.Current.Initialize("Server");
        base.OnStartup(e);
    }

    private static bool HasServerAccess()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        if (principal.IsInRole(WindowsBuiltInRole.Administrator)) return true;
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SOFTWARE\BigBrother\Server");
            return key?.GetValue("OperatorsSID") is string sid && principal.IsInRole(new SecurityIdentifier(sid));
        }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
