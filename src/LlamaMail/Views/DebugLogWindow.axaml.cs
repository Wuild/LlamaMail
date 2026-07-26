using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class DebugLogWindow : Window
{
    private readonly DebugLogService? _logs;
    private readonly DispatcherTimer _refreshTimer;
    private int _entriesDirty;

    public DebugLogWindow()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref _entriesDirty, 0) != 0)
                RefreshEntries();
        };
    }

    public DebugLogWindow(DebugLogService logs) : this()
    {
        _logs = logs;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_logs is null)
            return;
        _logs.EntryAdded += OnEntryAdded;
        _logs.Cleared += OnCleared;
        _refreshTimer.Start();
        RefreshEntries();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_logs is null)
            return;
        _logs.EntryAdded -= OnEntryAdded;
        _logs.Cleared -= OnCleared;
        _refreshTimer.Stop();
    }

    private void OnEntryAdded(object? sender, DebugLogEntry entry) =>
        Interlocked.Exchange(ref _entriesDirty, 1);

    private void OnCleared(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshEntries);

    private void SourceFilter_Changed(object? sender, SelectionChangedEventArgs e) => RefreshEntries();

    private void SearchBox_Changed(object? sender, TextChangedEventArgs e) => RefreshEntries();

    private void RefreshEntries()
    {
        if (_logs is null || LogList is null)
            return;
        var source = (SourceFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var query = SearchBox.Text?.Trim() ?? "";
        var entries = _logs.GetEntries()
            .Where(entry => source.Length == 0 || entry.Source == source)
            .Where(entry => query.Length == 0 ||
                            entry.Scope.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        LogList.ItemsSource = entries;
        if (entries.Length > 0)
            LogList.ScrollIntoView(entries[^1]);
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        if (LogList.ItemsSource is not IEnumerable<DebugLogEntry> entries ||
            Clipboard is null)
            return;
        await Clipboard.SetTextAsync(string.Join(
            Environment.NewLine,
            entries.Select(entry =>
                $"{entry.Timestamp:O} [{entry.Source}] [{entry.Level}] [{entry.Scope}] {entry.Message}")));
    }

    private void Clear_Click(object? sender, RoutedEventArgs e) => _logs?.Clear();
}
