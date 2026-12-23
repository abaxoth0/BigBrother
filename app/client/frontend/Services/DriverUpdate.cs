using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace frontend.Services;

internal static class DriverUpdate
{
    private const string BootMarker = @"SOFTWARE\BigBrother\Updates\PendingRestart";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    internal static string StagedPath(string install, string work)
    {
        var id = Guid.ParseExact(Path.GetFileName(work), "N");
        return UpdateSnapshot.SafePath(install, UpdatePayload.Driver + ".bbupdate-" + id.ToString("N"));
    }

    internal static bool Pending => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + BootMarker, "Transaction", null) != null;

    internal static bool Waiting(string work)
    {
        using var marker = Registry.LocalMachine.OpenSubKey(BootMarker);
        return marker?.GetValue("Transaction") as string == Path.GetFileName(work);
    }

    internal static void Schedule(string install, string work, string hash)
    {
        var path = StagedPath(install, work);
        if (UpdateSnapshot.Hash(path) != hash) throw new IOException("Staged driver hash mismatch.");
        using var marker = Registry.LocalMachine.CreateSubKey(BootMarker, true, RegistryOptions.Volatile);
        marker.SetValue("Transaction", Path.GetFileName(work));
        const uint replaceExisting = 1, delayUntilReboot = 4;
        if (!MoveFileEx(path, UpdateSnapshot.SafePath(install, UpdatePayload.Driver), replaceExisting | delayUntilReboot))
        {
            var error = Marshal.GetLastWin32Error();
            marker.DeleteValue("Transaction");
            throw new Win32Exception(error);
        }
    }
}
