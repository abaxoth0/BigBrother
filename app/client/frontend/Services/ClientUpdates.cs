using Microsoft.Win32;
using BigBrother.Security;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
    public string? EngineHash { get; set; }
    public string? DriverHash { get; set; }
    public string? SourceVersion { get; set; }
    public bool Managed { get; set; }
    public GitHubReview? GitHub { get; set; }
    public int ParentPid { get; set; }
    public ClientUpdate Update { get; set; } = null!;
    public UpdateSnapshot? Snapshot { get; set; }
}

public static partial class ClientUpdates
{
    internal const string InstallerPath = "Installer/BigBrother Installer.exe";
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

    private static void ReclaimFinishedUpdates(string install)
    {
        try
        {
            using var updateLock = LockUpdates();
            if (DriverUpdate.Pending) return;
            foreach (var work in Directory.EnumerateDirectories(Root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(work), "N", out _) || !File.Exists(Journal(work))) continue;
                try
                {
                    AssertPrivate(work, true);
                    AssertPrivate(Journal(work), false);
                    UpdateCleanup.Reclaim(work, install, File.ReadAllBytes(Journal(work)));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    Trace.TraceWarning("Update cleanup deferred for {0}: {1}", work, error.Message);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Update cleanup deferred: {0}", error.Message);
        }
    }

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
        ReclaimFinishedUpdates(install);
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
        return await StageAsync(update, approval, progress, authenticate, managed);
    }

    internal static async Task<string> StageAsync(ClientUpdate update, UpdateApproval approval, Action<string> progress,
        Func<string, Task> authenticate, bool managed)
    {
        RequireAdmin();
        RequireLocal(InstallDirectory);
        update.Validate();
        VerifyRelease(update, InstallDirectory);
        if (!approval.Package.SamePackage(update)) throw new IOException("The approved package changed.");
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
            var source = UpdateSnapshot.SafePath(InstallDirectory, InstallerPath);
            var target = Path.Combine(runner, Path.GetFileName(source));
            using (var input = File.OpenRead(source))
            using (var output = CreatePrivateFile(target))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            PrivateFile(target);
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
        ReadTransaction(work);
        var executable = Path.Combine(work, "runner", Path.GetFileName(InstallerPath));
        RequireLocal(executable);
        AssertPrivate(executable, false);
        _ = Process.Start(new ProcessStartInfo(executable) {
            UseShellExecute = !managed, Verb = managed ? "" : "runas", Arguments = $"--{(managed ? "apply-managed-update" : "apply-update")} \"{work}\"", WorkingDirectory = work
        }) ?? throw new IOException("Could not start the elevated updater.");
    }

    internal const string RestartMessage = "Для завершения замены драйвера перезагрузите компьютер.";

    internal static FileStream LockUpdates()
    {
        RequireAdmin();
        PrivateDirectory(Root);
        var path = Path.Combine(Root, "update.lock");
        RequireLocal(path);
        if (!File.Exists(path)) CreatePrivateFile(path).Dispose();
        AssertPrivate(path, false);
        return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static UpdateTransaction ReadTransaction(string work)
    {
        RequireAdmin();
        if (!Guid.TryParseExact(Path.GetFileName(work), "N", out _) ||
            !UpdatePlan.Names.Equals(Path.GetDirectoryName(work), Root))
            throw new IOException("Invalid update staging directory.");
        AssertPrivate(Root, true);
        AssertPrivate(work, true);
        AssertPrivate(Journal(work), false);
        var transaction = JsonSerializer.Deserialize<UpdateTransaction>(File.ReadAllBytes(Journal(work)))
            ?? throw new IOException("Missing update transaction.");
        RequireLocal(transaction.Install);
        transaction.Update.Validate();
        return transaction;
    }
}
