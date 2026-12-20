using Microsoft.Win32;
using BigBrother.Security;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace frontend.Services;

public sealed class UpdateTransaction
{
    public string Install { get; set; } = "";
    public string Phase { get; set; } = "downloaded";
    public bool WasRunning { get; set; }
    public bool FirewallWasRunning { get; set; }
    public bool WebProxyWasRunning { get; set; }
    public ServiceChanges? Companions { get; set; }
    public string[]? Executables { get; set; }
    public string? DriverHash { get; set; }
    public string? SourceVersion { get; set; }
    public bool Managed { get; set; }
    public GitHubReview? GitHub { get; set; }
    public int ParentPid { get; set; }
    public ClientUpdate Update { get; set; } = null!;
    public UpdateSnapshot? Snapshot { get; set; }
}

public static class ClientUpdates
{
    private const string PrivateAcl = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BigBrotherClientUpdates");
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string root);
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivilege { public uint Count; public uint Low; public int High; public uint Attributes; }
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, bool disable,
        ref TokenPrivilege privileges, uint length, IntPtr previous, IntPtr returned);

    public static void RequireLocal(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 3 || full[1] != ':' || full[2] != '\\' || GetDriveType(full[..3]) != 3)
            throw new IOException("Updates must run from a local fixed disk.");
        UpdateSnapshot.RejectLinks(full);
    }

    private static void RequireAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Administrator rights are required to update.");
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x28, out var token))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            if (!LookupPrivilegeValue(null, "SeRestorePrivilege", out var luid))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var privileges = new TokenPrivilege { Count = 1, Low = (uint)luid, High = (int)(luid >> 32), Attributes = 2 };
            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new UnauthorizedAccessException("Cannot enable the privilege needed to restore file ownership.");
        }
    }

    private static void PrivateDirectory(string path)
    {
        RequireLocal(path);
        if (Directory.Exists(path)) AssertPrivate(path, true);
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(PrivateAcl);
        var directory = new DirectoryInfo(path);
        directory.Create(security);
        directory.SetAccessControl(security);
    }

    private static void AssertPrivate(string path, bool directory, bool requireProtected = true)
    {
        RequireLocal(path);
        FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is not ("S-1-5-18" or "S-1-5-32-544"))
            throw new IOException("The update staging owner is not SYSTEM or Administrators.");
        var trustedAllow = false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Value is not ("S-1-5-18" or "S-1-5-32-544"))
                throw new IOException("The update staging DACL allows an untrusted principal.");
            if (rule.AccessControlType == AccessControlType.Allow) trustedAllow = true;
        }
        if (!trustedAllow || (requireProtected && !security.AreAccessRulesProtected))
            throw new IOException("The update staging DACL is missing or inherits permissions.");
    }

    private static FileStream CreatePrivateFile(string path)
    {
        RequireLocal(path);
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)");
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl,
            FileShare.None, 65536, FileOptions.WriteThrough, security);
    }

    private static void PrivateFile(string path)
    {
        RequireLocal(path);
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)");
        new FileInfo(path).SetAccessControl(security);
    }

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

    internal static string InstallDirectory => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    public static string InstalledVersion => BuildVersion.Current;

    public static async Task<ClientUpdate?> CheckAsync(IpcService ipc)
    {
        var json = await ipc.GetClientUpdateAsync();
        if (string.IsNullOrEmpty(json)) return null;
        var update = JsonSerializer.Deserialize<ClientUpdate>(json) ?? throw new IOException("Отсутствуют сведения об обновлении.");
        update.Validate();
        VerifyRelease(update, InstallDirectory);
        return update;
    }

    private static void VerifyRelease(ClientUpdate update, string installDirectory)
    {
        if (update.File != $"BigBrother-{update.Version}-Client-Update.exe")
            throw new IOException("Expected a signed client update payload.");
        using var key = ReleaseSignature.OpenTrustedKey(installDirectory);
        ReleaseSignature.Verify(key, update.Version, update.File, update.Size, update.Sha256, update.Signature);
    }

    private static string Journal(string work) => Path.Combine(work, "transaction.json");

    public static string? PendingRecovery() => PendingRecovery(false);

    private static string? PendingRecovery(bool preparing)
    {
        RequireAdmin();
        PrivateDirectory(Root);
        const string uninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{23D8A0D8-6A0C-4D53-80D8-050C4CD2C1AB}_is1";
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var setup = machine.OpenSubKey(uninstallKey);
        var install = Path.TrimEndingDirectorySeparator(InstallDirectory);
        var completed = setup?.GetValue("InstallLocation") is string location &&
            string.Equals(Path.TrimEndingDirectorySeparator(location), install, StringComparison.OrdinalIgnoreCase)
            ? setup.GetValue("PreviousUpdateTransactions") as string : null;
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            RequireLocal(directory);
            var journal = Journal(directory);
            if (!System.IO.File.Exists(journal)) continue;
            RequireLocal(journal);
            AssertPrivate(directory, true);
            AssertPrivate(journal, false);
            var contents = System.IO.File.ReadAllBytes(journal);
            if (ClientStartup.SupersededBySetup(Path.GetFileName(directory), contents, completed)) continue;
            using var stream = new MemoryStream(contents);
            var transaction = JsonSerializer.Deserialize<UpdateTransaction>(stream);
            if (transaction?.Phase == "awaiting-reboot" && DriverUpdate.Waiting(directory))
            {
                if (preparing) throw new IOException(RestartMessage);
                continue;
            }
            if (transaction?.Phase is ("backing-up" or "applying" or "restoring" or "awaiting-reboot" or "legacy-backup" or "legacy-setup") &&
                string.Equals(Path.TrimEndingDirectorySeparator(transaction.Install), install, StringComparison.OrdinalIgnoreCase))
                return directory;
        }
        return null;
    }

    internal static async Task<string> PrepareAsync(IpcService ipc, UpdateApproval approval, Action<string> progress, Func<string, Task> authenticate, bool managed = false)
    {
        RequireAdmin();
        RequireLocal(InstallDirectory);
        var approved = approval.Package ?? throw new IOException("Нет подтверждённого пакета.");
        approved.Validate();
        var update = await CheckAsync(ipc);
        if (update == null || !approved.SamePackage(update))
            throw new IOException("Обновление на сервере изменилось. Проверьте обновления ещё раз.");
        if (!update.IsNewerThan(InstalledVersion)) throw new IOException("Установлена актуальная версия.");
        GitHubReview.RequireMatch(approval.GitHub, update, ReleaseChecksums.Enabled(server: false), managed);
        if (managed) ManagedUpdates.RequireApprovedLocation(update);
        if (PendingRecovery(true) != null) throw new IOException("Сначала необходимо восстановить прерванное обновление. Перезапустите клиент.");
        PrivateDirectory(Root);
        var work = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        PrivateDirectory(work);
        try
        {
            var package = Path.Combine(work, "package.exe");
            progress("Загрузка обновления…");
            await using (var input = await NetworkShareAccess.ReadAsync(update.Location,
                () => new FileStream(update.Location, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true), authenticate))
            await using (var output = CreatePrivateFile(package))
            {
                var buffer = new byte[65536];
                while (output.Length < update.Size)
                {
                    var count = await input.ReadAsync(buffer);
                    if (count == 0 || output.Length + count > update.Size)
                        throw new IOException("Invalid update download length.");
                    await output.WriteAsync(buffer.AsMemory(0, count));
                    progress($"Загрузка обновления: {output.Length * 100 / update.Size}%");
                }
                if (input.ReadByte() != -1) throw new IOException("Invalid update download length.");
                output.Flush(true);
            }
            if (UpdateSnapshot.Hash(package) != update.Sha256) throw new IOException("Update SHA-256 mismatch.");
            PrivateFile(package);
            var runner = Path.Combine(work, "runner");
            PrivateDirectory(runner);
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
            {
                RequireLocal(file);
                using (var input = System.IO.File.OpenRead(file))
                using (var output = CreatePrivateFile(Path.Combine(runner, Path.GetFileName(file))))
                { input.CopyTo(output); output.Flush(true); }
                PrivateFile(Path.Combine(runner, Path.GetFileName(file)));
            }
            UpdateSnapshot.WriteJson(Journal(work), new UpdateTransaction {
                Install = InstallDirectory, Update = update, ParentPid = Environment.ProcessId,
                SourceVersion = InstalledVersion, Managed = managed, GitHub = approval.GitHub
            }, CreatePrivateFile);
            return work;
        }
        catch
        {
            Directory.Delete(work, true);
            throw;
        }
    }

    public static void Launch(string work) => Launch(work, false);

    internal static void Launch(string work, bool managed)
    {
        RequireAdmin();
        RequireLocal(work);
        var executable = Path.Combine(work, "runner", "BigBrother Client.exe");
        RequireLocal(executable);
        AssertPrivate(executable, false);
        _ = Process.Start(new ProcessStartInfo(executable) {
            UseShellExecute = !managed, Verb = managed ? "" : "runas", Arguments = $"--{(managed ? "apply-managed-update" : "apply-update")} \"{work}\"", WorkingDirectory = work
        }) ?? throw new IOException("Could not start the elevated updater.");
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

    private static void RestoreServiceState(ServiceController service, bool running)
    {
        service.Refresh();
        if (running && service.Status == ServiceControllerStatus.Running) return;
        StopService(service);
        if (running) { service.Start(); WaitForService(service, ServiceControllerStatus.Running); }
    }

    internal const string RestartMessage = "Для завершения замены драйвера перезагрузите компьютер.";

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

    internal static bool NeedsRestart(string work) => DriverUpdate.Waiting(work) &&
        JsonSerializer.Deserialize<UpdateTransaction>(File.ReadAllBytes(Journal(work)))?.Phase == "awaiting-reboot";

    public static async Task ApplyAsync(string work, Action<string> progress)
    {
        RequireAdmin();
        RequireLocal(Environment.ProcessPath!);
        RequireLocal(work);
        if (!string.Equals(Path.GetDirectoryName(work), Root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid update staging directory.");
        PrivateDirectory(Root);
        PrivateDirectory(work);
        var lockPath = Path.Combine(Root, "update.lock");
        RequireLocal(lockPath);
        if (!System.IO.File.Exists(lockPath)) CreatePrivateFile(lockPath).Dispose();
        AssertPrivate(lockPath, false);
        using var updateLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { await ApplyTransactionAsync(work, progress); }
        catch
        {
            var transaction = JsonSerializer.Deserialize<UpdateTransaction>(System.IO.File.ReadAllText(Journal(work)));
            if (transaction?.Phase == "downloaded")
            {
                transaction.Phase = "failed";
                UpdateSnapshot.WriteJson(Journal(work), transaction, CreatePrivateFile);
            }
            throw;
        }
    }

    private static async Task ApplyTransactionAsync(string work, Action<string> progress)
    {
        var transaction = JsonSerializer.Deserialize<UpdateTransaction>(System.IO.File.ReadAllText(Journal(work)))
            ?? throw new IOException("Missing update transaction.");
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
        AssertPrivate(Journal(work), false);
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
            bool starting = justStarted || service.Status != ServiceControllerStatus.Running;
            await UpdateServiceState.ReconcileAsync(transaction.WasRunning, transaction.FirewallWasRunning,
                running => RestoreServiceState(service, running), WaitForBackend, async running =>
                {
                    if (!transaction.WasRunning)
                    {
                        StopService(firewall);
                        return;
                    }
                    // Shipped backends publish SCM_RUNNING before starting the firewall.
                    if (starting && !running && firewall.StartType != ServiceStartMode.Disabled)
                    {
                        try { WaitForService(firewall, ServiceControllerStatus.Running); }
                        catch (System.ServiceProcess.TimeoutException) { }
                    }
                    using var ipc = new IpcService();
                    if (!await ipc.ControlFirewallAsync(running ? "start" : "stop"))
                        throw new IOException("Could not restore the firewall state.");
                },
                () => {
                    service.Refresh();
                    firewall.Refresh();
                    return (service.Status, firewall.Status) ==
                        (transaction.WasRunning ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped,
                        transaction.WasRunning && transaction.FirewallWasRunning ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped);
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
        if (DriverUpdate.Pending) throw new IOException(RestartMessage);
        var versionFile = UpdateSnapshot.SafePath(transaction.Install, "client-version.txt");
        var sourceVersion = File.ReadAllText(versionFile).Trim();
        if (transaction.Managed) ManagedUpdates.RequireApprovedLocation(transaction.Update);
        if ((transaction.SourceVersion != null && sourceVersion != transaction.SourceVersion) ||
            !transaction.Update.IsNewerThan(sourceVersion))
            throw new IOException("The installation changed after this update was prepared.");
        var package = Path.Combine(work, "package.exe");
        RequireLocal(package);
        VerifyRelease(transaction.Update, transaction.Install);
        using var verifiedPackage = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (verifiedPackage.Length != transaction.Update.Size ||
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(verifiedPackage)) != transaction.Update.Sha256)
            throw new IOException("Update package verification failed.");
        GitHubReview.RequireMatch(transaction.GitHub, transaction.Update,
            ReleaseChecksums.Enabled(server: false), transaction.Managed);
        var payload = Path.Combine(work, "payload");
        PrivateDirectory(payload);
        var temporary = Path.Combine(work, "temp");
        PrivateDirectory(temporary);
        progress("Подготовка обновления…");
        using (var extraction = Process.Start(new ProcessStartInfo(package) {
            UseShellExecute = false, WorkingDirectory = work,
            Environment = { ["TEMP"] = temporary, ["TMP"] = temporary },
            Arguments = $"/EXTRACTONLY=1 /PAYLOADFORMAT=2 /DIR=\"{payload}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=\"{Path.Combine(work, "extract.log")}\""
        }) ?? throw new IOException("Could not extract the update."))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try { await extraction.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { extraction.Kill(true); extraction.WaitForExit(); throw new IOException("Update extraction timed out."); }
            if (extraction.ExitCode != 0) throw new IOException("Update extraction failed: " + extraction.ExitCode);
        }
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
        updatePayload.ValidateDestination(transaction.Install);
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
            service.Start();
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
