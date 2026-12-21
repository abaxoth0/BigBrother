using System;
using System.Windows;
using frontend.Models;
using frontend.Services;
using frontend.ViewModels;

namespace frontend
{
    public partial class MainWindow : ChromeWindow
    {
        private Action? _scrollToBottomHandler;
        private readonly System.Windows.Threading.DispatcherTimer _managedTimer = new() { Interval = TimeSpan.FromSeconds(2) };
        private string? _configuredFolder;
        private string? _lastStatus;

        public MainWindow()
        {
            InitializeComponent();
            RefreshManagedUpdates(reset: true);
            _managedTimer.Tick += (_, _) => RefreshManagedUpdates();
            ManagedStatus.IsVisibleChanged += (_, _) =>
            {
                _managedTimer.IsEnabled = ManagedStatus.IsVisible;
                if (ManagedStatus.IsVisible) RefreshManagedUpdates();
            };
            LogSelectionCopy.Enable<LogEntry>(LogsListBox, LogEntryFormatter.Format);

            if (DataContext is MainViewModel vm)
            {
                _scrollToBottomHandler = () =>
                {
                    if (LogsListBox.Items.Count > 0)
                    {
                        LogsListBox.ScrollIntoView(LogsListBox.Items[^1]);
                    }
                };
                vm.ScrollToBottomRequested += _scrollToBottomHandler;
                vm.LogViewRequested += OpenLogView;
            }

            _ = InitializeAsync();
        }

        private void RefreshManagedUpdates(bool reset = false)
        {
            var folder = ManagedUpdates.Folder;
            if (reset || ManagedFolder.Text == (_configuredFolder ?? ""))
                ManagedFolder.Text = folder ?? "";
            _configuredFolder = folder;
            var status = folder == null ? "Отключено" : ("Включено. " + ManagedUpdates.Status).TrimEnd();
            if (DriverUpdate.Pending) status += " " + ClientUpdates.RestartMessage;
            if (reset || status != _lastStatus) ManagedStatus.Text = status;
            _lastStatus = status;
        }

        private void EnableManagedUpdates(object sender, RoutedEventArgs args)
        {
            try
            {
                var folder = PublicationFolder.Validate(ManagedFolder.Text.Trim());
                if (System.Windows.MessageBox.Show(this,
                    $"Устанавливать подписанные обновления из {folder} без подтверждения администратора?",
                    "Автоматическая установка", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    != MessageBoxResult.Yes) return;
                ManagedUpdates.Configure(folder);
                RefreshManagedUpdates(reset: true);
            }
            catch (Exception ex) { ManagedStatus.Text = ex.Message; }
        }

        private void DisableManagedUpdates(object sender, RoutedEventArgs args)
        {
            try
            {
                ManagedUpdates.Configure(null);
                RefreshManagedUpdates(reset: true);
            }
            catch (Exception ex) { ManagedStatus.Text = ex.Message; }
        }

        private async System.Threading.Tasks.Task InitializeAsync()
        {
            // Initial status fetch populates the UI and starts log readers.
            if (DataContext is MainViewModel vm)
            {
                await vm.RefreshStateAsync();
            }
        }

        private void OpenLogView(List<LogFileSource> sources)
        {
            var viewWindow = new LogViewWindow(sources) { Owner = this };
            viewWindow.Show();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                if (_scrollToBottomHandler != null)
                    vm.ScrollToBottomRequested -= _scrollToBottomHandler;
                vm.LogViewRequested -= OpenLogView;
            }
            if (DataContext is IDisposable disposable)
                disposable.Dispose();
            _managedTimer.Stop();
            base.OnClosed(e);
        }
    }
}
