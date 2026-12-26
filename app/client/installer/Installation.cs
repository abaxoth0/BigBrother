using Microsoft.Win32;
using BigBrother.Security;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.ServiceProcess;

namespace frontend.Services;

public static partial class ClientUpdates
{
    private static string ReadSecurity(string path, bool directory) => directory
        ? new DirectoryInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group)
        : new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group);

    private static void RestoreSecurity(string path, bool directory, string descriptor)
    {
        if (directory)
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm(descriptor);
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetSecurityDescriptorSddlForm(descriptor);
            new FileInfo(path).SetAccessControl(security);
        }
    }

    private static void WaitForService(ServiceController service, ServiceControllerStatus status)
        => service.WaitForStatus(status, TimeSpan.FromSeconds(45));

    private static void StopService(ServiceController service)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        WaitForService(service, ServiceControllerStatus.Stopped);
    }

    private static void RestoreServiceState(ServiceController service, bool running, params string[] args)
    {
        service.Refresh();
        if (running && service.Status == ServiceControllerStatus.Running) return;
        StopService(service);
        if (running)
        {
            service.Start(args);
            WaitForService(service, ServiceControllerStatus.Running);
        }
    }

    private static void CloseInstalledProcesses(UpdateTransaction transaction)
    {
        var executables = transaction.Executables ?? UpdatePayload.Executables(
            UpdatePayload.InstalledFiles(transaction.Install).Keys, []);
        var paths = executables.Select(name => UpdateSnapshot.SafePath(transaction.Install, name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in paths.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    string? path;
                    try { path = process.MainModule?.FileName; }
                    catch (System.ComponentModel.Win32Exception) { continue; }
                    if (path == null || !paths.Contains(Path.GetFullPath(path))) continue;
                    process.CloseMainWindow();
                    if (!process.WaitForExit(30000)) throw new IOException($"Close {name} before updating.");
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    internal static async Task ApplyTransactionAsync(string work, Action<string> progress)
    {
        using var updateLock = LockUpdates();
        var transaction = ReadTransaction(work);
        if (transaction.EngineHash == null || !UpdatePlan.Names.Equals(Environment.ProcessPath, EnginePath(work)) ||
            UpdateSnapshot.Hash(EnginePath(work)) != transaction.EngineHash || BuildVersion.Current != transaction.Update.Version)
            throw new IOException("Wrong update engine for this transaction.");
        transaction.Update.Validate();
        RequireLocal(transaction.Install);
        if ((Root + "\\").StartsWith(transaction.Install.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
            (transaction.Install + "\\").StartsWith(Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Installation and update staging directories must not overlap.");
        if (transaction.Phase == "downloaded" && !System.IO.File.Exists(Path.Combine(transaction.Install, "BigBrother Firewall.exe")))
            throw new IOException("The client installation is missing.");
        var backup = Path.Combine(work, "backup");
        var companions = new CompanionManager(transaction.Install);
        using var service = new ServiceController("BigBrother Client");
        using var firewall = new ServiceController("BigBrother Firewall");
        using var proxyKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BigBrother Web Proxy");
        using var webProxy = proxyKey == null ? null : new ServiceController("BigBrother Web Proxy");

        void Save() => UpdateSnapshot.WriteJson(Journal(work), transaction, CreatePrivateFile);
        async Task WaitForBackend()
        {
            using var ipc = new IpcService();
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(90))
            {
                var status = await ipc.GetStatusAsync();
                service.Refresh();
                if (status.IsConnected && service.Status == ServiceControllerStatus.Running) return;
                await Task.Delay(1000);
            }
            throw new IOException("The client backend did not become ready.");
        }

        async Task RestoreServices(bool justStarted = false)
        {
            service.Refresh();
            bool supervised = UpdatePayload.InstalledFiles(transaction.Install).ContainsKey(UpdateServiceState.FirewallWorker);
            bool starting = justStarted || service.Status != ServiceControllerStatus.Running;
            await UpdateServiceState.ReconcileAsync(transaction.WasRunning, transaction.FirewallWasRunning,
                running => RestoreServiceState(service, running,
                    UpdateServiceState.StartArguments(supervised, transaction.FirewallWasRunning)),
                WaitForBackend, async running =>
                {
                    if (!transaction.WasRunning)
                    {
                        StopService(firewall);
                        return;
                    }
                    // Shipped backends publish SCM_RUNNING before starting the firewall.
                    if (!supervised && starting && !running && firewall.StartType != ServiceStartMode.Disabled)
                    {
                        try { WaitForService(firewall, ServiceControllerStatus.Running); }
                        catch (System.ServiceProcess.TimeoutException) { }
                    }
                    using var ipc = new IpcService();
                    if (!await ipc.ControlFirewallAsync(running ? "start" : "stop"))
                        throw new IOException("Could not restore the firewall state.");
                    if (supervised)
                    {
                        var status = await ipc.GetStatusAsync();
                        if (!status.IsConnected || (status.DaemonStatus == "RUNNING") != running ||
                            await ipc.GetFirewallRequestedAsync() != running)
                            throw new IOException("The firewall worker did not reach its saved state.");
                    }
                },
                () => {
                    service.Refresh();
                    firewall.Refresh();
                    return (service.Status, firewall.Status) ==
                        (transaction.WasRunning ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped,
                        UpdateServiceState.ControllerRunning(supervised, transaction.WasRunning, transaction.FirewallWasRunning)
                            ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped);
                });
            if (webProxy != null) RestoreServiceState(webProxy, transaction.WebProxyWasRunning);
        }

        async Task Restore()
        {
            if (transaction.Snapshot == null) throw new IOException("Missing update backup.");
            progress("Восстановление предыдущей версии…");
            transaction.Phase = "restoring";
            Save();
            if (webProxy != null) StopService(webProxy);
            StopService(service);
            StopService(firewall);
            transaction.Companions?.Stop(companions, true);
            CloseInstalledProcesses(transaction);
            transaction.Snapshot.Restore(transaction.Install, backup, RestoreSecurity, CreatePrivateFile);
            await RestoreServices();
            transaction.Companions?.Reconcile(companions, true);
            transaction.Phase = "restored";
            Save();
        }
        if (transaction.Phase == "awaiting-reboot")
        {
            if (DriverUpdate.Waiting(work)) return;
            var driver = UpdateSnapshot.SafePath(transaction.Install, UpdatePayload.Driver);
            if (!File.Exists(driver) || UpdateSnapshot.Hash(driver) != transaction.DriverHash)
            {
                await Restore();
                throw new IOException("Windows did not replace the driver. The previous installation was restored.");
            }
            await RestoreServices();
            transaction.Companions?.Reconcile(companions, false);
            transaction.Phase = "complete";
            Save();
            return;
        }
        if (transaction.Phase == "backing-up")
        {
            await RestoreServices();
            transaction.Companions?.Reconcile(companions, true);
            transaction.Phase = "restored";
            Save();
            return;
        }
        if (transaction.Phase is "applying" or "restoring") { await Restore(); return; }
        if (transaction.Phase != "downloaded") throw new IOException("This update transaction has already finished.");
        using var package = CheckPackage(transaction, work);
        var sourceVersion = transaction.SourceVersion!;
        var payload = Path.Combine(work, "payload");
        var updatePayload = UpdatePayload.Read(payload, transaction.Update.Version, (path, directory) =>
        {
            AssertPrivate(path, directory, false);
            if (directory)
            {
                var security = new DirectorySecurity();
                security.SetSecurityDescriptorSddlForm(PrivateAcl);
                new DirectoryInfo(path).SetAccessControl(security);
            }
            else PrivateFile(path);
        });
        UpdateServiceState.RequireWorkers(updatePayload.NamesInPackage);
        updatePayload.ValidateDestination(transaction.Install);
        if (!updatePayload.NamesInPackage.Contains(InstallerPath, UpdatePlan.Names))
            throw new IOException("The release is missing BigBrother Installer.");
        using (var nextKey = ReleaseSignature.LoadTrustedKey(null, payload))
        {
            var update = transaction.Update;
            ReleaseSignature.Verify(nextKey, update.Version, update.File, update.Size, update.Sha256, update.Signature);
        }
        var installed = UpdatePayload.InstalledFiles(transaction.Install);
        var plan = updatePayload.Plan;
        transaction.Companions = ServiceChanges.Capture(companions, UpdatePlan.Read(transaction.Install, installed), plan);
        transaction.Executables = UpdatePayload.Executables(installed.Keys, updatePayload.NamesInPackage);
        if (transaction.ParentPid != 0)
        {
            try
            {
                using var parent = Process.GetProcessById(transaction.ParentPid);
                if (!parent.WaitForExit(30000)) throw new IOException("Close the client before updating.");
            }
            catch (ArgumentException) { }
        }
        service.Refresh();
        transaction.WebProxyWasRunning = webProxy != null && webProxy.Status != ServiceControllerStatus.Stopped;
        transaction.WasRunning = service.Status != ServiceControllerStatus.Stopped;
        firewall.Refresh();
        transaction.FirewallWasRunning = firewall.Status != ServiceControllerStatus.Stopped;
        if (transaction.WasRunning && installed.ContainsKey(UpdateServiceState.FirewallWorker))
        {
            using var ipc = new IpcService();
            transaction.FirewallWasRunning = await ipc.GetFirewallRequestedAsync();
        }
        try
        {
            progress("Создание резервной копии…");
            transaction.Phase = "backing-up";
            Save();
            if (webProxy != null) StopService(webProxy);
            StopService(service);
            StopService(firewall);
            transaction.Companions.Stop(companions, false);
            CloseInstalledProcesses(transaction);
            PrivateDirectory(backup);
            transaction.Snapshot = UpdateSnapshot.Capture(transaction.Install, backup, ReadSecurity, PrivateDirectory, CreatePrivateFile);
            transaction.Snapshot.Verify(transaction.Install, backup);
            updatePayload.ValidateDestination(transaction.Install);
            updatePayload.RecordAddedPaths(transaction.Snapshot);
            transaction.DriverHash = updatePayload.ReplacementDriver(transaction.Snapshot);
            var staged = transaction.DriverHash == null ? null : DriverUpdate.StagedPath(transaction.Install, work);
            if (staged != null && File.Exists(staged)) throw new IOException("Driver staging path already exists.");
            transaction.Phase = "applying";
            Save();
            progress("Установка обновления…");
            updatePayload.Install(transaction.Install, transaction.Snapshot, CreatePrivateFile, (path, previous) =>
            {
                if (previous != null) RestoreSecurity(path, false, previous.Security);
                else
                {
                    var security = new FileSecurity();
                    security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)");
                    new FileInfo(path).SetAccessControl(security);
                }
            }, staged);
            plan.Migrate(transaction.Install, sourceVersion, transaction.Update.Version, (path, text) =>
            {
                var previous = ReadSecurity(path, false);
                var input = Path.Combine(work, "config.new");
                using (var stream = CreatePrivateFile(input))
                {
                    stream.Write(System.Text.Encoding.Latin1.GetBytes(text));
                    stream.Flush(true);
                }
                UpdateSnapshot.Replace(input, path, CreatePrivateFile, tmp => RestoreSecurity(tmp, false, previous));
                File.Delete(input);
            });
            progress("Проверка запуска…");
            if (UpdateSnapshot.Hash(UpdateSnapshot.SafePath(transaction.Install, InstallerPath)) != transaction.EngineHash)
                throw new IOException("The installed copy of BigBrother Installer failed verification.");
            service.Start(UpdateServiceState.StartArguments(true, transaction.FirewallWasRunning));
            WaitForService(service, ServiceControllerStatus.Running);
            if (!transaction.WasRunning) await WaitForBackend();
            await RestoreServices(justStarted: true);
            transaction.Companions.Reconcile(companions, false);
            if (transaction.DriverHash != null)
            {
                transaction.Phase = "awaiting-reboot";
                Save();
                DriverUpdate.Schedule(transaction.Install, work, transaction.DriverHash);
                return;
            }
            transaction.Phase = "complete";
            Save();
        }
        catch (Exception failure)
        {
            if (transaction.Phase is "applying" or "restoring" or "complete" or "awaiting-reboot")
            {
                try { await Restore(); }
                catch (Exception restoreFailure) { throw new IOException($"Update failed: {failure.Message}\nRecovery remains pending: {restoreFailure.Message}\nBackup: {backup}"); }
                throw new IOException("Update failed; the previous installation was restored.\n" + failure.Message);
            }
            await RestoreServices();
            transaction.Companions?.Reconcile(companions, true);
            transaction.Phase = "restored";
            Save();
            throw;
        }
    }
}
