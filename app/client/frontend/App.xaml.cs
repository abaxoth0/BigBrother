using System.Windows;
using BigBrother.Security;
using frontend.Services;

namespace frontend;

public partial class App : System.Windows.Application
{
    private bool _installingUpdate;
    private BackendLifetime? _updateWorkerLifetime;

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (!ElevationHelper.IsAdmin())
        {
            ElevationHelper.TryElevate();
            Shutdown(1);
            return;
        }

        if (e.Args is ["--enable-managed-updates", _] or ["--disable-managed-updates"])
        {
            try
            {
                ManagedUpdates.Configure(e.Args.Length == 2 ? e.Args[1] : null);
                Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                Shutdown(1);
            }
            return;
        }

        AppearanceSettings.Current.Initialize("Client");
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            int? expectedPid = e.Args.Length == 2 && e.Args[0] == "--prepare-update"
                ? int.Parse(e.Args[1], System.Globalization.CultureInfo.InvariantCulture) : null;
            if (!await ClientStartup.StartAsync(
                expectedPid,
                () => Task.Run(ClientUpdates.PendingRecovery),
                ClientUpdates.Launch,
                async pid => { _updateWorkerLifetime = await BackendLifetime.AttachAsync(
                    () => Dispatcher.BeginInvoke(() => Shutdown()), pid); }))
            {
                Shutdown();
                return;
            }
            if (expectedPid != null)
            {
                var progress = new UpdateProgressWindow();
                MainWindow = progress;
                progress.Show();
                _ = PrepareUpdateAsync(progress);
                return;
            }
        }
        catch (Exception error)
        {
            System.Windows.MessageBox.Show(error.Message, "BigBrother", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        ShutdownMode = ShutdownMode.OnLastWindowClose;
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private static bool ConfirmOfflineUpdate(Window owner, string version) =>
        MessageDialog.Show(owner,
            $"Не удалось получить контрольную сумму версии {version}. Возможно, доступ к GitHub или серверу загрузки ограничен.\n\n" +
            "Продолжить эту установку без сверки с GitHub? Клиент всё равно проверит подпись издателя и SHA-256 файла.\n\n" +
            "Выберите «Нет», чтобы остановить обновление.",
            "GitHub недоступен", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;

    public async Task InstallUpdateAsync(ClientUpdate update)
    {
        if (_installingUpdate) return;
        _installingUpdate = true;
        try
        {
            var approval = await UpdateApproval.ReviewAsync(update, ReleaseChecksums.Enabled(server: false),
                ReleaseChecksums.FetchAsync, () => ConfirmOfflineUpdate(MainWindow, update.Version));
            using var ipc = new IpcService();
            if (!await ipc.InstallClientUpdateAsync(System.Text.Json.JsonSerializer.Serialize(approval)))
                throw new System.IO.IOException(ipc.LastError);
            // The installer closes this window only after the worker has staged a valid package.
        }
        finally { _installingUpdate = false; }
    }

    private async Task PrepareUpdateAsync(UpdateProgressWindow progress)
    {
        try
        {
            using var ipc = new IpcService();
            var approved = await ipc.GetApprovedUpdateAsync()
                ?? throw new System.IO.IOException("Нет подтверждённого обновления.");
            var approval = System.Text.Json.JsonSerializer.Deserialize<UpdateApproval>(approved)
                ?? throw new System.IO.IOException("Некорректные сведения об обновлении.");
            var work = await Task.Run(() => ClientUpdates.PrepareAsync(ipc, approval, progress.Report, NetworkShareDialog.ConnectAsync));
            ClientUpdates.Launch(work);
            Shutdown();
        }
        catch (Exception error)
        {
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            progress.Finish("Не удалось подготовить обновление.\n" + error.Message);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _updateWorkerLifetime?.Dispose();
        base.OnExit(e);
    }
}
