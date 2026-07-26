using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LlamaMail.Models;

namespace LlamaMail.Views;

public partial class MessageSourceWindow : Window
{
    private readonly AppServices? _services;
    private readonly MailMessage? _message;

    public MessageSourceWindow()
    {
        InitializeComponent();
    }

    public MessageSourceWindow(AppServices services, MailMessage message) : this()
    {
        _services = services;
        _message = message;
        Title = $"Source — {message.SubjectDisplay}";
        Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_services is null || _message is null)
            return;
        try
        {
            SourceBox.Text = await _services.MailSync.GetMessageSourceAsync(_message.Id);
            StatusText.Text = "Original RFC 822 source";
        }
        catch (Exception exception)
        {
            StatusText.Text = "Could not load message source";
            SourceBox.Text = exception.Message;
        }
    }

    private async void CopyAll_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(SourceBox.Text ?? "");
    }

    private async void SaveAs_Click(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save message source",
            SuggestedFileName = $"{SanitizeFileName(_message?.SubjectDisplay ?? "message")}.eml",
            FileTypeChoices =
            [
                new FilePickerFileType("Email message") { Patterns = ["*.eml"] },
                new FilePickerFileType("Text file") { Patterns = ["*.txt"] }
            ]
        });
        if (file is null)
            return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(SourceBox.Text ?? "");
        StatusText.Text = $"Saved {file.Name}";
    }

    private static string SanitizeFileName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(value) ? "message" : value;
    }
}
