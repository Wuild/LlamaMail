using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Lucide.Avalonia;

namespace LlamaMail.Views.Controls;

/// <summary>
/// Non-modal validation feedback that floats above a window without changing
/// the form's measured layout.
/// </summary>
public sealed class FormToast : Border
{
    private readonly TextBlock _message;
    private CancellationTokenSource? _dismissCancellation;

    public FormToast()
    {
        Classes.Add("form-toast");
        IsVisible = false;
        IsHitTestVisible = false;
        MaxWidth = 420;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(16);
        Padding = new Thickness(12, 10);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        ZIndex = 1000;

        _message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Child = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 9,
            Children =
            {
                new LucideIcon
                {
                    Kind = LucideIconKind.CircleAlert,
                    Size = 17,
                    StrokeWidth = 2,
                    Foreground = Brush.Parse("#F07178"),
                    VerticalAlignment = VerticalAlignment.Center
                },
                _message
            }
        };
        Grid.SetColumn(_message, 1);
    }

    public async void Show(string message, TimeSpan? duration = null)
    {
        _dismissCancellation?.Cancel();
        _dismissCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _dismissCancellation = cancellation;

        _message.Text = message;
        IsVisible = true;
        try
        {
            await Task.Delay(
                duration ?? TimeSpan.FromSeconds(4.5),
                cancellation.Token);
            if (ReferenceEquals(_dismissCancellation, cancellation))
                IsVisible = false;
        }
        catch (OperationCanceledException)
        {
            // A newer toast replaced this one.
        }
        finally
        {
            if (ReferenceEquals(_dismissCancellation, cancellation))
            {
                _dismissCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    public void ShowFor(string message, Control firstInvalid, params Control[] additionalInvalid)
    {
        MarkInvalid(firstInvalid);
        foreach (var control in additionalInvalid)
            MarkInvalid(control);

        Show(message);
        Dispatcher.UIThread.Post(
            () =>
            {
                firstInvalid.Focus();
                if (firstInvalid is TextBox textBox)
                    textBox.SelectAll();
            },
            DispatcherPriority.Input);
    }

    private static void MarkInvalid(Control control)
    {
        control.Classes.Add("form-invalid");
        if (control.Classes.Contains("form-validation-wired"))
            return;

        control.Classes.Add("form-validation-wired");
        control.PropertyChanged += (_, args) =>
        {
            var valueChanged = control switch
            {
                TextBox when args.Property == TextBox.TextProperty => true,
                ComboBox when args.Property == ComboBox.SelectedItemProperty => true,
                CalendarDatePicker when
                    args.Property == CalendarDatePicker.SelectedDateProperty => true,
                _ => false
            };
            if (valueChanged)
                control.Classes.Remove("form-invalid");
        };
    }
}
