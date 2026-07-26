using Avalonia.Controls;

namespace LlamaMail.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string status) => StatusText.Text = status;

    public void SetIndeterminateProgress()
    {
        StartupProgress.IsIndeterminate = true;
        ProgressDetailText.IsVisible = false;
    }

    public void SetDownloadProgress(
        int percentage,
        long? downloadedBytes,
        long? totalBytes)
    {
        StartupProgress.IsIndeterminate = false;
        StartupProgress.Value = Math.Clamp(percentage, 0, 100);
        ProgressDetailText.IsVisible = true;
        ProgressDetailText.Text =
            totalBytes is { } total && downloadedBytes is { } downloaded
                ? $"{FormatBytes(downloaded)} of {FormatBytes(total)} " +
                  $"({percentage}%)"
                : $"{percentage}%";
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }
        return unit == 0
            ? $"{value:0} {units[unit]}"
            : $"{value:0.0} {units[unit]}";
    }
}
