using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lucide.Avalonia;

namespace LlamaMail.Views;

public partial class SendProgressNotificationWindow : Window
{
    public SendProgressNotificationWindow()
    {
        InitializeComponent();
        Opened += PositionNearWorkingArea;
    }

    public SendProgressNotificationWindow(
        string accountName,
        string? subject) : this()
    {
        DetailText.Text = string.IsNullOrWhiteSpace(subject)
            ? $"From {accountName}"
            : subject.Trim();
    }

    public void ShowSent()
    {
        TitleText.Text = "Email sent";
        Progress.IsVisible = false;
        StatusIcon.Kind = LucideIconKind.Check;
        DispatcherTimer.RunOnce(
            () => Close(),
            TimeSpan.FromSeconds(3));
    }

    private void PositionNearWorkingArea(object? sender, EventArgs e)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return;

        var width = (int)Math.Ceiling(Bounds.Width * screen.Scaling);
        var height = (int)Math.Ceiling(Bounds.Height * screen.Scaling);
        Position = new PixelPoint(
            screen.WorkingArea.Right - width - 16,
            screen.WorkingArea.Bottom - height - 16);
    }
}
