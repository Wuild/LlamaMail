using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LlamaMail.Models;

namespace LlamaMail.Views.Controls;

public partial class ReceivedAttachmentsView : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<MessageAttachment>?> AttachmentsProperty =
        AvaloniaProperty.Register<ReceivedAttachmentsView, IReadOnlyList<MessageAttachment>?>(
            nameof(Attachments));

    public IReadOnlyList<MessageAttachment>? Attachments
    {
        get => GetValue(AttachmentsProperty);
        set => SetValue(AttachmentsProperty, value);
    }

    public event Action<MessageAttachment>? OpenRequested;
    public event Action<MessageAttachment>? SaveRequested;

    public ReceivedAttachmentsView()
    {
        InitializeComponent();
    }

    private void Open_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MessageAttachment attachment })
            OpenRequested?.Invoke(attachment);
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MessageAttachment attachment })
            SaveRequested?.Invoke(attachment);
    }
}
