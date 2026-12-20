using BigBrother.Security;
using frontend.Services;

namespace frontend;

internal sealed class MaintenanceWindow : Form
{
    private readonly FlowLayoutPanel rows = new() {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true
    };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 42, TextAlign = ContentAlignment.MiddleLeft };
    private readonly string install = ClientUpdates.InstallDirectory;
    private bool busy;

    internal MaintenanceWindow()
    {
        Text = "BigBrother Maintenance";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(680, 450);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Padding = new Padding(22);
        AutoScaleMode = AutoScaleMode.Dpi;
        Controls.Add(rows);
        Controls.Add(status);
        FormClosing += (_, e) => e.Cancel = busy;
        Heading("BigBrother Client   " + BuildVersion.Current);
        var update = new Button { Text = "Выбрать обновление (.bbupdate)…", Width = 280, Height = 36 };
        update.Click += async (_, _) => await RunAsync(InstallAsync);
        rows.Controls.Add(update);

        Heading("Настройки компонентов");
        Setting("Фильтрация без связи с сервером", ["Приостановить", "Продолжать"],
            ipc => ipc.ReadOfflinePauseAsync(), (ipc, choice) => ipc.SetFiltrationAutoDisableAsync(choice == 0));
        Setting("Уведомления Windows", ["Включить", "Отключить"],
            ipc => ipc.GetWindowsNotificationsAsync(), (ipc, choice) => ipc.SetWindowsNotificationsAsync(choice == 0));

        var plan = ReadPlan();
        if (plan.Services.Length == 0) return;
        Heading("Службы компонентов");
        foreach (string id in plan.Services)
        {
            var mode = new CompanionManager(install).Inspect(id);
            string[] options = plan.OptionalServices.Contains(id, UpdatePlan.Names)
                ? ["Автозапуск", "Вручную", "Удалить службу"] : ["Автозапуск", "Вручную"];
            var choices = Choice(mode == null ? id + " · не установлена" : id, options, async choice =>
            {
                await Task.Run(() =>
                {
                    using var updateLock = ClientUpdates.LockUpdates();
                    if (ClientUpdates.PendingRecovery() != null || DriverUpdate.Pending)
                        throw new IOException("Сначала завершите обновление.");
                    var manager = new CompanionManager(install);
                    ServiceChanges.Configure(manager, ReadPlan(), id, choice == 2 ? null : choice == 0).Apply(manager);
                });
                return choice == 2 ? id + " · не установлена" : id;
            });
            if (mode != null) choices.SelectedIndex = mode.Automatic ? 0 : 1;
        }
    }

    private UpdatePlan ReadPlan() => UpdatePlan.Read(install, UpdatePayload.InstalledFiles(install));

    private void Heading(string title) => rows.Controls.Add(new Label {
        Text = title, AutoSize = true, Font = new Font(Font.FontFamily, 13, FontStyle.Bold), Margin = new Padding(0, 16, 0, 10)
    });

    private void Setting(string title, string[] options, Func<IpcService, Task<bool?>> read, Func<IpcService, int, Task<bool>> set)
    {
        var choices = Choice(title, options, async choice =>
        {
            using var updateLock = ClientUpdates.LockUpdates();
            using var ipc = new IpcService();
            if (!await set(ipc, choice)) throw new IOException("Не удалось изменить настройку. Проверьте службу клиента.");
            return title;
        });
        Shown += async (_, _) =>
        {
            try
            {
                using var ipc = new IpcService();
                var current = await read(ipc);
                if (!IsDisposed && choices.SelectedIndex < 0 && current.HasValue)
                    choices.SelectedIndex = current.Value ? 0 : 1;
            }
            catch (IOException) { }
        };
    }

    private ComboBox Choice(string title, string[] options, Func<int, Task<string>> change)
    {
        var row = new FlowLayoutPanel { Width = 600, Height = 38 };
        var label = new Label { Text = title, Width = 268, Height = 32, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        var choices = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180, Margin = new Padding(3, 7, 3, 3) };
        choices.Items.AddRange(options);
        var apply = new Button { Text = "Применить", Width = 112, Height = 32, Enabled = false };
        choices.SelectionChangeCommitted += (_, _) => apply.Enabled = choices.SelectedIndex >= 0;
        apply.Click += async (_, _) => await RunAsync(async () =>
        {
            label.Text = await change(choices.SelectedIndex);
            status.Text = "Сохранено. " + choices.Text;
            apply.Enabled = false;
        });
        row.Controls.AddRange([label, choices, apply]);
        rows.Controls.Add(row);
        return choices;
    }

    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        rows.Enabled = false;
        status.Text = "";
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "Отменено."; }
        catch (Exception error)
        {
            status.Text = "";
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = false; rows.Enabled = true; }
    }

    private async Task InstallAsync()
    {
        using var picker = new OpenFileDialog { Filter = "Обновление BigBrother (*.bbupdate)|*.bbupdate" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        status.Text = "Проверка подписи…";
        var work = await ClientUpdates.PrepareBundleAsync(picker.FileName, line => status.Text = line, async update =>
        {
            if (!Confirm($"Установить BigBrother {update.Version}? Приложения клиента будут закрыты."))
                throw new OperationCanceledException();
            return await UpdateApproval.ReviewAsync(update, ReleaseChecksums.Enabled(server: false), ReleaseChecksums.FetchAsync,
                () => Confirm("GitHub недоступен. Продолжить без сверки с GitHub только в этот раз? Подпись издателя обязательна."));
        });
        ClientUpdates.Launch(work);
        busy = false;
        Close();
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo,
        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
}
