using System.IO;

namespace frontend.Services;

internal static class UpdateServiceState
{
    internal static async Task ReconcileAsync(bool backendRunning, bool firewallRunning,
        Action<bool> setBackend, Func<Task> waitForBackend, Func<bool, Task> setFirewall, Func<bool> matchesSavedState)
    {
        setBackend(backendRunning);
        if (backendRunning) await waitForBackend();
        await setFirewall(backendRunning && firewallRunning);
        if (!matchesSavedState())
            throw new IOException("Windows did not restore the saved client service states.");
    }
}
