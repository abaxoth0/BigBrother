using BigBrother.Security;
using frontend.Services;
using Microsoft.Win32;
using System.ServiceProcess;
using static frontend.InstallerTheme;

namespace frontend;

internal sealed class InstallerWindow : Form
{
    private readonly FlowLayoutPanel rows = new() {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true
    };
    private readonly Label status = Caption("", 0, 0, 690, 46);
    private readonly string install = ClientUpdates.InstallDirectory;
    private readonly List<Func<Task<bool>>> readers = [];
    private bool busy;

    internal InstallerWindow()
    {
        SuspendLayout();
        Text = "BigBrother Installer";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Apply(this);
        Padding = new Padding(24, 12, 8, 8);
        status.Dock = DockStyle.Bottom;
        Controls.Add(rows);
        Controls.Add(status);
        FormClosing += (_, e) => e.Cancel = busy;

        var header = Row(86);
        header.Controls.Add(Caption("BigBrother Client", 0, 4, 400, 40, 19));
        header.Controls.Add(Caption("Версия " + BuildVersion.Current, 1, 44, 390, 26));
        var update = ActionButton("Выбрать обновление…", primary: true);
        update.SetBounds(488, 18, 218, 40);
        update.Click += async (_, _) => await RunAsync(InstallAsync);
        header.Controls.Add(update);

        var settings = Heading("Настройки компонентов");
        var refresh = ActionButton("Обновить");
        refresh.SetBounds(596, 10, 110, 32);
        refresh.Click += async (_, _) => await RunAsync(RefreshSettingsAsync);
        settings.Controls.Add(refresh);
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\BigBrother\WebProxy", "Enabled", 0) is int mode && mode != 0)
        {
            var proxy = Row(76, true);
            proxy.Controls.Add(Caption("Фильтрация сайтов", 16, 10, 330, 28, 11));
            proxy.Controls.Add(Caption("Режим можно изменить в программе установки клиента.", 16, 38, 470, 26));
            proxy.Controls.Add(Caption("HTTPS-прокси", 511, 20, 180, 36, 11));
        }
        else
        {
            Setting("Фильтрация сайтов", "Проверка видимых имён без расшифровки HTTPS",
                ["По имени и IP", "Только по IP"], ipc => ipc.ReadWebInspectionAsync(), SetInspectionAsync,
                "Другие сайты на том же IP могут быть доступны");
        }
        Setting("Без связи с сервером", "Фильтрация при потере соединения",
            ["Приостановить", "Продолжать"], ipc => ipc.ReadOfflinePauseAsync(),
            (ipc, enabled) => ipc.SetFiltrationAutoDisableAsync(enabled));
        Setting("Уведомления Windows", "Оповещения клиента на рабочем столе",
            ["Включены", "Отключены"], ipc => ipc.GetWindowsNotificationsAsync(),
            (ipc, enabled) => ipc.SetWindowsNotificationsAsync(enabled));
        Shown += async (_, _) => await RunAsync(RefreshSettingsAsync);

        var plan = ReadPlan();
        if (plan.Services.Length > 0) Heading("Службы компонентов");
        foreach (string id in plan.Services)
        {
            var service = new CompanionManager(install).Inspect(id);
            string[] options = plan.OptionalServices.Contains(id, UpdatePlan.Names)
                ? ["Автозапуск", "Вручную", "Удалить"] : ["Автозапуск", "Вручную"];
            var select = Choice(id, "Запуск службы", options, async choice =>
            {
                if (choice == 2 && !Confirm($"Удалить службу {id}?")) throw new OperationCanceledException();
                await Task.Run(() =>
                {
                    using var updateLock = ClientUpdates.LockUpdates();
                    if (ClientUpdates.PendingRecovery() != null || DriverUpdate.Pending)
                        throw new IOException("Сначала завершите обновление.");
                    var manager = new CompanionManager(install);
                    ServiceChanges.Configure(manager, ReadPlan(), id, choice == 2 ? null : choice == 0).Apply(manager);
                });
            });
            select(service == null ? -1 : service.Automatic ? 0 : 1);
        }
        ClientSize = new Size(754, plan.Services.Length == 0 ? 460 : 600);
        ResumeLayout(true);
    }

    private UpdatePlan ReadPlan() => UpdatePlan.Read(install, UpdatePayload.InstalledFiles(install));

    private static Label Caption(string text, int left, int top, int width, int height, int size = 9) => new() {
        Text = text, Bounds = new Rectangle(left, top, width, height),
        Font = new Font(size > 9 ? "Segoe UI Semibold" : "Segoe UI", size),
        ForeColor = Brush(size > 9 ? "TitleBarText" : "TextDim"),
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
    };

    private Panel Row(int height, bool surface = false)
    {
        var row = new Panel {
            Size = new Size(706, height), Margin = new Padding(0, 0, 0, surface ? 8 : 0),
            BackColor = Brush(surface ? "Surface" : "WindowBackground")
        };
        rows.Controls.Add(row);
        return row;
    }

    private Panel Heading(string title)
    {
        var row = Row(54);
        row.Controls.Add(Caption(title, 0, 0, 510, 52, 13));
        return row;
    }

    private async Task RefreshSettingsAsync()
    {
        status.Text = "Загрузка настроек…";
        var results = await Task.WhenAll(readers.Select(read => read()));
        status.Text = results.All(ok => ok)
            ? "Выделены текущие настройки. Изменения сохраняются сразу."
            : "Проверьте службу BigBrother Client и нажмите «Обновить». Можно выбрать локальный файл.";
    }

    private async Task<bool> SetInspectionAsync(IpcService ipc, bool enabled)
    {
        using var firewall = new ServiceController("BigBrother Firewall");
        bool running = firewall.Status == ServiceControllerStatus.Running;
        if (running && !Confirm("Для смены режима потребуется перезапустить BigBrother Firewall. Продолжить?"))
            throw new OperationCanceledException();
        if (!await ipc.SetWebInspectionAsync(enabled)) return false;
        if (running && !await ipc.ControlFirewallAsync("restart"))
            status.Text = "Режим сохранён. Не удалось перезапустить BigBrother Firewall. Проверьте службу.";
        return true;
    }

    private void Setting(string title, string hint, string[] options,
        Func<IpcService, Task<bool?>> read, Func<IpcService, bool, Task<bool>> set, string? alternateHint = null)
    {
        var select = Choice(title, hint, options, async choice =>
        {
            using var updateLock = ClientUpdates.LockUpdates();
            using var ipc = new IpcService();
            if (!await set(ipc, choice == 0)) throw new IOException("Не удалось изменить настройку. Проверьте службу клиента.");
        }, alternateHint);
        readers.Add(async () =>
        {
            using var ipc = new IpcService();
            bool? current = null;
            try { current = await read(ipc); }
            catch (IOException) { }
            select(current.HasValue ? current.Value ? 0 : 1 : null);
            return current.HasValue;
        });
    }

    private Action<int?> Choice(string title, string hint, string[] options, Func<int, Task> change,
        string? alternateHint = null)
    {
        var row = Row(76, true);
        var description = Caption(hint, 16, 38, 340, 26);
        row.Controls.Add(Caption(title, 16, 10, 340, 28, 11));
        row.Controls.Add(description);
        var unavailable = Caption("Загрузка…", 365, 18, 325, 40);
        unavailable.TextAlign = ContentAlignment.MiddleCenter;
        row.Controls.Add(unavailable);
        int? current = null;
        var buttons = options.Select(option => ActionButton(option)).ToArray();
        void SelectOption(int? index)
        {
            current = index;
            unavailable.Visible = !index.HasValue;
            unavailable.Text = "Настройка недоступна";
            description.Text = index switch
            {
                -1 => "Служба не установлена",
                1 => alternateHint ?? hint,
                _ => hint
            };
            for (int i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                button.Visible = index.HasValue && (index != -1 || i != 2);
                button.ForeColor = Brush(i == index ? "Accent" : "TitleBarText");
                button.FlatAppearance.BorderColor = Brush("Accent");
                button.FlatAppearance.BorderSize = i == index ? 1 : 0;
                button.AccessibleName = title + " — " + button.Text + (i == index ? " (выбрано)" : "");
            }
        }
        int width = 330 / buttons.Length;
        for (int i = 0; i < buttons.Length; i++)
        {
            int choice = i;
            var button = buttons[i];
            button.SetBounds(365 + i * width, 19, width - 5, 38);
            button.Visible = false;
            button.Click += async (_, _) =>
            {
                if (choice == current) return;
                await RunAsync(async () =>
                {
                    await change(choice);
                    SelectOption(choice == 2 ? -1 : choice);
                    if (status.Text == "") status.Text = "Сохранено. " + title + " — " + button.Text;
                });
            };
            row.Controls.Add(button);
        }
        return SelectOption;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        rows.UseWaitCursor = true;
        status.Text = "";
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "Отменено."; }
        catch (Exception error)
        {
            status.Text = "";
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = false; rows.UseWaitCursor = false; }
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
        if (work == null) return;
        ClientUpdates.Launch(work);
        busy = false;
        Close();
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo,
        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
}
