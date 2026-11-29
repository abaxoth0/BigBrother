using System.Diagnostics;
using System.IO;
using System.ServiceProcess;

namespace frontend.Services;

public static partial class ClientUpdates
{
    private static async Task ApplySetupAsync(string work, UpdateTransaction transaction, Action<string> progress)
    {
        if (transaction.Phase is not ("downloaded" or "legacy-backup" or "legacy-setup"))
            throw new IOException("Эта операция обновления уже завершена.");

        BridgeSetup.RequirePublishedName(transaction.Update);
        if (!transaction.Update.IsNewerThan(InstalledVersion))
            throw new IOException("Опубликованная версия должна быть новее установленной.");
        var package = Path.Combine(work, "package.exe");
        AssertPrivate(package, false);
        using var packageLock = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        BridgeSetup.RequireContent(packageLock, transaction.Update);
        var info = FileVersionInfo.GetVersionInfo(package);
        BridgeSetup.RequireIdentity(info.ProductName, info.FileDescription, info.ProductVersion, transaction.Update.Version);

        void Save(string phase)
        {
            transaction.Phase = phase;
            UpdateSnapshot.WriteJson(Journal(work), transaction, CreatePrivateFile);
        }

        if (transaction.Phase == "legacy-setup")
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(package)))
            {
                using (process)
                {
                    try
                    {
                        if (string.Equals(process.MainModule?.FileName, package, StringComparison.OrdinalIgnoreCase))
                            await process.WaitForExitAsync();
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                }
            }
        }

        var gui = UpdateSnapshot.SafePath(transaction.Install, Path.Combine("GUI", "BigBrother Client.exe"));
        if (File.Exists(gui) && Version.TryParse(FileVersionInfo.GetVersionInfo(gui).ProductVersion, out var current) &&
            current > Version.Parse(transaction.Update.Version))
        {
            Save("superseded");
            throw new IOException("На компьютере уже установлена более новая версия.");
        }

        if (transaction.Phase == "downloaded")
        {
            if (!File.Exists(gui)) throw new IOException("Исполняемый файл установленного клиента не найден.");
            if (transaction.ParentPid != 0)
            {
                try
                {
                    using var parent = Process.GetProcessById(transaction.ParentPid);
                    if (string.Equals(parent.MainModule?.FileName, gui, StringComparison.OrdinalIgnoreCase) &&
                        !parent.WaitForExit(30000))
                        throw new IOException("Закройте окно клиента перед установкой.");
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }

            using var firewall = new ServiceController("BigBrother Firewall");
            transaction.WasRunning = firewall.Status != ServiceControllerStatus.Stopped;
            transaction.StartMode = firewall.StartType;
            Save("legacy-backup");
        }

        var backup = Path.Combine(work, "backup");
        if (transaction.Phase == "legacy-backup")
        {
            progress("Создание резервной копии…");
            using var firewall = new ServiceController("BigBrother Firewall");
            try
            {
                StopService(firewall);
                CloseInstalledProcesses(transaction.Install);
                if (Directory.Exists(backup))
                {
                    AssertPrivate(backup, true);
                    Directory.Delete(backup, true);
                }
                PrivateDirectory(backup);
                transaction.Snapshot = UpdateSnapshot.Capture(transaction.Install, backup, ReadSecurity,
                    PrivateDirectory, CreatePrivateFile);
                transaction.Snapshot.Verify(transaction.Install, backup);
                Save("legacy-setup");
            }
            catch
            {
                RestoreServiceState(firewall, transaction.WasRunning);
                Save("failed");
                throw;
            }
        }

        var log = Path.Combine(work, "setup.log");
        var privateTemp = Path.Combine(work, "temp");
        PrivateDirectory(privateTemp);
        progress("Переход на новую версию BigBrother Client…");
        try
        {
            var start = new ProcessStartInfo(package) { WorkingDirectory = work, UseShellExecute = false };
            start.Environment["TEMP"] = privateTemp;
            start.Environment["TMP"] = privateTemp;
            foreach (var arg in new[] { "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                "/DIR=" + transaction.Install, "/LOG=" + log,
                "/TASKS=" + BridgeSetup.Tasks(transaction.StartMode, transaction.WasRunning) })
                start.ArgumentList.Add(arg);

            using var setup = Process.Start(start) ?? throw new IOException("Не удалось запустить Client Setup.");
            await setup.WaitForExitAsync();
            if (setup.ExitCode != 0)
                throw new IOException("Client Setup завершился с кодом " + setup.ExitCode + ".");
            if (File.ReadAllText(UpdateSnapshot.SafePath(transaction.Install, "client-version.txt")).Trim() != transaction.Update.Version ||
                FileVersionInfo.GetVersionInfo(gui).ProductVersion != transaction.Update.Version)
                throw new IOException("Установленная версия клиента не соответствует пакету.");

            if (transaction.StartMode == ServiceStartMode.Disabled)
            {
                foreach (var name in new[] { "BigBrother Client", "BigBrother Firewall" })
                {
                    var change = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) {
                        UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "config", name, "start=", "disabled" }
                    };
                    using var sc = Process.Start(change) ?? throw new IOException("Не удалось восстановить тип запуска службы.");
                    await sc.WaitForExitAsync();
                    if (sc.ExitCode != 0) throw new IOException("Не удалось восстановить тип запуска службы " + name + ".");
                }
            }
            Save("complete");
        }
        catch (Exception error)
        {
            throw new IOException($"{error.Message}\nЖурнал: {log}\nПовторно откройте клиент для восстановления. " +
                $"Если клиент не запускается, выполните от имени администратора:\n\"{Environment.ProcessPath}\" --apply-update \"{work}\"", error);
        }
    }
}
