using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LlamaMail.Infrastructure.Background;
using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace LlamaMail.Services;

public sealed record MailSyncProgress(string Stage, string Detail, int Completed, int Total);

public sealed record MailSyncResult(
    long AccountId,
    int FolderCount,
    int MessageCount,
    IReadOnlyList<string> Warnings);

public sealed record MailMutationResult(
    long AccountId,
    string Action,
    bool Succeeded,
    string? Error = null,
    bool RequiresMailboxRefresh = true);

public sealed partial class MailSyncService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    BackgroundJobRunner backgroundJobs,
    DebugLogService logs)
{
    private const int MaxMessagesPerFolder = 500;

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

    private Pop3Client CreatePop3Client(
        IProtocolLogger protocolLog,
        MailAccount account)
    {
        var client = new Pop3Client(protocolLog);
        MailTlsValidation.Configure(
            client,
            logs,
            "POP3",
            $"account:{account.Id}",
            account.ImapHost);
        return client;
    }

    public event EventHandler<MailSyncProgress>? ProgressChanged;
    public event EventHandler<MailMutationResult>? MutationCompleted;

    public Task<MailSyncResult> SyncAccountAsync(
        long accountId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"mail-account:{accountId}",
            token => SyncAccountCoreAsync(accountId, token),
            cancellationToken);

    public Task CreateFolderAsync(
        long accountId,
        string folderName,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"mail-account:{accountId}",
            async token =>
            {
                var name = folderName.Trim();
                if (name.Length == 0)
                    throw new ArgumentException("Enter a folder name.", nameof(folderName));
                var account = await database.GetAccountAsync(accountId, token) ??
                              throw new InvalidOperationException("The account was not found.");
                if (!account.IncomingProtocol.Equals("imap", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("POP3 accounts do not support server folders.");
                var credential = await secretStore.GetAsync(accountId, "imap") ??
                                 throw new InvalidOperationException("The IMAP password is missing.");
                using var protocolLog = MailProtocolLogging.Create(
                    logs,
                    "IMAP",
                    $"account:{accountId}:create-folder");
                using var client = CreateImapClient(protocolLog, account);
                await client.ConnectAsync(
                    account.ImapHost,
                    account.ImapPort,
                    account.ImapSecure
                        ? SecureSocketOptions.SslOnConnect
                        : SecureSocketOptions.StartTls,
                    token);
                await client.AuthenticateAsync(credential.Username, credential.Secret, token);
                var root = client.GetFolder(client.PersonalNamespaces[0]);
                await root.CreateAsync(name, isMessageFolder: true, token);
                await client.DisconnectAsync(true, token);
                await SyncAccountCoreAsync(accountId, token);
            },
            cancellationToken);

    public Task DeleteFolderAsync(
        LlamaMail.Models.MailFolder folder,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"mail-account:{folder.AccountId}",
            async token =>
            {
                if (folder.IsProtected)
                    throw new InvalidOperationException("System folders cannot be deleted.");
                var account = await database.GetAccountAsync(folder.AccountId, token) ??
                              throw new InvalidOperationException("The account was not found.");
                if (!account.IncomingProtocol.Equals("imap", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("POP3 accounts do not support server folders.");
                var credential = await secretStore.GetAsync(folder.AccountId, "imap") ??
                                 throw new InvalidOperationException("The IMAP password is missing.");
                using var protocolLog = MailProtocolLogging.Create(
                    logs,
                    "IMAP",
                    $"account:{folder.AccountId}:delete-folder");
                using var client = CreateImapClient(protocolLog, account);
                await client.ConnectAsync(
                    account.ImapHost,
                    account.ImapPort,
                    account.ImapSecure
                        ? SecureSocketOptions.SslOnConnect
                        : SecureSocketOptions.StartTls,
                    token);
                await client.AuthenticateAsync(credential.Username, credential.Secret, token);
                var remoteFolder = await client.GetFolderAsync(folder.Path, token);
                await remoteFolder.DeleteAsync(token);
                await client.DisconnectAsync(true, token);
                await database.DeleteFolderAsync(folder.Id, folder.AccountId, token);
            },
            cancellationToken);

    private async Task<MailSyncResult> SyncAccountCoreAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
            return await SyncPop3Async(account, cancellationToken);

        var credential = await secretStore.GetAsync(accountId, "imap") ??
                         throw new InvalidOperationException("The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{accountId}:sync");
        using var client = CreateImapClient(protocolLog, account);
        ProgressChanged?.Invoke(this, new MailSyncProgress("Connecting", account.ImapHost, 0, 0));
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
        await ApplyPendingReadMutationsAsync(client, accountId, cancellationToken);

        var remoteFolders = new List<IMailFolder>();
        foreach (var folderNamespace in client.PersonalNamespaces)
        {
            var folders = await client.GetFoldersAsync(
                folderNamespace,
                StatusItems.Count | StatusItems.Unread,
                subscribedOnly: false,
                cancellationToken);
            remoteFolders.AddRange(folders);
        }

        if (remoteFolders.All(folder => !folder.Attributes.HasFlag(FolderAttributes.Inbox)))
            remoteFolders.Insert(0, client.Inbox);

        remoteFolders = remoteFolders
            .Where(folder => !folder.Attributes.HasFlag(FolderAttributes.NoSelect))
            .DistinctBy(folder => folder.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var warnings = new List<string>();
        var messageCount = 0;

        for (var index = 0; index < remoteFolders.Count; index++)
        {
            var folder = remoteFolders[index];
            ProgressChanged?.Invoke(
                this,
                new MailSyncProgress("Synchronizing folders", folder.FullName, index, remoteFolders.Count));

            try
            {
                var folderId = await database.UpsertFolderAsync(
                    accountId,
                    folder.Name,
                    folder.FullName,
                    InferFolderType(folder),
                    Math.Max(0, folder.Unread),
                    Math.Max(0, folder.Count),
                    cancellationToken);

                await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
                if (folder.Count == 0)
                {
                    await folder.CloseAsync(expunge: false, cancellationToken);
                    continue;
                }

                var cutoff = DateTime.UtcNow.AddMonths(-Math.Max(1, account.SyncLookbackMonths));
                var uids = await folder.SearchAsync(SearchQuery.DeliveredAfter(cutoff), cancellationToken);
                var recentUids = uids.Count > MaxMessagesPerFolder
                    ? uids.Skip(uids.Count - MaxMessagesPerFolder).ToList()
                    : uids.ToList();

                if (recentUids.Count > 0)
                {
                    var summaries = await folder.FetchAsync(
                        recentUids,
                        MessageSummaryItems.UniqueId |
                        MessageSummaryItems.Envelope |
                        MessageSummaryItems.References |
                        MessageSummaryItems.Flags |
                        MessageSummaryItems.InternalDate |
                        MessageSummaryItems.Size,
                        cancellationToken);

                    foreach (var summary in summaries)
                    {
                        var envelope = summary.Envelope;
                        var sender = envelope?.From?.Mailboxes.FirstOrDefault();
                        var recipients = envelope?.To?.Mailboxes
                            .Select(address => address.Address)
                            .Where(address => !string.IsNullOrWhiteSpace(address));
                        var receivedAt = summary.InternalDate ?? envelope?.Date;
                        var references = summary.References?.ToArray() ?? [];
                        var threadKey = MailMessage.CreateThreadKey(
                            envelope?.MessageId,
                            envelope?.InReplyTo,
                            references,
                            envelope?.Subject);

                        await database.UpsertMessageAsync(
                            new MailMessage(
                                0,
                                accountId,
                                folderId,
                                summary.UniqueId.Id,
                                envelope?.MessageId,
                                envelope?.Subject,
                                sender?.Name,
                                sender?.Address,
                                recipients is null ? null : string.Join(", ", recipients),
                                receivedAt,
                                summary.Flags?.HasFlag(MessageFlags.Seen) == true,
                                summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
                                summary.Size is null ? null : checked((long)summary.Size.Value),
                                InReplyTo: envelope?.InReplyTo,
                                References: MailMessage.SerializeReferences(references),
                                ThreadKey: threadKey),
                            cancellationToken);
                    }

                    messageCount += summaries.Count;
                }

                await folder.CloseAsync(expunge: false, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                warnings.Add($"{folder.FullName}: {exception.Message}");
            }
        }

        await client.DisconnectAsync(true, cancellationToken);
        ProgressChanged?.Invoke(
            this,
            new MailSyncProgress("Complete", $"{messageCount} messages synchronized", remoteFolders.Count, remoteFolders.Count));
        return new MailSyncResult(accountId, remoteFolders.Count, messageCount, warnings);
    }

    private async Task<MailSyncResult> SyncPop3Async(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        var credential = await secretStore.GetAsync(account.Id, "pop3") ??
                         throw new InvalidOperationException("The POP3 password is missing from the system keyring.");
        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "POP3",
            $"account:{account.Id}:sync");
        using var client = CreatePop3Client(protocolLog, account);
        ProgressChanged?.Invoke(this, new MailSyncProgress("Connecting", account.ImapHost, 0, 0));
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);

        var folderId = await database.UpsertFolderAsync(
            account.Id, "Inbox", "INBOX", "inbox", 0, client.Count, cancellationToken);
        var start = Math.Max(0, client.Count - MaxMessagesPerFolder);
        var synchronized = 0;
        for (var index = start; index < client.Count; index++)
        {
            ProgressChanged?.Invoke(
                this,
                new MailSyncProgress("Synchronizing Inbox", $"{index + 1} of {client.Count}", index - start, client.Count - start));
            var message = await client.GetMessageAsync(index, cancellationToken);
            var sender = message.From.Mailboxes.FirstOrDefault();
            var recipients = message.To.Mailboxes.Select(mailbox => mailbox.Address);
            var uid = StablePop3Uid(await client.GetMessageUidAsync(index, cancellationToken));
            var references = message.References.ToArray();
            var messageId = await database.UpsertMessageAsync(
                new MailMessage(
                    0,
                    account.Id,
                    folderId,
                    uid,
                    message.MessageId,
                    message.Subject,
                    sender?.Name,
                    sender?.Address,
                    string.Join(", ", recipients),
                    message.Date,
                    false,
                    false,
                    null,
                    InReplyTo: message.InReplyTo,
                    References: MailMessage.SerializeReferences(references),
                    ThreadKey: MailMessage.CreateThreadKey(
                        message.MessageId,
                        message.InReplyTo,
                        references,
                        message.Subject)),
                cancellationToken);
            var text = message.TextBody;
            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(message.HtmlBody))
                text = HtmlToPlainText(message.HtmlBody);
            await database.UpsertMessageBodyAsync(
                messageId,
                text,
                message.HtmlBody,
                message.Attachments.Select((attachment, index) =>
                    ToAttachmentMetadata(attachment, index)).ToList(),
                cancellationToken);
            synchronized++;
        }

        await client.DisconnectAsync(true, cancellationToken);
        ProgressChanged?.Invoke(
            this,
            new MailSyncProgress("Complete", $"{synchronized} messages synchronized", synchronized, synchronized));
        return new MailSyncResult(account.Id, 1, synchronized, []);
    }

    public Task<MessageBody> GetMessageBodyAsync(
        long messageId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"imap-body:{messageId}",
            token => GetMessageBodyCoreAsync(messageId, token),
            cancellationToken);

    public Task<string> GetMessageSourceAsync(
        long messageId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"mail-source:{messageId}",
            token => GetMessageSourceCoreAsync(messageId, token),
            cancellationToken);

    private async Task<string> GetMessageSourceCoreAsync(
        long messageId,
        CancellationToken cancellationToken)
    {
        var location = await database.GetMessageLocationAsync(messageId, cancellationToken) ??
                       throw new InvalidOperationException("The message was not found.");
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken) ??
                      throw new InvalidOperationException("The message account was not found.");
        var protocol = account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase)
            ? "pop3"
            : "imap";
        var credential = await secretStore.GetAsync(account.Id, protocol) ??
                         throw new InvalidOperationException($"The {protocol.ToUpperInvariant()} password is missing.");

        if (protocol == "pop3")
        {
            using var pop3ProtocolLog = MailProtocolLogging.Create(
                logs,
                "POP3",
                $"account:{account.Id}:message-source:{messageId}");
            using var pop3 = CreatePop3Client(pop3ProtocolLog, account);
            await pop3.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
                cancellationToken);
            await pop3.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
            for (var index = 0; index < pop3.Count; index++)
            {
                var serverUid = await pop3.GetMessageUidAsync(index, cancellationToken);
                if (StablePop3Uid(serverUid) != location.Uid)
                    continue;
                await using var stream = await pop3.GetStreamAsync(index, headersOnly: false, cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8, true);
                var source = await reader.ReadToEndAsync(cancellationToken);
                await pop3.DisconnectAsync(true, cancellationToken);
                return source;
            }
            throw new InvalidOperationException("The message is no longer available on the POP3 server.");
        }

        using var imapProtocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:message-source:{messageId}");
        using var imap = CreateImapClient(imapProtocolLog, account);
        await imap.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await imap.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
        var folder = await imap.GetFolderAsync(location.FolderPath, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        await using var rawStream = await folder.GetStreamAsync(new UniqueId(location.Uid), cancellationToken);
        using var rawReader = new StreamReader(rawStream, Encoding.UTF8, true);
        var rawSource = await rawReader.ReadToEndAsync(cancellationToken);
        await imap.DisconnectAsync(true, cancellationToken);
        return rawSource;
    }

    private async Task<MessageBody> GetMessageBodyCoreAsync(
        long messageId,
        CancellationToken cancellationToken)
    {
        var cached = await database.GetMessageBodyAsync(messageId, cancellationToken);
        if (cached is not null && (!string.IsNullOrWhiteSpace(cached.TextContent) ||
                                   !string.IsNullOrWhiteSpace(cached.HtmlContent)) &&
            !ContainsUnresolvedInlineImage(cached.HtmlContent))
        {
            return cached;
        }

        var location = await database.GetMessageLocationAsync(messageId, cancellationToken) ??
                       throw new InvalidOperationException($"Message {messageId} was not found.");
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {location.AccountId} was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The POP3 message body was not cached during synchronization.");

        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException("The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:message-body:{messageId}");
        using var client = CreateImapClient(protocolLog, account);
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);

        var folder = await client.GetFolderAsync(location.FolderPath, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var message = await folder.GetMessageAsync(new UniqueId(location.Uid), cancellationToken);

        var attachments = message.Attachments.Select((attachment, index) =>
            ToAttachmentMetadata(attachment, index)).ToList();
        var resolvedHtml = await ResolveInlineImagesAsync(
            message,
            cancellationToken);
        var text = message.TextBody;
        if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(resolvedHtml))
            text = HtmlToPlainText(resolvedHtml);

        await database.UpsertMessageBodyAsync(
            messageId,
            text,
            resolvedHtml,
            attachments,
            cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        return await database.GetMessageBodyAsync(messageId, cancellationToken) ??
               new MessageBody(messageId, text, resolvedHtml, []);
    }

    public Task SaveAttachmentAsync(
        long messageId,
        long attachmentId,
        Stream destination,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"mail-attachment:{messageId}:{attachmentId}",
            token => SaveAttachmentCoreAsync(messageId, attachmentId, destination, token),
            cancellationToken);

    private async Task SaveAttachmentCoreAsync(
        long messageId,
        long attachmentId,
        Stream destination,
        CancellationToken cancellationToken)
    {
        var attachment = await database.GetAttachmentAsync(attachmentId, cancellationToken) ??
                         throw new InvalidOperationException("The attachment was not found.");
        if (attachment.MessageId != messageId)
            throw new InvalidOperationException("The attachment does not belong to this message.");

        var message = await FetchMessageAsync(messageId, cancellationToken);
        var parts = message.Attachments.ToList();
        MimeEntity? entity = attachment.PartIndex >= 0 && attachment.PartIndex < parts.Count
            ? parts[attachment.PartIndex]
            : null;
        if (entity is null || !AttachmentMatches(entity, attachment))
            entity = parts.FirstOrDefault(candidate => AttachmentMatches(candidate, attachment));
        if (entity is null)
            throw new InvalidOperationException(
                "The attachment is no longer available on the mail server.");

        destination.SetLength(0);
        if (entity is MimePart { Content: { } content })
            await content.DecodeToAsync(destination, cancellationToken);
        else if (entity is MessagePart { Message: { } attachedMessage })
            await attachedMessage.WriteToAsync(destination, cancellationToken);
        else
            await entity.WriteToAsync(destination, cancellationToken);
        await destination.FlushAsync(cancellationToken);
    }

    private async Task<MimeMessage> FetchMessageAsync(
        long messageId,
        CancellationToken cancellationToken)
    {
        var location = await database.GetMessageLocationAsync(messageId, cancellationToken) ??
                       throw new InvalidOperationException("The message was not found.");
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken) ??
                      throw new InvalidOperationException("The message account was not found.");
        var isPop3 = account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase);
        var protocol = isPop3 ? "pop3" : "imap";
        var credential = await secretStore.GetAsync(account.Id, protocol) ??
                         throw new InvalidOperationException(
                             $"The {protocol.ToUpperInvariant()} password is missing.");

        if (isPop3)
        {
            using var protocolLog = MailProtocolLogging.Create(
                logs, "POP3", $"account:{account.Id}:attachment:{messageId}");
            using var client = CreatePop3Client(protocolLog, account);
            await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
                cancellationToken);
            await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
            for (var index = 0; index < client.Count; index++)
            {
                var serverUid = await client.GetMessageUidAsync(index, cancellationToken);
                if (StablePop3Uid(serverUid) != location.Uid)
                    continue;
                var message = await client.GetMessageAsync(index, cancellationToken);
                await client.DisconnectAsync(true, cancellationToken);
                return message;
            }
            throw new InvalidOperationException("The message is no longer available on the POP3 server.");
        }

        using var imapLog = MailProtocolLogging.Create(
            logs, "IMAP", $"account:{account.Id}:attachment:{messageId}");
        using var imap = CreateImapClient(imapLog, account);
        await imap.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await imap.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
        var folder = await imap.GetFolderAsync(location.FolderPath, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var result = await folder.GetMessageAsync(new UniqueId(location.Uid), cancellationToken);
        await imap.DisconnectAsync(true, cancellationToken);
        return result;
    }

    private static bool AttachmentMatches(MimeEntity entity, MessageAttachment attachment)
    {
        var metadata = ToAttachmentMetadata(entity, attachment.PartIndex);
        return string.Equals(metadata.FileName, attachment.FileName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(metadata.ContentType, attachment.ContentType, StringComparison.OrdinalIgnoreCase) &&
               (attachment.Size is null || metadata.Size is null || attachment.Size == metadata.Size);
    }

    public async Task MarkReadAsync(
        long messageId,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        var location = await backgroundJobs.RunAsync(
            $"local-message:{messageId}",
            async token =>
            {
                var current = await database.GetMessageLocationAsync(messageId, token);
                await database.SetMessageReadAsync(messageId, isRead, token);
                return current;
            },
            cancellationToken);
        if (location is null)
            return;

        QueueConfirmation(
            location.Value.AccountId,
            messageId,
            isRead ? "mark read" : "mark unread",
            token => MarkReadOnServerAsync(location.Value, isRead, token),
            afterReconciliation: token =>
                ClearConfirmedReadStateAsync(location.Value.AccountId, messageId, isRead, token),
            reconcileAccount: false,
            refreshMailbox: false);
    }

    public async Task MarkReadManyAsync(
        IReadOnlyCollection<long> messageIds,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return;

        var locations = await backgroundJobs.RunAsync(
            $"local-bulk-read:{string.Join('-', ids)}",
            async token =>
            {
                var result = new List<(
                    long MessageId,
                    long AccountId,
                    string FolderPath,
                    uint Uid)>();
                foreach (var messageId in ids)
                {
                    var location =
                        await database.GetMessageLocationAsync(
                            messageId,
                            token) ??
                        throw new InvalidOperationException(
                            $"Message {messageId} was not found.");
                    result.Add((
                        messageId,
                        location.AccountId,
                        location.FolderPath,
                        location.Uid));
                }
                if (result.Select(item => item.AccountId).Distinct().Count() != 1)
                    throw new InvalidOperationException(
                        "Messages from different accounts cannot be updated together.");
                await database.SetMessagesReadAsync(ids, isRead, token);
                return result;
            },
            cancellationToken);

        var accountId = locations[0].AccountId;
        QueueConfirmation(
            accountId,
            locations[0].MessageId,
            isRead
                ? $"mark {locations.Count} messages read"
                : $"mark {locations.Count} messages unread",
            token => MarkReadManyOnServerAsync(
                accountId,
                locations,
                isRead,
                token),
            afterReconciliation: async token =>
            {
                foreach (var location in locations)
                {
                    await database.ClearPendingMessageReadStateAsync(
                        location.MessageId,
                        isRead,
                        token);
                }
            },
            reconcileAccount: false,
            refreshMailbox: false);
    }

    private async Task ApplyPendingReadMutationsAsync(
        ImapClient client,
        long accountId,
        CancellationToken cancellationToken)
    {
        var mutations = await database.GetPendingReadMutationsAsync(accountId, cancellationToken);
        foreach (var group in mutations.GroupBy(item => item.FolderPath, StringComparer.OrdinalIgnoreCase))
        {
            var folder = await client.GetFolderAsync(group.Key, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            foreach (var mutation in group)
            {
                var uid = new UniqueId(mutation.Uid);
                if (mutation.IsRead)
                    await folder.AddFlagsAsync(uid, MessageFlags.Seen, silent: true, cancellationToken);
                else
                    await folder.RemoveFlagsAsync(uid, MessageFlags.Seen, silent: true, cancellationToken);
                await database.ClearPendingMessageReadStateAsync(
                    mutation.MessageId,
                    mutation.IsRead,
                    cancellationToken);
            }
            await folder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    private async Task ClearConfirmedReadStateAsync(
        long accountId,
        long messageId,
        bool expectedState,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken);
        if (account?.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase) == true)
            return;
        await database.ClearPendingMessageReadStateAsync(messageId, expectedState, cancellationToken);
    }

    private async Task MarkReadOnServerAsync(
        (long AccountId, string FolderPath, uint Uid) location,
        bool isRead,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken);
        if (account?.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase) == true)
            return;
        var credential = await secretStore.GetAsync(location.AccountId, "imap");
        if (account is null || credential is null)
            return;

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{location.AccountId}:mark-{(isRead ? "read" : "unread")}");
        using var client = CreateImapClient(protocolLog, account);
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Value.Username, credential.Value.Secret, cancellationToken);
        var folder = await client.GetFolderAsync(location.FolderPath, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uid = new UniqueId(location.Uid);
        if (isRead)
            await folder.AddFlagsAsync(uid, MessageFlags.Seen, silent: true, cancellationToken);
        else
            await folder.RemoveFlagsAsync(uid, MessageFlags.Seen, silent: true, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task MarkReadManyOnServerAsync(
        long accountId,
        IReadOnlyCollection<(
            long MessageId,
            long AccountId,
            string FolderPath,
            uint Uid)> locations,
        bool isRead,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(
            accountId,
            cancellationToken);
        if (account?.IncomingProtocol.Equals(
                "pop3",
                StringComparison.OrdinalIgnoreCase) == true)
            return;
        var credential = await secretStore.GetAsync(accountId, "imap");
        if (account is null || credential is null)
            return;

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{accountId}:bulk-mark-{(isRead ? "read" : "unread")}");
        using var client = CreateImapClient(protocolLog, account);
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(
            credential.Value.Username,
            credential.Value.Secret,
            cancellationToken);
        foreach (var group in locations.GroupBy(
                     location => location.FolderPath,
                     StringComparer.OrdinalIgnoreCase))
        {
            var folder = await client.GetFolderAsync(
                group.Key,
                cancellationToken);
            await folder.OpenAsync(
                FolderAccess.ReadWrite,
                cancellationToken);
            var uids = group
                .Select(location => new UniqueId(location.Uid))
                .Distinct()
                .ToArray();
            if (isRead)
            {
                await folder.AddFlagsAsync(
                    uids,
                    MessageFlags.Seen,
                    silent: true,
                    cancellationToken);
            }
            else
            {
                await folder.RemoveFlagsAsync(
                    uids,
                    MessageFlags.Seen,
                    silent: true,
                    cancellationToken);
            }
        }
        await client.DisconnectAsync(true, cancellationToken);
    }

    public Task ArchiveAsync(long messageId, CancellationToken cancellationToken = default) =>
        MoveToSpecialFolderOptimisticallyAsync(messageId, "archive", SpecialFolder.Archive, cancellationToken);

    public Task DeleteAsync(long messageId, CancellationToken cancellationToken = default) =>
        MoveToSpecialFolderOptimisticallyAsync(messageId, "trash", SpecialFolder.Trash, cancellationToken);

    public async Task<int> DeleteThreadAsync(
        MailMessage representative,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(representative.ThreadKey) ||
            representative.ThreadCount <= 1)
        {
            await DeleteAsync(representative.Id, cancellationToken);
            return 1;
        }

        var messages = await backgroundJobs.RunAsync(
            $"thread-read:{representative.AccountId}:{representative.ThreadKey}",
            token => database.GetThreadMessagesAsync(
                representative.AccountId,
                representative.ThreadKey,
                token),
            cancellationToken);
        var trash = await backgroundJobs.RunAsync(
            $"local-folders:{representative.AccountId}",
            token => database.GetFolderByTypeAsync(
                representative.AccountId,
                "trash",
                token),
            cancellationToken) ?? throw new InvalidOperationException(
            "The account does not expose a trash folder.");

        // From a normal folder, move every non-trash member of the conversation
        // to Trash. From Trash, permanently delete only the members already
        // visible there; unrelated copies in Sent/Archive remain untouched.
        var deletingPermanently = representative.FolderId == trash.Id;
        var targets = messages
            .Where(message => deletingPermanently
                ? message.FolderId == trash.Id
                : message.FolderId != trash.Id)
            .GroupBy(message => message.Id)
            .Select(group => group.First())
            .ToArray();
        if (targets.Length == 0)
            return 0;

        var locations = new List<(long MessageId, long AccountId, string FolderPath, uint Uid)>();
        foreach (var message in targets)
        {
            var location = await backgroundJobs.RunAsync(
                $"local-message:{message.Id}",
                token => database.GetMessageLocationAsync(message.Id, token),
                cancellationToken) ?? throw new InvalidOperationException(
                $"Message {message.Id} was not found.");
            locations.Add((message.Id, location.AccountId, location.FolderPath, location.Uid));
            if (message.FolderId != trash.Id)
                await ApplyLocalMoveAsync(message.Id, trash, cancellationToken);
        }

        QueueConfirmation(
            representative.AccountId,
            representative.Id,
            deletingPermanently ? "delete thread permanently" : "move thread to Trash",
            async token =>
            {
                await MoveThreadToTrashOnServerAsync(
                    locations,
                    trash.Path,
                    token);
                foreach (var location in locations)
                    await database.DeleteCachedMessageAsync(location.MessageId, token);
                await database.DeleteCachedMessagesAtLocationsAsync(
                    locations
                        .Select(location => (
                            location.FolderPath,
                            location.Uid))
                        .ToArray(),
                    representative.AccountId,
                    token);
            });
        return targets.Length;
    }

    public async Task<int> DeleteThreadsManyAsync(
        IReadOnlyCollection<MailMessage> representatives,
        CancellationToken cancellationToken = default)
    {
        var selected = representatives
            .DistinctBy(message =>
                string.IsNullOrWhiteSpace(message.ThreadKey)
                    ? $"message:{message.Id}"
                    : $"thread:{message.AccountId}:{message.ThreadKey}")
            .ToArray();
        if (selected.Length == 0)
            return 0;
        var accountIds = selected
            .Select(message => message.AccountId)
            .Distinct()
            .ToArray();
        if (accountIds.Length != 1)
            throw new InvalidOperationException(
                "Messages from different accounts cannot be deleted together.");
        var accountId = accountIds[0];
        var trash = await backgroundJobs.RunAsync(
            $"local-folders:{accountId}",
            token => database.GetFolderByTypeAsync(
                accountId,
                "trash",
                token),
            cancellationToken) ?? throw new InvalidOperationException(
            "The account does not expose a trash folder.");

        var targets = await backgroundJobs.RunAsync(
            $"local-bulk-delete-targets:{accountId}",
            async token =>
            {
                var result = new List<MailMessage>();
                foreach (var representative in selected)
                {
                    if (string.IsNullOrWhiteSpace(
                            representative.ThreadKey) ||
                        representative.ThreadCount <= 1)
                    {
                        result.Add(representative);
                        continue;
                    }

                    var thread = await database.GetThreadMessagesAsync(
                        representative.AccountId,
                        representative.ThreadKey,
                        token);
                    var permanentlyDeleting =
                        representative.FolderId == trash.Id;
                    result.AddRange(thread.Where(message =>
                        permanentlyDeleting
                            ? message.FolderId == trash.Id
                            : message.FolderId != trash.Id));
                }
                return result
                    .DistinctBy(message => message.Id)
                    .ToArray();
            },
            cancellationToken);
        if (targets.Length == 0)
            return 0;

        var locations = await backgroundJobs.RunAsync(
            $"local-bulk-delete:{accountId}",
            async token =>
            {
                var result = new List<(
                    long MessageId,
                    long AccountId,
                    string FolderPath,
                    uint Uid)>();
                foreach (var target in targets)
                {
                    var location =
                        await database.GetMessageLocationAsync(
                            target.Id,
                            token) ??
                        throw new InvalidOperationException(
                            $"Message {target.Id} was not found.");
                    result.Add((
                        target.Id,
                        location.AccountId,
                        location.FolderPath,
                        location.Uid));
                }

                var movingIds = targets
                    .Where(message => message.FolderId != trash.Id)
                    .Select(message => message.Id)
                    .ToArray();
                if (movingIds.Length > 0)
                {
                    await database.MoveCachedMessagesAsync(
                        movingIds,
                        trash.Id,
                        token);
                }
                var permanentIds = targets
                    .Where(message => message.FolderId == trash.Id)
                    .Select(message => message.Id)
                    .ToArray();
                if (permanentIds.Length > 0)
                {
                    await database.DeleteCachedMessagesAsync(
                        permanentIds,
                        token);
                }
                return result;
            },
            cancellationToken);

        QueueConfirmation(
            accountId,
            locations[0].MessageId,
            $"delete {targets.Length} messages",
            async token =>
            {
                await MoveManyOnServerAsync(
                    accountId,
                    locations,
                    trash.Path,
                    SpecialFolder.Trash,
                    token);
                await database.DeleteCachedMessagesAsync(
                    locations.Select(location => location.MessageId).ToArray(),
                    token);
                await database.DeleteCachedMessagesAtLocationsAsync(
                    locations
                        .Select(location => (
                            location.FolderPath,
                            location.Uid))
                        .ToArray(),
                    accountId,
                    token);
            });
        return targets.Length;
    }

    public async Task MoveAsync(
        long messageId,
        LlamaMail.Models.MailFolder destination,
        CancellationToken cancellationToken = default)
    {
        var location = await ApplyLocalMoveAsync(messageId, destination, cancellationToken);
        if (location.FolderPath.Equals(destination.Path, StringComparison.OrdinalIgnoreCase))
            return;
        QueueConfirmation(
            location.AccountId,
            messageId,
            $"move to {destination.DisplayName}",
            async token =>
            {
                await MoveOnServerAsync(location, destination.Path, token);
                await database.DeleteCachedMessagesAtLocationsAsync(
                    [(location.FolderPath, location.Uid)],
                    location.AccountId,
                    token);
            },
            removeTemporaryMessage: true);
    }

    public Task MoveManyAsync(
        IReadOnlyCollection<long> messageIds,
        LlamaMail.Models.MailFolder destination,
        CancellationToken cancellationToken = default) =>
        MoveManyOptimisticallyAsync(
            messageIds,
            destination,
            $"move {messageIds.Count} messages to {destination.DisplayName}",
            null,
            cancellationToken);

    public async Task ArchiveManyAsync(
        IReadOnlyCollection<long> messageIds,
        CancellationToken cancellationToken = default)
    {
        var firstId = messageIds.FirstOrDefault();
        if (firstId == 0)
            return;
        var location = await backgroundJobs.RunAsync(
            $"local-message:{firstId}",
            token => database.GetMessageLocationAsync(firstId, token),
            cancellationToken) ?? throw new InvalidOperationException(
            "The message was not found.");
        var destination = await backgroundJobs.RunAsync(
            $"local-folders:{location.AccountId}",
            token => database.GetFolderByTypeAsync(
                location.AccountId,
                "archive",
                token),
            cancellationToken) ?? throw new InvalidOperationException(
            "The account does not expose an archive folder.");
        await MoveManyOptimisticallyAsync(
            messageIds,
            destination,
            $"archive {messageIds.Count} messages",
            SpecialFolder.Archive,
            cancellationToken);
    }

    private async Task MoveManyOptimisticallyAsync(
        IReadOnlyCollection<long> messageIds,
        LlamaMail.Models.MailFolder destination,
        string action,
        SpecialFolder? specialFolder,
        CancellationToken cancellationToken)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return;
        var locations = await backgroundJobs.RunAsync(
            $"local-bulk-move:{destination.AccountId}",
            token => database.MoveCachedMessagesAsync(
                ids,
                destination.Id,
                token),
            cancellationToken);
        if (locations.Count == 0)
            return;

        QueueConfirmation(
            destination.AccountId,
            locations[0].MessageId,
            action,
            async token =>
            {
                await MoveManyOnServerAsync(
                    destination.AccountId,
                    locations,
                    destination.Path,
                    specialFolder,
                    token);
                foreach (var location in locations)
                {
                    await database.DeleteCachedMessageAsync(
                        location.MessageId,
                        token);
                }
                await database.DeleteCachedMessagesAtLocationsAsync(
                    locations
                        .Select(location => (
                            location.FolderPath,
                            location.Uid))
                        .ToArray(),
                    destination.AccountId,
                    token);
            });
    }

    private async Task MoveManyOnServerAsync(
        long accountId,
        IReadOnlyCollection<(
            long MessageId,
            long AccountId,
            string FolderPath,
            uint Uid)> locations,
        string destinationPath,
        SpecialFolder? specialFolder,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(
            accountId,
            cancellationToken) ?? throw new InvalidOperationException(
            "The message account was not found.");
        if (account.IncomingProtocol.Equals(
                "pop3",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "POP3 does not support server-side folder moves.");
        var credential = await secretStore.GetAsync(accountId, "imap") ??
                         throw new InvalidOperationException(
                             "The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{accountId}:bulk-move:{locations.Count}");
        using var client = CreateImapClient(protocolLog, account);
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
        var target = specialFolder is null
            ? await client.GetFolderAsync(
                destinationPath,
                cancellationToken)
            : client.GetFolder(specialFolder.Value) ??
              await client.GetFolderAsync(
                  destinationPath,
                  cancellationToken);
        foreach (var group in locations.GroupBy(
                     location => location.FolderPath,
                     StringComparer.OrdinalIgnoreCase))
        {
            var source = await client.GetFolderAsync(
                group.Key,
                cancellationToken);
            await source.OpenAsync(
                FolderAccess.ReadWrite,
                cancellationToken);
            var uids = group
                .Select(location => new UniqueId(location.Uid))
                .Distinct()
                .ToArray();
            if (string.Equals(
                    source.FullName,
                    target.FullName,
                    StringComparison.OrdinalIgnoreCase))
            {
                await source.AddFlagsAsync(
                    uids,
                    MessageFlags.Deleted,
                    silent: true,
                    cancellationToken);
                await source.ExpungeAsync(uids, cancellationToken);
            }
            else
            {
                await source.MoveToAsync(
                    uids,
                    target,
                    cancellationToken);
            }
        }
        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task<(long AccountId, string FolderPath, uint Uid)> ApplyLocalMoveAsync(
        long messageId,
        LlamaMail.Models.MailFolder destination,
        CancellationToken cancellationToken)
    {
        return await backgroundJobs.RunAsync(
            $"local-message:{messageId}",
            async token =>
            {
                var location = await database.GetMessageLocationAsync(messageId, token) ??
                               throw new InvalidOperationException("The message was not found.");
                if (location.AccountId != destination.AccountId)
                    throw new InvalidOperationException("Messages cannot be moved between accounts.");
                if (!location.FolderPath.Equals(destination.Path, StringComparison.OrdinalIgnoreCase))
                    await database.MoveCachedMessageAsync(messageId, destination.Id, token);
                return location;
            },
            cancellationToken);
    }

    private async Task MoveOnServerAsync(
        (long AccountId, string FolderPath, uint Uid) location,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (location.FolderPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase))
            return;
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken) ??
                      throw new InvalidOperationException("The message account was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("POP3 does not support server-side folder moves.");
        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException("The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:move:{location.Uid}");
        using var client = CreateImapClient(protocolLog, account);
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);
        var source = await client.GetFolderAsync(location.FolderPath, cancellationToken);
        var destination = await client.GetFolderAsync(destinationPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        await source.MoveToAsync(new UniqueId(location.Uid), destination, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task MoveToSpecialFolderOptimisticallyAsync(
        long messageId,
        string localFolderType,
        SpecialFolder destination,
        CancellationToken cancellationToken)
    {
        var location = await backgroundJobs.RunAsync(
            $"local-message:{messageId}",
            token => database.GetMessageLocationAsync(messageId, token),
            cancellationToken) ?? throw new InvalidOperationException("The message was not found.");
        var localDestination = await backgroundJobs.RunAsync(
            $"local-folders:{location.AccountId}",
            token => database.GetFolderByTypeAsync(location.AccountId, localFolderType, token),
            cancellationToken) ?? throw new InvalidOperationException(
            $"The account does not expose a {localFolderType} folder.");

        await ApplyLocalMoveAsync(messageId, localDestination, cancellationToken);
        QueueConfirmation(
            location.AccountId,
            messageId,
            localFolderType == "trash" ? "move to Trash" : "archive",
            async token =>
            {
                await MoveToSpecialFolderOnServerAsync(
                    location,
                    destination,
                    localDestination.Path,
                    token);
                await database.DeleteCachedMessagesAtLocationsAsync(
                    [(location.FolderPath, location.Uid)],
                    location.AccountId,
                    token);
            },
            removeTemporaryMessage: true);
    }

    private async Task MoveToSpecialFolderOnServerAsync(
        (long AccountId, string FolderPath, uint Uid) location,
        SpecialFolder destination,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(location.AccountId, cancellationToken) ??
                      throw new InvalidOperationException("The message account was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("POP3 does not support server-side archive or trash folders.");
        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException("The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:{destination}:{location.Uid}");
        using var client = CreateImapClient(protocolLog, account);
        await client.ConnectAsync(
            account.ImapHost,
            account.ImapPort,
            account.ImapSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            cancellationToken);
        await client.AuthenticateAsync(credential.Username, credential.Secret, cancellationToken);

        var source = await client.GetFolderAsync(location.FolderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uid = new UniqueId(location.Uid);
        var target = client.GetFolder(destination);
        if (target is null)
            target = await client.GetFolderAsync(
                destinationPath,
                cancellationToken);

        if (string.Equals(source.FullName, target.FullName, StringComparison.OrdinalIgnoreCase))
        {
            await source.AddFlagsAsync(uid, MessageFlags.Deleted, silent: true, cancellationToken);
            await source.ExpungeAsync([uid], cancellationToken);
        }
        else
        {
            await source.MoveToAsync(uid, target, cancellationToken);
        }

        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task MoveThreadToTrashOnServerAsync(
        IReadOnlyList<(long MessageId, long AccountId, string FolderPath, uint Uid)> locations,
        string trashPath,
        CancellationToken cancellationToken)
    {
        if (locations.Count == 0)
            return;
        var accountId = locations[0].AccountId;
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException("The message account was not found.");
        if (account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "POP3 does not support server-side thread deletion.");
        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException(
                             "The IMAP password is missing from the system keyring.");

        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:delete-thread:{locations.Count}");
        using var client = CreateImapClient(protocolLog, account);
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
        var target = client.GetFolder(SpecialFolder.Trash) ??
                     await client.GetFolderAsync(trashPath, cancellationToken);

        foreach (var group in locations.GroupBy(
                     location => location.FolderPath,
                     StringComparer.OrdinalIgnoreCase))
        {
            var source = await client.GetFolderAsync(group.Key, cancellationToken);
            await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            var uids = group
                .Select(location => new UniqueId(location.Uid))
                .Distinct()
                .ToArray();
            if (string.Equals(
                    source.FullName,
                    target.FullName,
                    StringComparison.OrdinalIgnoreCase))
            {
                await source.AddFlagsAsync(
                    uids,
                    MessageFlags.Deleted,
                    silent: true,
                    cancellationToken);
                await source.ExpungeAsync(uids, cancellationToken);
            }
            else
            {
                foreach (var uid in uids)
                    await source.MoveToAsync(uid, target, cancellationToken);
            }
        }

        await client.DisconnectAsync(true, cancellationToken);
    }

    private void QueueConfirmation(
        long accountId,
        long messageId,
        string action,
        Func<CancellationToken, Task> serverOperation,
        bool removeTemporaryMessage = false,
        Func<CancellationToken, Task>? afterReconciliation = null,
        bool reconcileAccount = true,
        bool refreshMailbox = true)
    {
        _ = ConfirmMutationAsync();
        return;

        async Task ConfirmMutationAsync()
        {
            try
            {
                await backgroundJobs.RunAsync(
                    $"mail-account:{accountId}",
                    async token =>
                    {
                        await serverOperation(token);
                        if (removeTemporaryMessage)
                            await database.DeleteCachedMessageAsync(messageId, token);
                        if (reconcileAccount)
                            await SyncAccountCoreAsync(accountId, token);
                        if (afterReconciliation is not null)
                            await afterReconciliation(token);
                    });
                MutationCompleted?.Invoke(
                    this,
                    new MailMutationResult(
                        accountId,
                        action,
                        true,
                        RequiresMailboxRefresh: refreshMailbox));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                MutationCompleted?.Invoke(
                    this,
                    new MailMutationResult(
                        accountId,
                        action,
                        false,
                        exception.Message,
                        refreshMailbox));
            }
        }
    }

    private static string? InferFolderType(IMailFolder folder)
    {
        var attributes = folder.Attributes;
        if (attributes.HasFlag(FolderAttributes.Inbox) ||
            folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
            return "inbox";
        if (attributes.HasFlag(FolderAttributes.Sent))
            return "sent";
        if (attributes.HasFlag(FolderAttributes.Drafts))
            return "drafts";
        if (attributes.HasFlag(FolderAttributes.Archive))
            return "archive";
        if (attributes.HasFlag(FolderAttributes.Trash))
            return "trash";
        if (attributes.HasFlag(FolderAttributes.Junk))
            return "junk";
        var leaf = folder.Name.Trim();
        if (leaf.Equals("Archive", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Archives", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("All Mail", StringComparison.OrdinalIgnoreCase))
            return "archive";
        if (leaf.Equals("Trash", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Deleted Items", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Bin", StringComparison.OrdinalIgnoreCase))
            return "trash";
        if (leaf.Equals("Junk", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Spam", StringComparison.OrdinalIgnoreCase))
            return "junk";
        if (leaf.Equals("Sent", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Sent Items", StringComparison.OrdinalIgnoreCase))
            return "sent";
        if (leaf.Equals("Draft", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Drafts", StringComparison.OrdinalIgnoreCase))
            return "drafts";
        return null;
    }

    private static (string? FileName, string? ContentType, long? Size, int PartIndex) ToAttachmentMetadata(
        MimeEntity attachment,
        int partIndex)
    {
        var fileName = attachment.ContentDisposition?.FileName ?? attachment.ContentType.Name;
        return attachment switch
        {
            MimePart part => (fileName, part.ContentType.MimeType, part.Content?.Stream?.Length, partIndex),
            MessagePart part => (fileName, part.ContentType.MimeType, null, partIndex),
            _ => (fileName, attachment.ContentType.MimeType, null, partIndex)
        };
    }

    private static string HtmlToPlainText(string html)
    {
        var withoutScripts = ScriptAndStyleRegex().Replace(html, " ");
        var withBreaks = BreakRegex().Replace(withoutScripts, "\n");
        var withoutTags = HtmlTagRegex().Replace(withBreaks, " ");
        return WebUtility.HtmlDecode(withoutTags)
            .Replace('\u00a0', ' ')
            .Trim();
    }

    private static bool ContainsUnresolvedInlineImage(string? html) =>
        !string.IsNullOrWhiteSpace(html) &&
        html.Contains("cid:", StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> ResolveInlineImagesAsync(
        MimeMessage message,
        CancellationToken cancellationToken)
    {
        var html = message.HtmlBody;
        if (string.IsNullOrWhiteSpace(html) ||
            !ContainsUnresolvedInlineImage(html))
            return html;

        var inlineImages = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var part in message.BodyParts.OfType<MimePart>())
        {
            if (string.IsNullOrWhiteSpace(part.ContentId) ||
                part.Content is null ||
                !part.ContentType.MediaType.Equals(
                    "image",
                    StringComparison.OrdinalIgnoreCase))
                continue;

            await using var stream = new MemoryStream();
            await part.Content.DecodeToAsync(stream, cancellationToken);
            var contentId = part.ContentId.Trim().Trim('<', '>');
            inlineImages[contentId] =
                $"data:{part.ContentType.MimeType};base64," +
                Convert.ToBase64String(stream.ToArray());
        }

        if (inlineImages.Count == 0)
            return html;

        return Regex.Replace(
            html,
            """cid:(?<id>[^"'\s)>]+)""",
            match =>
            {
                var contentId = Uri.UnescapeDataString(
                    match.Groups["id"].Value.Trim().Trim('<', '>'));
                return inlineImages.TryGetValue(contentId, out var dataUrl)
                    ? dataUrl
                    : match.Value;
            },
            RegexOptions.IgnoreCase);
    }

    private static uint StablePop3Uid(string uid)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uid));
        var value = BitConverter.ToUInt32(hash, 0);
        return value == 0 ? 1u : value;
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptAndStyleRegex();

    [GeneratedRegex(@"<(br|/p|/div|/li|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
