using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lucide.Avalonia;

namespace LlamaMail.Views.Controls;

public partial class LlamaMailTitleBar : UserControl
{
    private Window? _window;

    public LlamaMailTitleBar()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _window = this.FindAncestorOfType<Window>();
        if (_window is null)
            return;
        _window.PropertyChanged += Window_PropertyChanged;
        UpdateWindowState();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_window is not null)
            _window.PropertyChanged -= Window_PropertyChanged;
        _window = null;
    }

    private void Window_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.TitleProperty ||
            e.Property == Window.WindowStateProperty ||
            e.Property == Window.CanMinimizeProperty ||
            e.Property == Window.CanMaximizeProperty)
            UpdateWindowState();
    }

    private void UpdateWindowState()
    {
        if (_window is null)
            return;
        WindowTitleText.Text = _window.Title;
        MinimizeButton.IsVisible = _window.CanMinimize;
        MaximizeButton.IsVisible = _window.CanMaximize;
        MaximizeIcon.Kind = _window.WindowState == WindowState.Maximized
            ? LucideIconKind.Copy
            : LucideIconKind.Square;
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_window is null ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        if (e.ClickCount == 2 && _window.CanMaximize)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        _window.BeginMoveDrag(e);
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e)
    {
        if (_window is not null)
            _window.WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (_window is null || !_window.CanMaximize)
            return;
        _window.WindowState = _window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => _window?.Close();
}
