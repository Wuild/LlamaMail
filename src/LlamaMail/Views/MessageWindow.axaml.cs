using System.Text.RegularExpressions;
using System.Net;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LlamaMail.Models;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class MessageWindow : Window
{
    private readonly AppServices? _services;
    private readonly MailMessage? _message;
    private MessageBody? _body;

    public MessageWindow()
    {
        InitializeComponent();
        HtmlView.PrintRequested += (_, _) => PrintMessage();
        AttachmentsView.OpenRequested += attachment => _ = OpenAttachmentAsync(attachment);
        AttachmentsView.SaveRequested += attachment => _ = SaveAttachmentAsync(attachment);
    }

    public MessageWindow(AppServices services, MailMessage message) : this()
    {
        _services = services;
        _message = message;
        Title = message.SubjectDisplay;
        SubjectText.Text = message.SubjectDisplay;
        FromText.Text = $"From: {message.SenderDisplay} <{message.FromAddress}>";
        ToText.Text = $"To: {message.ToAddress}";
        DateText.Text = $"Date: {message.ReceivedDisplay}";
        Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_services is null || _message is null)
            return;
        BodyText.Text = "Loading message…";
        try
        {
            var body = await _services.MailSync.GetMessageBodyAsync(_message.Id);
            _body = body;
            AttachmentsView.Attachments = body.Attachments;
            AttachmentsView.IsVisible = body.Attachments.Count > 0;
            if (string.IsNullOrWhiteSpace(body.HtmlContent))
            {
                BodyText.Text = body.TextContent ?? "(This message has no content.)";
                return;
            }

            var allowRemote = IsSenderAllowed(_message.FromAddress);
            HtmlView.Html = body.HtmlContent;
            HtmlView.AllowRemoteImages = allowRemote;
            HtmlView.IsVisible = true;
            TextScroller.IsVisible = false;
            RemoteContentNotice.IsVisible = !allowRemote && HasRemoteResources(body.HtmlContent);
            if (!_message.IsRead)
                await _services.MailSync.MarkReadAsync(_message.Id, true);
        }
        catch (Exception exception)
        {
            BodyText.Text = $"Could not load this message.\n\n{exception.Message}";
        }
    }

    private void LoadImages_Click(object? sender, RoutedEventArgs e)
    {
        HtmlView.AllowRemoteImages = true;
        RemoteContentNotice.IsVisible = false;
    }

    private async void AllowSender_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _message is null)
            return;
        var senderAddress = ExtractAddress(_message.FromAddress);
        if (string.IsNullOrWhiteSpace(senderAddress))
            return;
        var current = _services.Settings.Current;
        var allowlist = (current.RemoteContentAllowlist ?? [])
            .Append(senderAddress)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await _services.Settings.SaveAsync(current with { RemoteContentAllowlist = allowlist });
        LoadImages_Click(sender, e);
    }

    private async void Reply_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _message is null)
            return;
        var (accounts, selectedAccount) = await LoadComposeAccountsAsync();
        var replyAll = sender is Button { Tag: "reply-all" };
        var recipients = new List<string>();
        if (!string.IsNullOrWhiteSpace(_message.FromAddress))
            recipients.Add(_message.FromAddress);
        if (replyAll && !string.IsNullOrWhiteSpace(_message.ToAddress))
        {
            recipients.AddRange(_message.ToAddress
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(address => !address.Equals(
                    selectedAccount?.Email,
                    StringComparison.OrdinalIgnoreCase)));
        }

        var body = _body ?? await _services.MailSync.GetMessageBodyAsync(_message.Id);
        var subject = _message.SubjectDisplay.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
            ? _message.SubjectDisplay
            : $"Re: {_message.SubjectDisplay}";
        var dialog = new ComposeWindow(
            _services.MailSend,
            accounts,
            selectedAccount,
            string.Join("; ", recipients.Distinct(StringComparer.OrdinalIgnoreCase)),
            subject,
            QuoteReplyBody(body.TextContent));
        await dialog.ShowDialog<bool>(this);
    }

    private async void Forward_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _message is null)
            return;
        var (accounts, selectedAccount) = await LoadComposeAccountsAsync();
        var body = _body ?? await _services.MailSync.GetMessageBodyAsync(_message.Id);
        var subject = _message.SubjectDisplay.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
            ? _message.SubjectDisplay
            : $"Fwd: {_message.SubjectDisplay}";
        var forwardedBody =
            $"\n\n---------- Forwarded message ----------\n" +
            $"From: {_message.SenderDisplay} <{_message.FromAddress}>\n" +
            $"Date: {_message.ReceivedDisplay}\n" +
            $"Subject: {_message.SubjectDisplay}\n" +
            $"To: {_message.ToAddress}\n\n" +
            (body.TextContent ?? "");
        var dialog = new ComposeWindow(
            _services.MailSend,
            accounts,
            selectedAccount,
            subject: subject,
            body: forwardedBody);
        await dialog.ShowDialog<bool>(this);
    }

    private void ViewSource_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is not null && _message is not null)
            new MessageSourceWindow(_services, _message).Show(this);
    }

    private void Print_Click(object? sender, RoutedEventArgs e) => PrintMessage();

    private async void PrintMessage()
    {
        if (_message is null)
            return;
        try
        {
            if (!HtmlView.TryShowStyledPrintUi())
            {
                NativeMailPrintService.Print(
                    this,
                    _message,
                    _body?.TextContent ?? BodyText.Text ?? "");
            }
        }
        catch (Exception exception)
        {
            await ShowAttachmentErrorAsync("Could not print email", exception.Message);
        }
    }

    private async void Archive_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _message is null)
            return;
        await _services.MailSync.ArchiveAsync(_message.Id);
        Close();
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _message is null)
            return;
        await _services.MailSync.DeleteAsync(_message.Id);
        Close();
    }

    private async Task OpenAttachmentAsync(MessageAttachment attachment)
    {
        if (_services is null || _message is null)
            return;
        try
        {
            await AttachmentActions.OpenAsync(_services, _message, attachment);
        }
        catch (Exception exception)
        {
            await ShowAttachmentErrorAsync("Could not open attachment", exception.Message);
        }
    }

    private async Task SaveAttachmentAsync(MessageAttachment attachment)
    {
        if (_services is null || _message is null)
            return;
        try
        {
            await AttachmentActions.SaveAsAsync(this, _services, _message, attachment);
        }
        catch (Exception exception)
        {
            await ShowAttachmentErrorAsync("Could not save attachment", exception.Message);
        }
    }

    private Task ShowAttachmentErrorAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 450,
            Height = 170,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Avalonia.Thickness(22),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        };
        dialog.Classes.Add("llama-window");
        return dialog.ShowDialog(this);
    }

    private async Task<(IReadOnlyList<MailAccount> Accounts, MailAccount? SelectedAccount)>
        LoadComposeAccountsAsync()
    {
        if (_services is null || _message is null)
            return ([], null);
        var accounts = await _services.BackgroundJobs.RunAsync(
            "accounts-read:compose-message-window",
            token => _services.Database.GetAccountsAsync(token));
        return (accounts, accounts.FirstOrDefault(account => account.Id == _message.AccountId));
    }

    private string QuoteReplyBody(string? body)
    {
        var quoted = string.Join(
            Environment.NewLine,
            (body ?? "").Replace("\r\n", "\n").Split('\n').Select(line => $"> {line}"));
        return $"\n\nOn {_message?.ReceivedDisplay}, {_message?.SenderDisplay} wrote:\n{quoted}";
    }

    private bool IsSenderAllowed(string? sender)
    {
        if (_services?.Settings.Current.BlockRemoteContent == false)
            return true;
        var address = ExtractAddress(sender);
        var domain = address.Contains('@') ? address[(address.LastIndexOf('@') + 1)..] : address;
        return (_services?.Settings.Current.RemoteContentAllowlist ?? []).Any(entry =>
            address.Equals(entry, StringComparison.OrdinalIgnoreCase) ||
            domain.Equals(entry.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractAddress(string? source)
    {
        var value = source ?? "";
        var match = Regex.Match(value, @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase);
        return (match.Success ? match.Value : value).Trim().Trim('<', '>').ToLowerInvariant();
    }

    private static bool HasRemoteResources(string html) =>
        Regex.IsMatch(
            html,
            """<(img|source)\b[^>]*\b(src|srcset)\s*=\s*["']?[^"']*https?://|url\(\s*["']?\s*https?://""",
            RegexOptions.IgnoreCase);
}
