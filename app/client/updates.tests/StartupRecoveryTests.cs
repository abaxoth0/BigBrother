using frontend.Services;

internal static class StartupRecoveryTests
{
    public static async Task RunAsync()
    {
        const string id = "af4672ba8c4d4daf98f0adafbf845770";
        var journal = "{\"Phase\":\"legacy-setup\"}"u8.ToArray();
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(journal));
        var receipt = id + "=" + digest + "\n";
        if (!ClientStartup.SupersededBySetup(id, journal, receipt) ||
            ClientStartup.SupersededBySetup("another-transaction", journal, receipt) ||
            ClientStartup.SupersededBySetup(id, "changed after setup"u8.ToArray(), receipt) ||
            ClientStartup.SupersededBySetup(id, journal, null))
            throw new Exception("Full Setup did not supersede exactly its pre-existing journals.");

        var checkedRecovery = new TaskCompletionSource<string?>();
        bool attached = false;
        string? launched = null;
        var startup = ClientStartup.StartAsync(null, () => checkedRecovery.Task,
            work => launched = work, _ => {
                attached = true;
                throw new IOException("Backend executable is damaged.");
            });
        if (attached || launched != null || startup.IsCompleted)
            throw new Exception("Startup did not wait for the recovery check.");
        checkedRecovery.SetResult("pending-rollback");
        if (await startup || attached || launched != "pending-rollback")
            throw new Exception("Recovery requires the damaged backend or opens the normal frontend.");

        try
        {
            await ClientStartup.StartAsync(null, () => Task.FromResult<string?>("pending-rollback"),
                _ => throw new IOException("Could not launch recovery."),
                _ => { attached = true; return Task.CompletedTask; });
            throw new Exception("Failed recovery launch was ignored.");
        }
        catch (IOException) { }
        if (attached) throw new Exception("Backend started after a failed recovery launch.");

        launched = null;
        if (!await ClientStartup.StartAsync(null, () => Task.FromResult<string?>(null),
                work => launched = work, _ => {
                    attached = true;
                    throw new IOException("Service is stopped, missing or cannot start.");
                }) || attached || launched != null)
            throw new Exception("Normal startup requires or starts the backend.");

        if (!await ClientStartup.StartAsync(1234,
                () => throw new Exception("Update worker must not launch recovery."),
                _ => throw new Exception("Update worker must not launch recovery."),
                pid => {
                    if (pid != 1234) throw new Exception("Wrong worker backend PID.");
                    attached = true;
                    return Task.CompletedTask;
                }) || !attached)
            throw new Exception("Update worker did not attach to its owning backend.");
        try
        {
            await ClientStartup.StartAsync(1234, () => Task.FromResult<string?>(null), _ => { },
                _ => throw new IOException("Owning backend stopped."));
            throw new Exception("Update worker ignored its unavailable backend.");
        }
        catch (IOException) { }
        string[] components = ["BigBrother Client Daemon.exe", "BigBrother Firewall.exe", "BigBrother Web Proxy.exe",
            "BigBrother Process Monitor.exe", UpdateServiceState.FirewallWorker, UpdateServiceState.ProxyWorker];
        UpdateServiceState.RequireWorkers(components);
        foreach (var missing in components)
        {
            try
            {
                UpdateServiceState.RequireWorkers(components.Where(name => name != missing));
                throw new Exception("An incomplete controller migration was accepted.");
            }
            catch (IOException) { }
        }
        if (!UpdateServiceState.StartArguments(true, false).SequenceEqual(["--firewall-stopped"]) ||
            UpdateServiceState.StartArguments(false, false).Length != 0 ||
            UpdateServiceState.StartArguments(true, true).Length != 0)
            throw new Exception("Incompatible service arguments during update or rollback.");
        if (!UpdateServiceState.ControllerRunning(true, true, false) ||
            UpdateServiceState.ControllerRunning(false, true, false) ||
            UpdateServiceState.ControllerRunning(true, false, true))
            throw new Exception("Controller recovery confused a paused worker with a stopped service.");
        foreach (var (backendWanted, firewallWanted) in new[] { (true, false), (true, true), (false, false) })
        {
            bool backend = false, firewall = false, startupCompleted = false;
            await UpdateServiceState.ReconcileAsync(backendWanted, firewallWanted,
                running => backend = running,
                () => {
                    if (!backend) throw new Exception("Recovery awaited a stopped service.");
                    firewall = true;
                    startupCompleted = true;
                    return Task.CompletedTask;
                },
                running => {
                    if (backend && !startupCompleted) throw new Exception("Recovery raced backend startup.");
                    firewall = running;
                    return Task.CompletedTask;
                },
                () => backend == backendWanted && firewall == firewallWanted);
        }
        try
        {
            await UpdateServiceState.ReconcileAsync(true, false, _ => {}, () => Task.CompletedTask, _ => Task.CompletedTask, () => false);
            throw new Exception("Recovery marked an unconfirmed service state as restored.");
        }
        catch (IOException) { }
        Console.WriteLine("PASS: offline frontend startup without service access, interrupted-update recovery and update-worker lifetime enforcement.");
    }
}
