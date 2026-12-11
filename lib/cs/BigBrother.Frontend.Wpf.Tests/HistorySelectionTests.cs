using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using frontend;
using frontend.Models;
using frontend.ViewModels;

internal static partial class Program
{
    private static void TestHistorySelection()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string theme in new[] { "Theme.xaml", "ThemeDark.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/BigBrother.Frontend.Shared;component/" + theme)
            });
        string directory = Path.Combine(Path.GetTempPath(), "bigbrother-history-selection-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        LogViewWindow? window = null;
        try
        {
            TestAppearance();
            TestDialogs();
            TestUpdateProgress();
            TestSettingsNavigation(server: false);
            TestClientControls();
            var timestamp = new DateTimeOffset(2026, 10, 20, 13, 14, 15, TimeSpan.Zero);
            string path = Path.Combine(directory, "history.binlog");
            using (var output = File.Create(path))
            {
                foreach (string message in new[] { "first entry", "middle entry", "last entry" })
                {
                    var record = Record(message);
                    BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(4, 8), timestamp.ToUnixTimeSeconds());
                    output.Write(record);
                }
            }
            window = new LogViewWindow(new List<LogFileSource>
            {
                new() { Label = "Firewall", FilePath = path },
                new() { Label = "Client", FilePath = path }
            });
            var tabs = (TabControl)window.FindName("LogTabs");
            if (!Fonts.SystemFontFamilies.Any(font => font.Source == "Consolas"))
                foreach (TabItem tab in tabs.Items)
                    ((ListBox)tab.Content).FontFamily = new FontFamily("Liberation Mono");
            window.Show();
            var history = (LogViewViewModel)window.DataContext;
            PumpUntil(() => history.Sources.All(source => source.AllEntries.Count == 3), "History window did not load", busyRendering: false);
            window.UpdateLayout();
            var list = (ListBox)((TabItem)tabs.Items[0]).Content;
            string time = timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            Check(FindText(item)?.Text == $"[{time}] first entry", "Each displayed history row must include its local timestamp");
            Check(list.SelectionMode == SelectionMode.Extended && VirtualizingPanel.GetIsVirtualizing(list),
                "History selection must support multiple rows while retaining virtualization");
            list.UnselectAll();
            Check(!ApplicationCommands.Copy.CanExecute(null, list), "Copy must be disabled without selected records");
            list.SelectedItems.Add(list.Items[2]);
            list.SelectedItems.Add(list.Items[0]);
            ApplicationCommands.Copy.Execute(null, list);
            string expectedSelection = $"[{time}] [Firewall] [Info] first entry{Environment.NewLine}[{time}] [Firewall] [Info] last entry";
            CheckHistoryClipboard(expectedSelection, null, history);
            ApplicationCommands.SelectAll.Execute(null, list);
            Check(list.SelectedItems.Count == 3, "Select All must select every displayed entry");
            history.SearchText = "middle";
            Check(list.Items.Count == 1, "Search must update the displayed history");
            ApplicationCommands.SelectAll.Execute(null, list);
            var copyMenu = (MenuItem)list.ContextMenu.Items[0];
            ((RoutedCommand)copyMenu.Command).Execute(copyMenu.CommandParameter, copyMenu.CommandTarget);
            string expectedFirewall = $"[{time}] [Firewall] [Info] middle entry";
            CheckHistoryClipboard(expectedFirewall, expectedSelection, history);
            tabs.SelectedIndex = 1;
            window.UpdateLayout();
            var client = (ListBox)((TabItem)tabs.Items[1]).Content;
            Check(ReferenceEquals(tabs.SelectedContent, client) && client.Items.Count == 1,
                "The Client tab must display one filtered record");
            ApplicationCommands.SelectAll.Execute(null, client);
            Check(client.SelectedItems.Count == 1 && ApplicationCommands.Copy.CanExecute(null, client),
                "The filtered Client record must be selected and copyable");
            var elapsed = WhileClipboardBusy(() => ApplicationCommands.Copy.Execute(null, client), TimeSpan.FromSeconds(5));
            Check(elapsed < TimeSpan.FromSeconds(3.5), $"A busy clipboard stalled Copy for {elapsed.TotalSeconds:F2}s");
            Check(history.StatusText == "Не удалось скопировать записи. Повторите попытку.",
                "Persistent clipboard contention must report a copy failure");
            var recovered = WhileClipboardBusy(() => ApplicationCommands.Copy.Execute(null, client), TimeSpan.FromMilliseconds(1450));
            Console.WriteLine($"Clipboard contention: persistent lock reported in {elapsed.TotalMilliseconds:F0} ms, " +
                $"temporary lock released and copy returned in {recovered.TotalMilliseconds:F0} ms");
            string expectedClient = $"[{time}] [Client] [Info] middle entry";
            CheckHistoryClipboard(expectedClient, expectedFirewall, history);
            var search = (TextBox)window.FindName("SearchTextBox");
            search.SelectAll();
            ApplicationCommands.Copy.Execute(null, search);
            CheckHistoryClipboard("middle", expectedClient, history);
            TestLiveLogSelection();
        }
        finally
        {
            window?.Close();
            Directory.Delete(directory, true);
            app.Shutdown();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    private static TimeSpan WhileClipboardBusy(Action copy, TimeSpan releaseAfter)
    {
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            if (!SpinWait.SpinUntil(() => OpenClipboard(IntPtr.Zero), TimeSpan.FromSeconds(2))) return;
            try
            {
                acquired.Set();
                release.Wait(releaseAfter);
            }
            finally { CloseClipboard(); }
        });
        try
        {
            Check(acquired.Wait(TimeSpan.FromSeconds(3)), "Could not hold the Windows clipboard for the test");
            var timer = Stopwatch.StartNew();
            copy();
            return timer.Elapsed;
        }
        finally
        {
            release.Set();
            holder.GetAwaiter().GetResult();
        }
    }

    private static void CheckHistoryClipboard(string expected, string? previous, LogViewViewModel history)
    {
        string actual = ReadClipboardText();
        Check(actual == expected, $"Copy expected '{expected}', got {actual.Length} characters. " +
            $"Previous test value={actual == previous}, status='{history.StatusText}'");
    }

    private static TextBlock? FindText(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock text) return text;
            if (FindText(child) is { } descendant) return descendant;
        }
        return null;
    }
}
