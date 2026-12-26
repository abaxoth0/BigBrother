using System.IO;

namespace frontend.Services;

internal static class UpdateServiceState
{
    internal const string FirewallWorker = "BigBrother Firewall Worker.exe";
    internal const string ProxyWorker = "BigBrother Web Proxy Worker.exe";

    internal static string[] StartArguments(bool supervised, bool firewall) =>
        supervised && !firewall ? ["--firewall-stopped"] : [];

    internal static bool ControllerRunning(bool supervised, bool backend, bool firewall) =>
        backend && (supervised || firewall);

    internal static void RequireWorkers(IEnumerable<string> inventory)
    {
        var files = inventory.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!files.IsSupersetOf([FirewallWorker, ProxyWorker, "BigBrother Process Monitor.exe",
                "BigBrother Firewall.exe", "BigBrother Web Proxy.exe", "BigBrother Client Daemon.exe"]))
            throw new IOException("Incomplete client controller or worker inventory.");
    }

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
