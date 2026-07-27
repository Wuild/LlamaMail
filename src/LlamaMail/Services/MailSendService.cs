using LlamaMail.Infrastructure.Background;
using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;
using System.Text.RegularExpressions;

namespace LlamaMail.Services;

public sealed class MailSendService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    BackgroundJobRunner backgroundJobs,
    DebugLogService logs)
{
    private const string DraftSessionHeader = "X-LlamaMail-Draft-Session";
    public event Action<long>? LocalDraftChanged;

    public Task SendAsync(
        long accountId,
        string recipients,
        string? cc,
        string? bcc,
        string subject,
        string body,
        IReadOnlyList<ComposeAttachment>? attachments = null,
        string? htmlBody = null,
        string? inReplyTo = null,
        IReadOnlyList<string>? references = null,
        string? draftSessionId = null,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"smtp:{accountId}",
            token => SendCoreAsync(
                accountId,
                recipients,
                cc,
                bcc,
                subject,
                body,
                attachments,
                htmlBody,
                inReplyTo,
                references,
                draftSessionId,
                token),
            cancellationToken);

    public Task<string> SaveDraftAsync(
        long accountId,
        string? recipients,
        string? cc,
        string? bcc,
        string? subject,
        string? body,
        IReadOnlyList<ComposeAttachment>? attachments,
        string? htmlBody,
        string? inReplyTo,
        IReadOnlyList<string>? references,
        string? draftSessionId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"imap-draft:{accountId}",
            token => SaveDraftCoreAsync(
                accountId,
                recipients,
                cc,
                bcc,
                subject,
                body,
                attachments,
                htmlBody,
                inReplyTo,
                references,
                draftSessionId,
                token),
            cancellationToken);

    public Task DeleteDraftAsync(
        long accountId,
        string draftSessionId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"imap-draft-delete:{accountId}",
            token => DeleteDraftCoreAsync(
                accountId,
                draftSessionId,
                token),
            cancellationToken);

    private async Task SendCoreAsync(
        long accountId,
        string recipients,
        string? cc,
        string? bcc,
        string subject,
        string body,
        IReadOnlyList<ComposeAttachment>? attachments,
        string? htmlBody,
        string? inReplyTo,
        IReadOnlyList<string>? references,
        string? draftSessionId,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException("The sending account was not found.");
        var credential = await secretStore.GetAsync(accountId, "smtp") ??
                         throw new InvalidOperationException("The SMTP password is missing from the system keyring.");

        var message = new MimeMessage();
        message.Date = DateTimeOffset.Now;
        message.MessageId = MimeUtils.GenerateMessageId();
        message.From.Add(new MailboxAddress(account.DisplayLabel, account.Email));
        if (!string.IsNullOrWhiteSpace(account.ReplyTo))
            message.ReplyTo.Add(MailboxAddress.Parse(account.ReplyTo));
        if (!string.IsNullOrWhiteSpace(account.Organization))
            message.Headers[HeaderId.Organization] = account.Organization.Trim();
        AddAddresses(message.To, recipients, "recipient");
        AddAddresses(message.Cc, cc, "CC recipient", required: false);
        AddAddresses(message.Bcc, bcc, "BCC recipient", required: false);
        message.Subject = subject?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(inReplyTo))
            message.InReplyTo = inReplyTo.Trim().Trim('<', '>');
        foreach (var reference in references ?? [])
        {
            var normalized = reference.Trim().Trim('<', '>');
            if (normalized.Length > 0 && !message.References.Contains(normalized))
                message.References.Add(normalized);
        }
        var bodyBuilder = new BodyBuilder
        {
            TextBody = body ?? ""
        };
        if (!string.IsNullOrWhiteSpace(htmlBody))
            bodyBuilder.HtmlBody = EmbedInlineImages(bodyBuilder, htmlBody);
        foreach (var attachmentSource in attachments ?? [])
        {
            if (!File.Exists(attachmentSource.Path))
                throw new FileNotFoundException(
                    $"Attachment “{attachmentSource.FileName}” could not be found.",
                    attachmentSource.Path);
            var attachment = bodyBuilder.Attachments.Add(attachmentSource.Path);
            attachment.ContentDisposition ??= new ContentDisposition(ContentDisposition.Attachment);
            attachment.ContentDisposition.FileName = attachmentSource.FileName;
            attachment.ContentType.Name = attachmentSource.FileName;
        }
        if (account.AttachVCard)
        {
            var vcard =
                "BEGIN:VCARD\r\n" +
                "VERSION:3.0\r\n" +
                $"FN:{EscapeVCard(account.DisplayLabel)}\r\n" +
                $"EMAIL:{EscapeVCard(account.Email)}\r\n" +
                (string.IsNullOrWhiteSpace(account.Organization)
                    ? ""
                    : $"ORG:{EscapeVCard(account.Organization)}\r\n") +
                "END:VCARD\r\n";
            var vcardPart = bodyBuilder.Attachments.Add(
                $"{SafeFileName(account.DisplayLabel)}.vcf",
                System.Text.Encoding.UTF8.GetBytes(vcard),
                new ContentType("text", "vcard"));
            vcardPart.ContentDisposition ??=
                new ContentDisposition(ContentDisposition.Attachment);
        }
        message.Body = bodyBuilder.ToMessageBody();

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "SMTP",
            $"account:{accountId}:send");
        using var client = CreateSmtpClient(protocolLog, account);
        await client.ConnectAsync(
            account.SmtpHost,
            account.SmtpPort,
            account.SmtpSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        if (account.IncomingProtocol.Equals(
                "imap",
                StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await AppendToSentFolderAsync(
                    account,
                    message,
                    cancellationToken);
            }
            catch (Exception exception)
            {
                // SMTP has already accepted the message. Match the Electron
                // client: log a failed Sent copy without presenting the send
                // itself as failed or encouraging the user to send twice.
                logs.Write(
                    "IMAP",
                    "warn",
                    $"account:{accountId}:sent-append",
                    exception.ToString());
            }
        }

        if (!string.IsNullOrWhiteSpace(draftSessionId))
        {
            try
            {
                await DeleteDraftCoreAsync(
                    accountId,
                    draftSessionId,
                    cancellationToken);
            }
            catch (Exception exception)
            {
                // The message was already accepted by SMTP. A stale server
                // draft is preferable to incorrectly reporting send failure.
                logs.Write(
                    "IMAP",
                    "warn",
                    $"account:{accountId}:draft-delete-after-send",
                    exception.ToString());
            }
        }
    }

    private async Task<string> SaveDraftCoreAsync(
        long accountId,
        string? recipients,
        string? cc,
        string? bcc,
        string? subject,
        string? body,
        IReadOnlyList<ComposeAttachment>? attachments,
        string? htmlBody,
        string? inReplyTo,
        IReadOnlyList<string>? references,
        string? draftSessionId,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException("The sending account was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
        {
            var localSessionId = string.IsNullOrWhiteSpace(draftSessionId)
                ? $"draft-{Guid.NewGuid():N}"
                : draftSessionId.Trim();
            await database.SaveLocalDraftAsync(
                new LocalDraft(
                    localSessionId,
                    accountId,
                    recipients,
                    cc,
                    bcc,
                    subject,
                    body,
                    htmlBody,
                    inReplyTo,
                    references ?? [],
                    attachments ?? [],
                    DateTimeOffset.UtcNow),
                cancellationToken);
            logs.Write(
                "DRAFT",
                "info",
                $"account:{accountId}:local-draft",
                $"Saved {localSessionId}");
            LocalDraftChanged?.Invoke(accountId);
            return localSessionId;
        }

        var credential = await secretStore.GetAsync(accountId, "imap") ??
                         throw new InvalidOperationException("The IMAP password is missing from the system keyring.");
        var sessionId = string.IsNullOrWhiteSpace(draftSessionId)
            ? $"draft-{Guid.NewGuid():N}"
            : draftSessionId.Trim();
        var message = BuildMessage(
            account,
            recipients,
            cc,
            bcc,
            subject,
            body,
            attachments,
            htmlBody,
            inReplyTo,
            references);
        message.Headers[DraftSessionHeader] = sessionId;

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{accountId}:draft");
        using var client = CreateImapClient(protocolLog, account);
        await ConnectImapAsync(client, account, credential, cancellationToken);
        var drafts = await ResolveDraftFolderAsync(client, accountId, cancellationToken);
        await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        await DeleteDraftsBySessionAsync(drafts, sessionId, cancellationToken);
        await drafts.AppendAsync(
            message,
            MessageFlags.Seen | MessageFlags.Draft,
            DateTimeOffset.Now,
            cancellationToken);
        await drafts.CloseAsync(expunge: true, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        return sessionId;
    }

    private async Task DeleteDraftCoreAsync(
        long accountId,
        string draftSessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(draftSessionId))
            return;
        var account = await database.GetAccountAsync(accountId, cancellationToken);
        if (account is null)
            return;
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
        {
            await database.DeleteLocalDraftAsync(
                draftSessionId.Trim(),
                cancellationToken);
            LocalDraftChanged?.Invoke(accountId);
            return;
        }
        var credential = await secretStore.GetAsync(accountId, "imap");
        if (credential is null)
            return;

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{accountId}:draft-delete");
        using var client = CreateImapClient(protocolLog, account);
        await ConnectImapAsync(client, account, credential.Value, cancellationToken);
        var drafts = await ResolveDraftFolderAsync(client, accountId, cancellationToken);
        await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        await DeleteDraftsBySessionAsync(
            drafts,
            draftSessionId.Trim(),
            cancellationToken);
        await drafts.CloseAsync(expunge: true, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private static async Task DeleteDraftsBySessionAsync(
        IMailFolder drafts,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var matches = await drafts.SearchAsync(
            SearchQuery.HeaderContains(DraftSessionHeader, sessionId),
            cancellationToken);
        if (matches.Count > 0)
            await drafts.AddFlagsAsync(
                matches,
                MessageFlags.Deleted,
                silent: true,
                cancellationToken);
    }

    private async Task<IMailFolder> ResolveDraftFolderAsync(
        ImapClient client,
        long accountId,
        CancellationToken cancellationToken)
    {
        var localDrafts = await database.GetFolderByTypeAsync(
            accountId,
            "drafts",
            cancellationToken);
        if (localDrafts is not null)
            return await client.GetFolderAsync(localDrafts.Path, cancellationToken);

        return client.GetFolder(SpecialFolder.Drafts) ??
               throw new InvalidOperationException("The account has no Drafts mailbox.");
    }

    private async Task AppendToSentFolderAsync(
        MailAccount account,
        MimeMessage message,
        CancellationToken cancellationToken)
    {
        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException(
                             "The IMAP password is missing from the system keyring.");
        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:sent-append");
        using var client = CreateImapClient(protocolLog, account);
        await ConnectImapAsync(client, account, credential, cancellationToken);

        var localSent = await database.GetFolderByTypeAsync(
            account.Id,
            "sent",
            cancellationToken);
        var sentFolder = localSent is not null
            ? await client.GetFolderAsync(localSent.Path, cancellationToken)
            : client.GetFolder(SpecialFolder.Sent) ??
              throw new InvalidOperationException(
                  "The account has no Sent mailbox.");
        await sentFolder.AppendAsync(
            message,
            MessageFlags.Seen,
            message.Date,
            cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private ImapClient CreateImapClient(
        IProtocolLogger protocolLog,
        MailAccount account)
    {
        var client = new ImapClient(protocolLog);
        MailTlsValidation.Configure(
            client,
            logs,
            "IMAP",
            $"account:{account.Id}",
            account.ImapHost);
        return client;
    }

    private SmtpClient CreateSmtpClient(
        IProtocolLogger protocolLog,
        MailAccount account)
    {
        var client = new SmtpClient(protocolLog);
        MailTlsValidation.Configure(
            client,
            logs,
            "SMTP",
            $"account:{account.Id}",
            account.SmtpHost);
        return client;
    }

    private static Task ConnectImapAsync(
        ImapClient client,
        MailAccount account,
        (string Username, string Secret) credential,
        CancellationToken cancellationToken) =>
        ConnectImapCoreAsync(client, account, credential, cancellationToken);

    private static async Task ConnectImapCoreAsync(
        ImapClient client,
        MailAccount account,
        (string Username, string Secret) credential,
        CancellationToken cancellationToken)
    {
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(
            credential.Username,
            credential.Secret,
            cancellationToken);
    }

    internal static MimeMessage BuildMessage(
        MailAccount account,
        string? recipients,
        string? cc,
        string? bcc,
        string? subject,
        string? body,
        IReadOnlyList<ComposeAttachment>? attachments,
        string? htmlBody,
        string? inReplyTo,
        IReadOnlyList<string>? references)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(account.DisplayLabel, account.Email));
        AddAddresses(message.To, recipients, "recipient", required: false);
        AddAddresses(message.Cc, cc, "CC recipient", required: false);
        AddAddresses(message.Bcc, bcc, "BCC recipient", required: false);
        message.Subject = subject?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(inReplyTo))
            message.InReplyTo = inReplyTo.Trim().Trim('<', '>');
        foreach (var reference in references ?? [])
        {
            var normalized = reference.Trim().Trim('<', '>');
            if (normalized.Length > 0 && !message.References.Contains(normalized))
                message.References.Add(normalized);
        }

        var bodyBuilder = new BodyBuilder { TextBody = body ?? "" };
        if (!string.IsNullOrWhiteSpace(htmlBody))
            bodyBuilder.HtmlBody = EmbedInlineImages(bodyBuilder, htmlBody);
        foreach (var attachmentSource in attachments ?? [])
        {
            if (!File.Exists(attachmentSource.Path))
                continue;
            var attachment = bodyBuilder.Attachments.Add(attachmentSource.Path);
            attachment.ContentDisposition ??=
                new ContentDisposition(ContentDisposition.Attachment);
            attachment.ContentDisposition.FileName = attachmentSource.FileName;
            attachment.ContentType.Name = attachmentSource.FileName;
        }
        message.Body = bodyBuilder.ToMessageBody();
        return message;
    }

    private static string EmbedInlineImages(BodyBuilder bodyBuilder, string html)
    {
        var imageIndex = 0;
        return Regex.Replace(
            html,
            """data:(?<mime>image/[a-z0-9.+-]+);base64,(?<data>[a-z0-9+/=\s]+)""",
            match =>
            {
                try
                {
                    var mimeType = match.Groups["mime"].Value;
                    var bytes = Convert.FromBase64String(
                        Regex.Replace(match.Groups["data"].Value, @"\s+", ""));
                    var extension = mimeType[(mimeType.IndexOf('/') + 1)..] switch
                    {
                        "jpeg" => "jpg",
                        "svg+xml" => "svg",
                        var value => value
                    };
                    var resource = bodyBuilder.LinkedResources.Add(
                        $"inline-image-{++imageIndex}.{extension}",
                        bytes,
                        ContentType.Parse(mimeType));
                    resource.ContentId = MimeUtils.GenerateMessageId();
                    return $"cid:{resource.ContentId}";
                }
                catch
                {
                    return match.Value;
                }
            },
            RegexOptions.IgnoreCase);
    }

    private static void AddAddresses(
        InternetAddressList target,
        string? value,
        string fieldName,
        bool required = true)
    {
        var raw = value?.Trim() ?? "";
        if (raw.Length == 0)
        {
            if (required)
                throw new ArgumentException($"Enter at least one {fieldName}.");
            return;
        }

        try
        {
            foreach (var address in InternetAddressList.Parse(raw))
                target.Add(address);
        }
        catch (ParseException exception)
        {
            throw new ArgumentException($"One or more {fieldName} addresses are invalid.", exception);
        }
    }

    private static string EscapeVCard(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray())
            .Trim();
        return safe.Length == 0 ? "contact" : safe;
    }
}
