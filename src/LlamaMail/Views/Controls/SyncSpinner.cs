using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lucide.Avalonia;

namespace LlamaMail.Views.Controls;

public sealed class SyncSpinner : UserControl
{
    private readonly RotateTransform _rotation = new();
    private readonly DispatcherTimer _timer;

    public SyncSpinner()
    {
        Width = 13;
        Height = 13;
        RenderTransformOrigin = RelativePoint.Center;
        RenderTransform = _rotation;
        Content = new LucideIcon
        {
            Kind = LucideIconKind.RefreshCw,
            Size = 13,
            StrokeWidth = 1.8
        };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            _rotation.Angle = (_rotation.Angle + 5) % 360;
        });
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => _timer.Start();
    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => _timer.Stop();
}
