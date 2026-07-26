using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class UpdateAvailableWindow : Window
{
    private readonly AutoUpdateService? _updates;
    private readonly AutoUpdateCheckResult? _availableUpdate;
    private readonly Func<Task>? _beforeRestart;
    private bool _isDownloading;

    public UpdateAvailableWindow()
    {
        InitializeComponent();
    }

    public UpdateAvailableWindow(
        AutoUpdateService updates,
        AutoUpdateCheckResult availableUpdate,
        Func<Task> beforeRestart) : this()
    {
        _updates = updates;
        _availableUpdate = availableUpdate;
        _beforeRestart = beforeRestart;
        DescriptionText.Text = BuildDescription(availableUpdate);
        if (availableUpdate.Result == AutoUpdateResult.ReadyToApply)
            UpdateButton.Content = "Restart and install";
        Closing += (_, args) =>
        {
            if (_isDownloading)
                args.Cancel = true;
        };
    }

    private void Later_Click(object? sender, RoutedEventArgs e) =>
        Close(false);

    private async void Update_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_updates is null ||
            _availableUpdate is null ||
            _beforeRestart is null ||
            _isDownloading)
            return;

        _isDownloading = true;
        LaterButton.IsEnabled = false;
        UpdateButton.IsEnabled = false;
        if (_availableUpdate.Result == AutoUpdateResult.ReadyToApply)
        {
            HeadingText.Text = "Installing update";
            DescriptionText.Text =
                "LlamaMail will close and restart automatically.";
            await _beforeRestart();
            _updates.ApplyAndRestart();
            return;
        }

        UpdateButton.Content = "Downloadingâ€¦";
        DownloadProgress.IsVisible = true;
        ProgressText.IsVisible = true;
        var progress = new Progress<AutoUpdateProgress>(
            update => Dispatcher.UIThread.Post(
                () => ShowProgress(update)));
        var result = await _updates.DownloadAvailableAsync(progress);
        if (result.Result != AutoUpdateResult.ReadyToApply)
        {
            _isDownloading = false;
            LaterButton.IsEnabled = true;
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = "Retry download";
            HeadingText.Text = "The update could not be downloaded";
            DescriptionText.Text =
                result.Error ??
                "Check your connection and try again.";
            return;
        }

        HeadingText.Text = "Installing update";
        DescriptionText.Text =
            "LlamaMail will close and restart automatically.";
        ProgressText.Text = "Preparing to restartâ€¦";
        DownloadProgress.Value = 100;
        await _beforeRestart();
        _updates.ApplyAndRestart();
    }

    private void ShowProgress(AutoUpdateProgress update)
    {
        if (update.Stage != AutoUpdateStage.Downloading)
            return;
        DownloadProgress.Value = update.Percentage;
        ProgressText.Text =
            update.TotalBytes is { } total &&
            update.DownloadedBytes is { } downloaded
                ? $"{SplashWindow.FormatBytes(downloaded)} of " +
                  $"{SplashWindow.FormatBytes(total)} " +
                  $"({update.Percentage}%)"
                : $"{update.Percentage}%";
    }

    private static string BuildDescription(
        AutoUpdateCheckResult update)
    {
        var version = string.IsNullOrWhiteSpace(update.Version)
            ? "the latest version"
            : $"version {update.Version}";
        var size = update.DownloadSizeBytes is { } bytes
            ? $" The download is approximately " +
              $"{SplashWindow.FormatBytes(bytes)}."
            : "";
        return update.Result == AutoUpdateResult.ReadyToApply
            ? $"{version} has already been downloaded. " +
              "Restart LlamaMail to install it."
            : $"{version} is ready to download.{size} " +
              "LlamaMail will restart after installation.";
    }
}
