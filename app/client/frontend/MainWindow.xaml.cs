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

        public MainWindow()
        {
            InitializeComponent();
            RefreshManagedUpdates();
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

        private void RefreshManagedUpdates()
        {
            ManagedFolder.Text = ManagedUpdates.Folder ?? "";
            ManagedStatus.Text = ManagedUpdates.Folder == null ? "Отключено" : "Включено. " + ManagedUpdates.Status;
            if (DriverUpdate.Pending) ManagedStatus.Text += " " + ClientUpdates.RestartMessage;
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
                RefreshManagedUpdates();
            }
            catch (Exception ex) { ManagedStatus.Text = ex.Message; }
        }

        private void DisableManagedUpdates(object sender, RoutedEventArgs args)
        {
            try
            {
                ManagedUpdates.Configure(null);
                RefreshManagedUpdates();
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
            base.OnClosed(e);
        }
    }
}
