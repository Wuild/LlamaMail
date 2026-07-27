using LlamaMail.Models;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaMail.Infrastructure.Data;

public sealed record PendingReadMutation(
    long MessageId,
    string FolderPath,
    uint Uid,
    bool IsRead);

public sealed class LlamaMailDatabase
{
    private readonly string _connectionString;

    public LlamaMailDatabase(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS accounts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                email TEXT NOT NULL UNIQUE,
                display_name TEXT NOT NULL DEFAULT '',
                provider TEXT NOT NULL DEFAULT 'custom',
                incoming_protocol TEXT NOT NULL DEFAULT 'imap',
                imap_host TEXT NOT NULL,
                imap_port INTEGER NOT NULL,
                imap_secure INTEGER NOT NULL DEFAULT 1,
                imap_username TEXT NOT NULL,
                smtp_host TEXT NOT NULL,
                smtp_port INTEGER NOT NULL,
                smtp_secure INTEGER NOT NULL DEFAULT 1,
                smtp_username TEXT NOT NULL,
                carddav_url TEXT,
                carddav_username TEXT NOT NULL DEFAULT '',
                caldav_url TEXT,
                caldav_username TEXT NOT NULL DEFAULT '',
                sync_email INTEGER NOT NULL DEFAULT 1,
                sync_contacts INTEGER NOT NULL DEFAULT 1,
                sync_calendar INTEGER NOT NULL DEFAULT 1,
                sync_interval_minutes INTEGER NOT NULL DEFAULT 15,
                sync_lookback_months INTEGER NOT NULL DEFAULT 3,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                path TEXT NOT NULL,
                type TEXT,
                unread_count INTEGER NOT NULL DEFAULT 0,
                total_count INTEGER NOT NULL DEFAULT 0,
                UNIQUE(account_id, path)
            );

            CREATE TABLE IF NOT EXISTS messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                uid INTEGER NOT NULL,
                internet_message_id TEXT,
                subject TEXT,
                from_name TEXT,
                from_address TEXT,
                to_address TEXT,
                received_at TEXT,
                is_read INTEGER NOT NULL DEFAULT 0,
                pending_read_state INTEGER,
                is_flagged INTEGER NOT NULL DEFAULT 0,
                size INTEGER,
                in_reply_to TEXT,
                references_header TEXT,
                thread_key TEXT,
                UNIQUE(folder_id, uid)
            );

            CREATE INDEX IF NOT EXISTS ix_messages_folder_date
                ON messages(folder_id, received_at DESC);

            CREATE TABLE IF NOT EXISTS message_bodies (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                text_content TEXT,
                html_content TEXT
            );

            CREATE TABLE IF NOT EXISTS attachments (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                message_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                file_name TEXT,
                content_type TEXT,
                size INTEGER,
                part_index INTEGER NOT NULL DEFAULT -1
            );

            CREATE TABLE IF NOT EXISTS contacts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                source TEXT NOT NULL,
                source_uid TEXT NOT NULL,
                full_name TEXT,
                email TEXT NOT NULL,
                phone TEXT,
                organization TEXT,
                title TEXT,
                note TEXT,
                etag TEXT,
                address_book_url TEXT,
                resource_url TEXT,
                emails_json TEXT NOT NULL DEFAULT '[]',
                phones_json TEXT NOT NULL DEFAULT '[]',
                addresses_json TEXT NOT NULL DEFAULT '[]',
                websites_json TEXT NOT NULL DEFAULT '[]',
                last_seen_sync TEXT NOT NULL,
                UNIQUE(account_id, source, source_uid, email)
            );

            CREATE INDEX IF NOT EXISTS ix_contacts_account_name
                ON contacts(account_id, full_name, email);

            CREATE TABLE IF NOT EXISTS contact_address_books (
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                url TEXT NOT NULL,
                name TEXT NOT NULL,
                last_seen_sync TEXT NOT NULL,
                PRIMARY KEY(account_id, url)
            );

            CREATE TABLE IF NOT EXISTS local_drafts (
                session_id TEXT PRIMARY KEY,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                message_id INTEGER REFERENCES messages(id) ON DELETE CASCADE,
                recipients TEXT,
                cc TEXT,
                bcc TEXT,
                subject TEXT,
                body TEXT,
                html_body TEXT,
                in_reply_to TEXT,
                references_json TEXT NOT NULL DEFAULT '[]',
                attachments_json TEXT NOT NULL DEFAULT '[]',
                updated_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_local_drafts_account_updated
                ON local_drafts(account_id, updated_at DESC);

            CREATE TABLE IF NOT EXISTS calendar_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                calendar_name TEXT NOT NULL,
                source_uid TEXT NOT NULL,
                summary TEXT NOT NULL,
                description TEXT,
                location TEXT,
                starts_at TEXT NOT NULL,
                ends_at TEXT NOT NULL,
                is_all_day INTEGER NOT NULL DEFAULT 0,
                etag TEXT,
                last_seen_sync TEXT NOT NULL,
                UNIQUE(account_id, calendar_name, source_uid)
            );

            CREATE INDEX IF NOT EXISTS ix_calendar_events_account_start
                ON calendar_events(account_id, starts_at);

            CREATE TABLE IF NOT EXISTS mail_filters (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                run_on_incoming INTEGER NOT NULL DEFAULT 1,
                match_mode TEXT NOT NULL DEFAULT 'all',
                stop_processing INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mail_filter_conditions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                filter_id INTEGER NOT NULL REFERENCES mail_filters(id) ON DELETE CASCADE,
                field TEXT NOT NULL,
                operator TEXT NOT NULL,
                value TEXT NOT NULL DEFAULT '',
                sort_order INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS mail_filter_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                filter_id INTEGER NOT NULL REFERENCES mail_filters(id) ON DELETE CASCADE,
                type TEXT NOT NULL,
                value TEXT NOT NULL DEFAULT '',
                sort_order INTEGER NOT NULL DEFAULT 0
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "carddav_url", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "carddav_username", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "incoming_protocol", "TEXT NOT NULL DEFAULT 'imap'", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "caldav_url", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "caldav_username", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "sync_calendar", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "reply_to", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "organization", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "signature_text", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "signature_is_html", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "accounts", "attach_vcard", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "folders", "custom_name", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "folders", "color", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "messages", "tag", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "messages", "pending_read_state", "INTEGER", cancellationToken);
        await EnsureColumnAsync(connection, "messages", "in_reply_to", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "messages", "references_header", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "messages", "thread_key", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "attachments", "part_index", "INTEGER NOT NULL DEFAULT -1", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "address_book_url", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "resource_url", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "emails_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "phones_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "addresses_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "contacts", "websites_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "local_drafts", "message_id", "INTEGER", cancellationToken);
        await using var threadIndex = connection.CreateCommand();
        threadIndex.CommandText =
            "CREATE INDEX IF NOT EXISTS ix_messages_account_thread ON messages(account_id, thread_key, received_at)";
        await threadIndex.ExecuteNonQueryAsync(cancellationToken);
        await using var localDraftMessageIndex = connection.CreateCommand();
        localDraftMessageIndex.CommandText =
            "CREATE UNIQUE INDEX IF NOT EXISTS ix_local_drafts_message ON local_drafts(message_id)";
        await localDraftMessageIndex.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailAccount>> GetAccountsAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<MailAccount>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM accounts ORDER BY created_at, id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(ReadAccount(reader));
        return items;
    }

    public async Task<MailAccount?> GetAccountAsync(long accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader) : null;
    }

    public async Task<long> AddAccountAsync(
        AddMailAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO accounts (
                email, display_name, provider, incoming_protocol,
                imap_host, imap_port, imap_secure, imap_username,
                smtp_host, smtp_port, smtp_secure, smtp_username,
                carddav_url, carddav_username, caldav_url, caldav_username,
                sync_email, sync_contacts, sync_calendar, sync_interval_minutes, sync_lookback_months, created_at
            ) VALUES (
                $email, $displayName, $provider, $incomingProtocol,
                $imapHost, $imapPort, $imapSecure, $imapUsername,
                $smtpHost, $smtpPort, $smtpSecure, $smtpUsername,
                $cardDavUrl, $cardDavUsername, $calDavUrl, $calDavUsername,
                $syncEmail, $syncContacts, $syncCalendar, $syncInterval, $lookback, $createdAt
            );
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$email", request.Email.Trim());
        command.Parameters.AddWithValue("$displayName", request.DisplayName.Trim());
        command.Parameters.AddWithValue("$provider", request.Provider.Trim());
        command.Parameters.AddWithValue("$incomingProtocol", request.IncomingProtocol.Trim().ToLowerInvariant());
        command.Parameters.AddWithValue("$imapHost", request.ImapHost.Trim());
        command.Parameters.AddWithValue("$imapPort", request.ImapPort);
        command.Parameters.AddWithValue("$imapSecure", request.ImapSecure);
        command.Parameters.AddWithValue("$imapUsername", request.ImapUsername.Trim());
        command.Parameters.AddWithValue("$smtpHost", request.SmtpHost.Trim());
        command.Parameters.AddWithValue("$smtpPort", request.SmtpPort);
        command.Parameters.AddWithValue("$smtpSecure", request.SmtpSecure);
        command.Parameters.AddWithValue("$smtpUsername", request.SmtpUsername.Trim());
        command.Parameters.AddWithValue("$cardDavUrl", DbValue(request.CardDavUrl?.Trim()));
        command.Parameters.AddWithValue(
            "$cardDavUsername",
            string.IsNullOrWhiteSpace(request.CardDavUsername)
                ? request.ImapUsername.Trim()
                : request.CardDavUsername.Trim());
        command.Parameters.AddWithValue("$calDavUrl", DbValue(request.CalDavUrl?.Trim()));
        command.Parameters.AddWithValue(
            "$calDavUsername",
            string.IsNullOrWhiteSpace(request.CalDavUsername)
                ? request.ImapUsername.Trim()
                : request.CalDavUsername.Trim());
        command.Parameters.AddWithValue("$syncEmail", request.SyncEmail);
        command.Parameters.AddWithValue("$syncContacts", request.SyncContacts);
        command.Parameters.AddWithValue("$syncCalendar", request.SyncCalendar);
        command.Parameters.AddWithValue("$syncInterval", request.SyncIntervalMinutes);
        command.Parameters.AddWithValue("$lookback", request.SyncLookbackMonths);
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task DeleteAccountAsync(long accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAccountSettingsAsync(
        long accountId,
        string displayName,
        string incomingHost,
        int incomingPort,
        string smtpHost,
        int smtpPort,
        string? cardDavUrl,
        string? calDavUrl,
        bool syncEmail,
        bool syncContacts,
        bool syncCalendar,
        int syncIntervalMinutes,
        int syncLookbackMonths,
        string? replyTo,
        string? organization,
        string? signatureText,
        bool signatureIsHtml,
        bool attachVCard,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE accounts SET
                display_name = $displayName,
                imap_host = $incomingHost,
                imap_port = $incomingPort,
                smtp_host = $smtpHost,
                smtp_port = $smtpPort,
                carddav_url = $cardDavUrl,
                caldav_url = $calDavUrl,
                sync_email = $syncEmail,
                sync_contacts = $syncContacts,
                sync_calendar = $syncCalendar,
                sync_interval_minutes = $syncIntervalMinutes,
                sync_lookback_months = $syncLookbackMonths,
                reply_to = $replyTo,
                organization = $organization,
                signature_text = $signatureText,
                signature_is_html = $signatureIsHtml,
                attach_vcard = $attachVCard
            WHERE id = $accountId
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$displayName", displayName.Trim());
        command.Parameters.AddWithValue("$incomingHost", incomingHost.Trim());
        command.Parameters.AddWithValue("$incomingPort", incomingPort);
        command.Parameters.AddWithValue("$smtpHost", smtpHost.Trim());
        command.Parameters.AddWithValue("$smtpPort", smtpPort);
        command.Parameters.AddWithValue("$cardDavUrl", DbValue(cardDavUrl?.Trim()));
        command.Parameters.AddWithValue("$calDavUrl", DbValue(calDavUrl?.Trim()));
        command.Parameters.AddWithValue("$syncEmail", syncEmail);
        command.Parameters.AddWithValue("$syncContacts", syncContacts);
        command.Parameters.AddWithValue("$syncCalendar", syncCalendar);
        command.Parameters.AddWithValue("$syncIntervalMinutes", syncIntervalMinutes);
        command.Parameters.AddWithValue("$syncLookbackMonths", syncLookbackMonths);
        command.Parameters.AddWithValue("$replyTo", DbValue(replyTo?.Trim()));
        command.Parameters.AddWithValue("$organization", DbValue(organization?.Trim()));
        command.Parameters.AddWithValue("$signatureText", DbValue(signatureText));
        command.Parameters.AddWithValue("$signatureIsHtml", signatureIsHtml);
        command.Parameters.AddWithValue("$attachVCard", attachVCard);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAccountMailHostsAsync(
        long accountId,
        string incomingHost,
        string smtpHost,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE accounts
            SET imap_host = $incomingHost,
                smtp_host = $smtpHost
            WHERE id = $accountId
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$incomingHost", incomingHost.Trim());
        command.Parameters.AddWithValue("$smtpHost", smtpHost.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetCardDavUrlAsync(
        long accountId,
        string cardDavUrl,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE accounts SET carddav_url = $url WHERE id = $id";
        command.Parameters.AddWithValue("$url", cardDavUrl);
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailFilter>> GetMailFiltersAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = new List<(long Id, string Name, bool Enabled,
            bool RunOnIncoming, string MatchMode, bool StopProcessing)>();
        var filters = new List<MailFilter>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, enabled, run_on_incoming, match_mode, stop_processing
            FROM mail_filters
            WHERE account_id = $accountId
            ORDER BY created_at, id
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using (var reader =
                     await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    reader.GetString(4),
                    reader.GetBoolean(5)));
        }
        foreach (var row in rows)
        {
            filters.Add(new MailFilter(
                row.Id,
                accountId,
                row.Name,
                row.Enabled,
                row.RunOnIncoming,
                row.MatchMode,
                row.StopProcessing,
                await GetMailFilterConditionsAsync(
                    connection, row.Id, cancellationToken),
                await GetMailFilterActionsAsync(
                    connection, row.Id, cancellationToken)));
        }
        return filters;
    }

    public async Task<long> SaveMailFilterAsync(
        long accountId,
        SaveMailFilterRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToString("O");
        long filterId;
        if (request.Id is { } requestedId)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText =
                """
                UPDATE mail_filters SET
                    name = $name,
                    enabled = $enabled,
                    run_on_incoming = $runOnIncoming,
                    match_mode = $matchMode,
                    stop_processing = $stopProcessing,
                    updated_at = $updatedAt
                WHERE id = $id AND account_id = $accountId
                """;
            AddMailFilterParameters(update, accountId, request, now);
            update.Parameters.AddWithValue("$id", requestedId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
                throw new InvalidOperationException("The message rule was not found.");
            filterId = requestedId;
        }
        else
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText =
                """
                INSERT INTO mail_filters(
                    account_id, name, enabled, run_on_incoming, match_mode,
                    stop_processing, created_at, updated_at)
                VALUES(
                    $accountId, $name, $enabled, $runOnIncoming, $matchMode,
                    $stopProcessing, $updatedAt, $updatedAt);
                SELECT last_insert_rowid();
                """;
            AddMailFilterParameters(insert, accountId, request, now);
            filterId = Convert.ToInt64(
                await insert.ExecuteScalarAsync(cancellationToken));
        }

        await DeleteMailFilterPartsAsync(
            connection, (SqliteTransaction)transaction, filterId,
            cancellationToken);
        for (var index = 0; index < request.Conditions.Count; index++)
        {
            var condition = request.Conditions[index];
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText =
                """
                INSERT INTO mail_filter_conditions(
                    filter_id, field, operator, value, sort_order)
                VALUES($filterId, $field, $operator, $value, $sortOrder)
                """;
            insert.Parameters.AddWithValue("$filterId", filterId);
            insert.Parameters.AddWithValue("$field", condition.Field);
            insert.Parameters.AddWithValue("$operator", condition.Operator);
            insert.Parameters.AddWithValue("$value", condition.Value ?? "");
            insert.Parameters.AddWithValue("$sortOrder", index);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        for (var index = 0; index < request.Actions.Count; index++)
        {
            var action = request.Actions[index];
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText =
                """
                INSERT INTO mail_filter_actions(
                    filter_id, type, value, sort_order)
                VALUES($filterId, $type, $value, $sortOrder)
                """;
            insert.Parameters.AddWithValue("$filterId", filterId);
            insert.Parameters.AddWithValue("$type", action.Type);
            insert.Parameters.AddWithValue("$value", action.Value ?? "");
            insert.Parameters.AddWithValue("$sortOrder", index);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return filterId;
    }

    public async Task DeleteMailFilterAsync(
        long accountId,
        long filterId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM mail_filters WHERE id = $id AND account_id = $accountId";
        command.Parameters.AddWithValue("$id", filterId);
        command.Parameters.AddWithValue("$accountId", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<long>> GetRecentAccountMessageIdsAsync(
        long accountId,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var ids = new List<long>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id FROM messages
            WHERE account_id = $accountId
            ORDER BY received_at DESC, id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    public async Task<HashSet<string>> GetAccountMessageNotificationIdentitiesAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT internet_message_id, subject, from_address, received_at, size
            FROM messages
            WHERE account_id = $accountId
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset? receivedAt = reader.IsDBNull(3)
                ? null
                : DateTimeOffset.Parse(reader.GetString(3));
            identities.Add(MailMessage.CreateNotificationIdentity(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                receivedAt,
                reader.IsDBNull(4) ? null : reader.GetInt64(4)));
        }
        return identities;
    }

    public async Task<MailMessage?> GetMessageAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, account_id, folder_id, uid, internet_message_id, subject,
                   from_name, from_address, to_address, received_at, is_read,
                   is_flagged, size, tag, in_reply_to, references_header,
                   COALESCE(NULLIF(thread_key, ''), NULLIF(internet_message_id, ''),
                            'legacy:' || id),
                   1
            FROM messages WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadMessage(reader)
            : null;
    }

    public async Task<long> UpsertFolderAsync(
        long accountId,
        string name,
        string path,
        string? type,
        int unreadCount,
        int totalCount,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO folders(account_id, name, path, type, unread_count, total_count)
            VALUES($accountId, $name, $path, $type, $unread, $total)
            ON CONFLICT(account_id, path) DO UPDATE SET
                name = excluded.name,
                type = excluded.type,
                unread_count = CASE
                    WHEN EXISTS(
                        SELECT 1
                        FROM messages
                        WHERE messages.folder_id = folders.id
                          AND messages.pending_read_state IS NOT NULL
                    )
                    THEN folders.unread_count
                    ELSE excluded.unread_count
                END,
                total_count = excluded.total_count;
            SELECT id FROM folders WHERE account_id = $accountId AND path = $path;
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$type", (object?)type ?? DBNull.Value);
        command.Parameters.AddWithValue("$unread", unreadCount);
        command.Parameters.AddWithValue("$total", totalCount);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<MailFolder>> GetFoldersAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        var items = new List<MailFolder>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, account_id, name, path, type, unread_count, total_count, custom_name, color
            FROM folders
            WHERE account_id = $accountId
            ORDER BY
                CASE type
                    WHEN 'inbox' THEN 0 WHEN 'sent' THEN 1 WHEN 'drafts' THEN 2
                    WHEN 'archive' THEN 3 WHEN 'trash' THEN 4 WHEN 'junk' THEN 5 ELSE 6
                END,
                name
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new MailFolder(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        return items;
    }

    public async Task DeleteFolderAsync(
        long folderId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM folders WHERE id = $folderId AND account_id = $accountId";
        command.Parameters.AddWithValue("$folderId", folderId);
        command.Parameters.AddWithValue("$accountId", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MailFolder?> GetFolderByTypeAsync(
        long accountId,
        string type,
        CancellationToken cancellationToken = default)
    {
        var folders = await GetFoldersAsync(accountId, cancellationToken);
        return folders.FirstOrDefault(folder =>
                   string.Equals(
                       folder.Type,
                       type,
                       StringComparison.OrdinalIgnoreCase)) ??
               folders.FirstOrDefault(folder =>
                   MatchesConventionalFolderName(folder, type));
    }

    private static bool MatchesConventionalFolderName(
        MailFolder folder,
        string requestedType)
    {
        var leaf = folder.Path
            .Replace('\\', '/')
            .Split(
                ['/', '.'],
                StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault() ?? folder.Name;
        var candidates = requestedType.Trim().ToLowerInvariant() switch
        {
            "archive" => new[] { "archive", "archives", "all mail", "allmail" },
            "trash" => new[] { "trash", "deleted", "deleted items", "bin" },
            "junk" => new[] { "junk", "spam", "bulk mail" },
            "sent" => new[] { "sent", "sent items", "sent mail" },
            "drafts" => new[] { "draft", "drafts" },
            "inbox" => new[] { "inbox" },
            _ => [requestedType]
        };
        return candidates.Any(candidate =>
            leaf.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            folder.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
    }

    public async Task UpdateFolderSettingsAsync(
        long folderId,
        string? customName,
        string? type,
        string? color,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE folders
            SET custom_name = $customName,
                type = $type,
                color = $color
            WHERE id = $folderId
            """;
        command.Parameters.AddWithValue("$folderId", folderId);
        command.Parameters.AddWithValue("$customName", DbValue(customName));
        command.Parameters.AddWithValue("$type", DbValue(type));
        command.Parameters.AddWithValue("$color", DbValue(color));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> UpsertMessageAsync(
        MailMessage message,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO messages(
                account_id, folder_id, uid, internet_message_id, subject,
                from_name, from_address, to_address, received_at,
                is_read, is_flagged, size, in_reply_to, references_header, thread_key
            ) VALUES(
                $accountId, $folderId, $uid, $messageId, $subject,
                $fromName, $fromAddress, $toAddress, $receivedAt,
                $isRead, $isFlagged, $size, $inReplyTo, $references, $threadKey
            )
            ON CONFLICT(folder_id, uid) DO UPDATE SET
                internet_message_id = excluded.internet_message_id,
                subject = excluded.subject,
                from_name = excluded.from_name,
                from_address = excluded.from_address,
                to_address = excluded.to_address,
                received_at = excluded.received_at,
                is_read = COALESCE(messages.pending_read_state, excluded.is_read),
                is_flagged = excluded.is_flagged,
                size = excluded.size,
                in_reply_to = excluded.in_reply_to,
                references_header = excluded.references_header,
                thread_key = excluded.thread_key;
            SELECT id FROM messages WHERE folder_id = $folderId AND uid = $uid;
            """;
        command.Parameters.AddWithValue("$accountId", message.AccountId);
        command.Parameters.AddWithValue("$folderId", message.FolderId);
        command.Parameters.AddWithValue("$uid", message.Uid);
        command.Parameters.AddWithValue("$messageId", DbValue(message.InternetMessageId));
        command.Parameters.AddWithValue("$subject", DbValue(message.Subject));
        command.Parameters.AddWithValue("$fromName", DbValue(message.FromName));
        command.Parameters.AddWithValue("$fromAddress", DbValue(message.FromAddress));
        command.Parameters.AddWithValue("$toAddress", DbValue(message.ToAddress));
        command.Parameters.AddWithValue("$receivedAt", DbValue(message.ReceivedAt?.ToString("O")));
        command.Parameters.AddWithValue("$isRead", message.IsRead);
        command.Parameters.AddWithValue("$isFlagged", message.IsFlagged);
        command.Parameters.AddWithValue("$size", DbValue(message.Size));
        command.Parameters.AddWithValue("$inReplyTo", DbValue(message.InReplyTo));
        command.Parameters.AddWithValue("$references", DbValue(message.References));
        command.Parameters.AddWithValue("$threadKey", DbValue(message.ThreadKey));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<MailMessage>> GetMessagesAsync(
        long folderId,
        string? query = null,
        int limit = 250,
        CancellationToken cancellationToken = default)
    {
        var items = new List<MailMessage>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH matching AS (
                SELECT *,
                       COALESCE(NULLIF(thread_key, ''), NULLIF(internet_message_id, ''),
                                'legacy:' || id) AS effective_thread_key,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(NULLIF(thread_key, ''),
                                                NULLIF(internet_message_id, ''),
                                                'legacy:' || id)
                           ORDER BY received_at DESC, uid DESC
                       ) AS thread_rank
                FROM messages
                WHERE folder_id = $folderId
                  AND (
                    $query = '' OR
                    subject LIKE $pattern OR
                    from_name LIKE $pattern OR
                    from_address LIKE $pattern OR
                    to_address LIKE $pattern
                  )
            )
            SELECT m.id, m.account_id, m.folder_id, m.uid, m.internet_message_id,
                   m.subject, m.from_name, m.from_address, m.to_address,
                   m.received_at, m.is_read, m.is_flagged, m.size, m.tag,
                   m.in_reply_to, m.references_header, m.effective_thread_key,
                   (SELECT COUNT(DISTINCT COALESCE(NULLIF(all_messages.internet_message_id, ''),
                                                   'local:' || all_messages.id))
                    FROM messages all_messages
                    WHERE all_messages.account_id = m.account_id
                      AND COALESCE(NULLIF(all_messages.thread_key, ''),
                                   NULLIF(all_messages.internet_message_id, ''),
                                   'legacy:' || all_messages.id) = m.effective_thread_key)
            FROM matching m
            WHERE m.thread_rank = 1
            ORDER BY m.received_at DESC, m.uid DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$folderId", folderId);
        command.Parameters.AddWithValue("$query", query?.Trim() ?? "");
        command.Parameters.AddWithValue("$pattern", $"%{query?.Trim() ?? ""}%");
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(ReadMessage(reader));
        return items;
    }

    public async Task<IReadOnlyList<MailMessage>> GetThreadMessagesAsync(
        long accountId,
        string threadKey,
        CancellationToken cancellationToken = default)
    {
        var items = new List<MailMessage>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH thread_messages AS (
                SELECT *,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(NULLIF(internet_message_id, ''), 'local:' || id)
                           ORDER BY received_at DESC, id DESC
                       ) AS duplicate_rank
                FROM messages
                WHERE account_id = $accountId
                  AND COALESCE(NULLIF(thread_key, ''), NULLIF(internet_message_id, ''),
                               'legacy:' || id) = $threadKey
            )
            SELECT id, account_id, folder_id, uid, internet_message_id, subject,
                   from_name, from_address, to_address, received_at, is_read,
                   is_flagged, size, tag, in_reply_to, references_header,
                   $threadKey,
                   (SELECT COUNT(*) FROM thread_messages WHERE duplicate_rank = 1)
            FROM thread_messages
            WHERE duplicate_rank = 1
            ORDER BY received_at, uid
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$threadKey", threadKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(ReadMessage(reader));
        return items;
    }

    public async Task<IReadOnlyList<MailMessage>> SearchMessagesAsync(
        MailSearchCriteria criteria,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var items = new List<MailMessage>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, account_id, folder_id, uid, internet_message_id, subject,
                   from_name, from_address, to_address, received_at, is_read, is_flagged, size, tag,
                   in_reply_to, references_header,
                   COALESCE(NULLIF(thread_key, ''), NULLIF(internet_message_id, ''), 'legacy:' || id),
                   1
            FROM messages
            WHERE ($accountId IS NULL OR account_id = $accountId)
              AND ($folderId IS NULL OR folder_id = $folderId)
              AND ($query = '' OR subject LIKE $queryPattern OR from_name LIKE $queryPattern
                   OR from_address LIKE $queryPattern OR to_address LIKE $queryPattern)
              AND ($from = '' OR from_name LIKE $fromPattern OR from_address LIKE $fromPattern)
              AND ($to = '' OR to_address LIKE $toPattern)
              AND ($subject = '' OR subject LIKE $subjectPattern)
              AND ($readFilter = 0 OR is_read = CASE $readFilter WHEN 1 THEN 1 ELSE 0 END)
              AND ($starFilter = 0 OR is_flagged = CASE $starFilter WHEN 1 THEN 1 ELSE 0 END)
              AND ($cutoff = '' OR received_at >= $cutoff)
              AND ($minimumSize IS NULL OR size >= $minimumSize)
              AND ($maximumSize IS NULL OR size <= $maximumSize)
            ORDER BY received_at DESC, uid DESC
            LIMIT $limit
            """;
        static string Pattern(string value) => $"%{value.Trim()}%";
        var cutoff = criteria.DateRangeDays > 0
            ? DateTimeOffset.Now.AddDays(-criteria.DateRangeDays).ToString("O")
            : "";
        command.Parameters.AddWithValue("$accountId", (object?)criteria.AccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$folderId", (object?)criteria.FolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$query", criteria.Query.Trim());
        command.Parameters.AddWithValue("$queryPattern", Pattern(criteria.Query));
        command.Parameters.AddWithValue("$from", criteria.From.Trim());
        command.Parameters.AddWithValue("$fromPattern", Pattern(criteria.From));
        command.Parameters.AddWithValue("$to", criteria.To.Trim());
        command.Parameters.AddWithValue("$toPattern", Pattern(criteria.To));
        command.Parameters.AddWithValue("$subject", criteria.Subject.Trim());
        command.Parameters.AddWithValue("$subjectPattern", Pattern(criteria.Subject));
        command.Parameters.AddWithValue("$readFilter", criteria.ReadFilter);
        command.Parameters.AddWithValue("$starFilter", criteria.StarFilter);
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.Parameters.AddWithValue("$minimumSize", (object?)criteria.MinimumSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$maximumSize", (object?)criteria.MaximumSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(ReadMessage(reader));
        return items;
    }

    public async Task<MailMessage?> GetRandomReceivedMessageAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH eligible AS (
                SELECT m.*
                FROM messages m
                JOIN folders f ON f.id = m.folder_id
                WHERE lower(COALESCE(f.type, '')) NOT IN
                      ('sent', 'drafts', 'trash', 'deleted')
            ),
            random_account AS (
                SELECT account_id
                FROM eligible
                GROUP BY account_id
                ORDER BY random()
                LIMIT 1
            )
            SELECT m.id, m.account_id, m.folder_id, m.uid,
                   m.internet_message_id, m.subject, m.from_name,
                   m.from_address, m.to_address, m.received_at,
                   m.is_read, m.is_flagged, m.size, m.tag,
                   m.in_reply_to, m.references_header,
                   COALESCE(NULLIF(m.thread_key, ''),
                            NULLIF(m.internet_message_id, ''),
                            'legacy:' || m.id),
                   1
            FROM eligible m
            WHERE m.account_id = (SELECT account_id FROM random_account)
            ORDER BY random()
            LIMIT 1
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadMessage(reader)
            : null;
    }

    public async Task<(long AccountId, string FolderPath, uint Uid)?> GetMessageLocationAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT m.account_id, f.path, m.uid
            FROM messages m
            JOIN folders f ON f.id = m.folder_id
            WHERE m.id = $messageId
            """;
        command.Parameters.AddWithValue("$messageId", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetInt64(0), reader.GetString(1), checked((uint)reader.GetInt64(2)))
            : null;
    }

    public async Task SetMessageTagAsync(
        long messageId,
        string? tag,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET tag = $tag WHERE id = $messageId";
        command.Parameters.AddWithValue("$messageId", messageId);
        command.Parameters.AddWithValue(
            "$tag",
            string.IsNullOrWhiteSpace(tag) ? DBNull.Value : tag.Trim().ToLowerInvariant());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MessageBody?> GetMessageBodyAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT text_content, html_content
            FROM message_bodies
            WHERE message_id = $messageId
            """;
        command.Parameters.AddWithValue("$messageId", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var text = reader.IsDBNull(0) ? null : reader.GetString(0);
        var html = reader.IsDBNull(1) ? null : reader.GetString(1);
        await reader.DisposeAsync();
        return new MessageBody(messageId, text, html, await GetAttachmentsAsync(connection, messageId, cancellationToken));
    }

    public async Task UpsertMessageBodyAsync(
        long messageId,
        string? text,
        string? html,
        IReadOnlyList<(string? FileName, string? ContentType, long? Size, int PartIndex)> attachments,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var bodyCommand = connection.CreateCommand())
        {
            bodyCommand.Transaction = transaction;
            bodyCommand.CommandText =
                """
                INSERT INTO message_bodies(message_id, text_content, html_content)
                VALUES($messageId, $text, $html)
                ON CONFLICT(message_id) DO UPDATE SET
                    text_content = excluded.text_content,
                    html_content = excluded.html_content
                """;
            bodyCommand.Parameters.AddWithValue("$messageId", messageId);
            bodyCommand.Parameters.AddWithValue("$text", DbValue(text));
            bodyCommand.Parameters.AddWithValue("$html", DbValue(html));
            await bodyCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM attachments WHERE message_id = $messageId";
            deleteCommand.Parameters.AddWithValue("$messageId", messageId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var attachment in attachments)
        {
            await using var insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText =
                """
                INSERT INTO attachments(message_id, file_name, content_type, size, part_index)
                VALUES($messageId, $fileName, $contentType, $size, $partIndex)
                """;
            insertCommand.Parameters.AddWithValue("$messageId", messageId);
            insertCommand.Parameters.AddWithValue("$fileName", DbValue(attachment.FileName));
            insertCommand.Parameters.AddWithValue("$contentType", DbValue(attachment.ContentType));
            insertCommand.Parameters.AddWithValue("$size", DbValue(attachment.Size));
            insertCommand.Parameters.AddWithValue("$partIndex", attachment.PartIndex);
            await insertCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetMessageReadAsync(
        long messageId,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        long? folderId = null;
        bool? wasRead = null;
        await using (var stateCommand = connection.CreateCommand())
        {
            stateCommand.Transaction = transaction;
            stateCommand.CommandText = "SELECT folder_id, is_read FROM messages WHERE id = $messageId";
            stateCommand.Parameters.AddWithValue("$messageId", messageId);
            await using var reader = await stateCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                folderId = reader.GetInt64(0);
                wasRead = reader.GetBoolean(1);
            }
        }
        if (folderId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                UPDATE messages
                SET is_read = $isRead,
                    pending_read_state = $isRead
                WHERE id = $messageId
                """;
            command.Parameters.AddWithValue("$isRead", isRead);
            command.Parameters.AddWithValue("$messageId", messageId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (wasRead != isRead)
        {
            await using var folderCommand = connection.CreateCommand();
            folderCommand.Transaction = transaction;
            folderCommand.CommandText =
                    """
                    UPDATE folders
                    SET unread_count = MAX(0, unread_count + $delta)
                    WHERE id = $folderId
                    """;
            folderCommand.Parameters.AddWithValue("$delta", isRead ? -1 : 1);
            folderCommand.Parameters.AddWithValue("$folderId", folderId.Value);
            await folderCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClearPendingMessageReadStateAsync(
        long messageId,
        bool expectedState,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE messages
            SET pending_read_state = NULL
            WHERE id = $messageId
              AND pending_read_state = $expectedState
            """;
        command.Parameters.AddWithValue("$messageId", messageId);
        command.Parameters.AddWithValue("$expectedState", expectedState);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingReadMutation>> GetPendingReadMutationsAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        var items = new List<PendingReadMutation>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT messages.id, folders.path, messages.uid, messages.pending_read_state
            FROM messages
            INNER JOIN folders ON folders.id = messages.folder_id
            WHERE messages.account_id = $accountId
              AND messages.pending_read_state IS NOT NULL
            ORDER BY folders.path, messages.id
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new PendingReadMutation(
                reader.GetInt64(0),
                reader.GetString(1),
                checked((uint)reader.GetInt64(2)),
                reader.GetBoolean(3)));
        }
        return items;
    }

    public async Task MoveCachedMessageAsync(
        long messageId,
        long destinationFolderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        long sourceFolderId;
        bool isUnread;
        await using (var stateCommand = connection.CreateCommand())
        {
            stateCommand.Transaction = transaction;
            stateCommand.CommandText = "SELECT folder_id, is_read FROM messages WHERE id = $messageId";
            stateCommand.Parameters.AddWithValue("$messageId", messageId);
            await using var reader = await stateCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The message was not found in the local cache.");
            sourceFolderId = reader.GetInt64(0);
            isUnread = !reader.GetBoolean(1);
        }

        if (sourceFolderId == destinationFolderId)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        // IMAP UIDs are folder-local. Use a high temporary UID until the server
        // confirms the move and the account reconciliation supplies the real UID.
        var temporaryUid = 4_000_000_000L + messageId % 200_000_000L;
        await using (var moveCommand = connection.CreateCommand())
        {
            moveCommand.Transaction = transaction;
            moveCommand.CommandText =
                """
                UPDATE messages
                SET folder_id = $destinationFolderId, uid = $temporaryUid
                WHERE id = $messageId
                """;
            moveCommand.Parameters.AddWithValue("$destinationFolderId", destinationFolderId);
            moveCommand.Parameters.AddWithValue("$temporaryUid", temporaryUid);
            moveCommand.Parameters.AddWithValue("$messageId", messageId);
            await moveCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var sourceCommand = connection.CreateCommand())
        {
            sourceCommand.Transaction = transaction;
            sourceCommand.CommandText =
                """
                UPDATE folders
                SET total_count = MAX(0, total_count - 1),
                    unread_count = MAX(0, unread_count - $unreadDelta)
                WHERE id = $folderId
                """;
            sourceCommand.Parameters.AddWithValue("$folderId", sourceFolderId);
            sourceCommand.Parameters.AddWithValue("$unreadDelta", isUnread ? 1 : 0);
            await sourceCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var destinationCommand = connection.CreateCommand())
        {
            destinationCommand.Transaction = transaction;
            destinationCommand.CommandText =
                """
                UPDATE folders
                SET total_count = total_count + 1,
                    unread_count = unread_count + $unreadDelta
                WHERE id = $folderId
                """;
            destinationCommand.Parameters.AddWithValue("$folderId", destinationFolderId);
            destinationCommand.Parameters.AddWithValue("$unreadDelta", isUnread ? 1 : 0);
            await destinationCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<(
        long MessageId,
        long AccountId,
        string FolderPath,
        uint Uid)>> MoveCachedMessagesAsync(
        IReadOnlyCollection<long> messageIds,
        long destinationFolderId,
        CancellationToken cancellationToken = default)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(
                cancellationToken);
        var locations = new List<(
            long MessageId,
            long AccountId,
            string FolderPath,
            uint Uid,
            long FolderId,
            bool IsUnread)>();

        for (var index = 0; index < ids.Length; index++)
        {
            await using var stateCommand = connection.CreateCommand();
            stateCommand.Transaction = transaction;
            stateCommand.CommandText =
                """
                SELECT messages.id, messages.account_id, folders.path,
                       messages.uid, messages.folder_id, messages.is_read
                FROM messages
                INNER JOIN folders ON folders.id = messages.folder_id
                WHERE messages.id = $messageId
                """;
            stateCommand.Parameters.AddWithValue("$messageId", ids[index]);
            await using var reader =
                await stateCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    $"Message {ids[index]} was not found in the local cache.");
            locations.Add((
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                checked((uint)reader.GetInt64(3)),
                reader.GetInt64(4),
                !reader.GetBoolean(5)));
        }

        var accountIds = locations
            .Select(location => location.AccountId)
            .Distinct()
            .ToArray();
        if (accountIds.Length != 1)
            throw new InvalidOperationException(
                "Messages cannot be moved between accounts.");

        await using (var destinationCommand = connection.CreateCommand())
        {
            destinationCommand.Transaction = transaction;
            destinationCommand.CommandText =
                "SELECT account_id FROM folders WHERE id = $folderId";
            destinationCommand.Parameters.AddWithValue(
                "$folderId",
                destinationFolderId);
            var destinationAccountId =
                await destinationCommand.ExecuteScalarAsync(cancellationToken);
            if (destinationAccountId is null ||
                Convert.ToInt64(destinationAccountId) != accountIds[0])
            {
                throw new InvalidOperationException(
                    "The destination folder belongs to another account.");
            }
        }

        var moving = locations
            .Where(location => location.FolderId != destinationFolderId)
            .ToArray();
        foreach (var location in moving)
        {
            await using var moveCommand = connection.CreateCommand();
            moveCommand.Transaction = transaction;
            moveCommand.CommandText =
                """
                UPDATE messages
                SET folder_id = $destinationFolderId, uid = $temporaryUid
                WHERE id = $messageId
                """;
            moveCommand.Parameters.AddWithValue(
                "$destinationFolderId",
                destinationFolderId);
            moveCommand.Parameters.AddWithValue(
                "$temporaryUid",
                4_000_000_000L + location.MessageId % 200_000_000L);
            moveCommand.Parameters.AddWithValue(
                "$messageId",
                location.MessageId);
            await moveCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var sourceGroup in moving.GroupBy(
                     location => location.FolderId))
        {
            await using var sourceCommand = connection.CreateCommand();
            sourceCommand.Transaction = transaction;
            sourceCommand.CommandText =
                """
                UPDATE folders
                SET total_count = MAX(0, total_count - $count),
                    unread_count = MAX(0, unread_count - $unreadCount)
                WHERE id = $folderId
                """;
            sourceCommand.Parameters.AddWithValue(
                "$count",
                sourceGroup.Count());
            sourceCommand.Parameters.AddWithValue(
                "$unreadCount",
                sourceGroup.Count(location => location.IsUnread));
            sourceCommand.Parameters.AddWithValue(
                "$folderId",
                sourceGroup.Key);
            await sourceCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (moving.Length > 0)
        {
            await using var destinationCountCommand =
                connection.CreateCommand();
            destinationCountCommand.Transaction = transaction;
            destinationCountCommand.CommandText =
                """
                UPDATE folders
                SET total_count = total_count + $count,
                    unread_count = unread_count + $unreadCount
                WHERE id = $folderId
                """;
            destinationCountCommand.Parameters.AddWithValue(
                "$count",
                moving.Length);
            destinationCountCommand.Parameters.AddWithValue(
                "$unreadCount",
                moving.Count(location => location.IsUnread));
            destinationCountCommand.Parameters.AddWithValue(
                "$folderId",
                destinationFolderId);
            await destinationCountCommand.ExecuteNonQueryAsync(
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return moving
            .Select(location => (
                location.MessageId,
                location.AccountId,
                location.FolderPath,
                location.Uid))
            .ToArray();
    }

    public async Task SetMessagesReadAsync(
        IReadOnlyCollection<long> messageIds,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(
                cancellationToken);
        var unreadDeltas = new Dictionary<long, int>();
        foreach (var messageId in ids)
        {
            long? folderId = null;
            bool? previousState = null;
            await using (var stateCommand = connection.CreateCommand())
            {
                stateCommand.Transaction = transaction;
                stateCommand.CommandText =
                    "SELECT folder_id, is_read FROM messages WHERE id = $messageId";
                stateCommand.Parameters.AddWithValue("$messageId", messageId);
                await using var reader =
                    await stateCommand.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    folderId = reader.GetInt64(0);
                    previousState = reader.GetBoolean(1);
                }
            }
            if (folderId is null)
                continue;

            await using var updateCommand = connection.CreateCommand();
            updateCommand.Transaction = transaction;
            updateCommand.CommandText =
                """
                UPDATE messages
                SET is_read = $isRead, pending_read_state = $isRead
                WHERE id = $messageId
                """;
            updateCommand.Parameters.AddWithValue("$isRead", isRead);
            updateCommand.Parameters.AddWithValue("$messageId", messageId);
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);

            if (previousState != isRead)
            {
                unreadDeltas[folderId.Value] =
                    unreadDeltas.GetValueOrDefault(folderId.Value) +
                    (isRead ? -1 : 1);
            }
        }

        foreach (var (folderId, delta) in unreadDeltas)
        {
            await using var folderCommand = connection.CreateCommand();
            folderCommand.Transaction = transaction;
            folderCommand.CommandText =
                """
                UPDATE folders
                SET unread_count = MAX(0, unread_count + $delta)
                WHERE id = $folderId
                """;
            folderCommand.Parameters.AddWithValue("$delta", delta);
            folderCommand.Parameters.AddWithValue("$folderId", folderId);
            await folderCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetMessagesTagAsync(
        IReadOnlyCollection<long> messageIds,
        string? tag,
        CancellationToken cancellationToken = default)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(
                cancellationToken);
        foreach (var messageId in ids)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "UPDATE messages SET tag = $tag WHERE id = $messageId";
            command.Parameters.AddWithValue("$tag", DbValue(tag));
            command.Parameters.AddWithValue("$messageId", messageId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteCachedMessagesAtLocationsAsync(
        IReadOnlyCollection<(string FolderPath, uint Uid)> locations,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        if (locations.Count == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(
                cancellationToken);
        foreach (var location in locations.Distinct())
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                DELETE FROM messages
                WHERE account_id = $accountId
                  AND uid = $uid
                  AND folder_id = (
                      SELECT id FROM folders
                      WHERE account_id = $accountId AND path = $folderPath
                  )
                """;
            command.Parameters.AddWithValue("$accountId", accountId);
            command.Parameters.AddWithValue("$uid", location.Uid);
            command.Parameters.AddWithValue(
                "$folderPath",
                location.FolderPath);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteCachedMessageAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        long? folderId = null;
        var wasUnread = false;
        await using (var findCommand = connection.CreateCommand())
        {
            findCommand.Transaction = transaction;
            findCommand.CommandText = "SELECT folder_id, is_read FROM messages WHERE id = $messageId";
            findCommand.Parameters.AddWithValue("$messageId", messageId);
            await using var reader = await findCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                folderId = reader.GetInt64(0);
                wasUnread = !reader.GetBoolean(1);
            }
        }

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM messages WHERE id = $messageId";
            deleteCommand.Parameters.AddWithValue("$messageId", messageId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (folderId is not null)
        {
            await using var countCommand = connection.CreateCommand();
            countCommand.Transaction = transaction;
            countCommand.CommandText =
                """
                UPDATE folders
                SET total_count = MAX(0, total_count - 1),
                    unread_count = MAX(0, unread_count - $unreadDelta)
                WHERE id = $folderId
                """;
            countCommand.Parameters.AddWithValue("$folderId", folderId.Value);
            countCommand.Parameters.AddWithValue("$unreadDelta", wasUnread ? 1 : 0);
            await countCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteCachedMessagesAsync(
        IReadOnlyCollection<long> messageIds,
        CancellationToken cancellationToken = default)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(
                cancellationToken);
        var folderDeltas = new Dictionary<long, (int Total, int Unread)>();
        foreach (var messageId in ids)
        {
            await using (var stateCommand = connection.CreateCommand())
            {
                stateCommand.Transaction = transaction;
                stateCommand.CommandText =
                    "SELECT folder_id, is_read FROM messages WHERE id = $messageId";
                stateCommand.Parameters.AddWithValue("$messageId", messageId);
                await using var reader =
                    await stateCommand.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var folderId = reader.GetInt64(0);
                    var current = folderDeltas.GetValueOrDefault(folderId);
                    folderDeltas[folderId] = (
                        current.Total + 1,
                        current.Unread + (reader.GetBoolean(1) ? 0 : 1));
                }
            }

            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                "DELETE FROM messages WHERE id = $messageId";
            deleteCommand.Parameters.AddWithValue("$messageId", messageId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var (folderId, delta) in folderDeltas)
        {
            await using var countCommand = connection.CreateCommand();
            countCommand.Transaction = transaction;
            countCommand.CommandText =
                """
                UPDATE folders
                SET total_count = MAX(0, total_count - $total),
                    unread_count = MAX(0, unread_count - $unread)
                WHERE id = $folderId
                """;
            countCommand.Parameters.AddWithValue("$total", delta.Total);
            countCommand.Parameters.AddWithValue("$unread", delta.Unread);
            countCommand.Parameters.AddWithValue("$folderId", folderId);
            await countCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RecipientSuggestion>> GetRecipientSuggestionsAsync(
        long accountId,
        string? query = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var maximum = Math.Clamp(limit, 1, 100);
        var filter = query?.Trim() ?? "";
        var contacts = new List<(string Email, string? Name)>();
        await using var connection = await OpenAsync(cancellationToken);

        await using (var contactCommand = connection.CreateCommand())
        {
            contactCommand.CommandText =
                """
                SELECT email, full_name
                FROM contacts
                WHERE account_id = $accountId
                  AND (
                    $query = '' OR
                    email LIKE $pattern OR
                    full_name LIKE $pattern
                  )
                ORDER BY
                    CASE WHEN full_name IS NULL OR full_name = '' THEN 1 ELSE 0 END,
                    full_name,
                    email
                LIMIT $limit
                """;
            contactCommand.Parameters.AddWithValue("$accountId", accountId);
            contactCommand.Parameters.AddWithValue("$query", filter);
            contactCommand.Parameters.AddWithValue("$pattern", $"%{filter}%");
            contactCommand.Parameters.AddWithValue("$limit", maximum * 3);
            await using var reader = await contactCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                contacts.Add((
                    reader.GetString(0).Trim().ToLowerInvariant(),
                    reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        var contactNames = contacts
            .GroupBy(item => item.Email, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Name)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);
        var recentAddresses = new List<string>();
        await using (var recentCommand = connection.CreateCommand())
        {
            recentCommand.CommandText =
                """
                SELECT messages.to_address
                FROM messages
                INNER JOIN folders ON folders.id = messages.folder_id
                WHERE messages.account_id = $accountId
                  AND messages.to_address IS NOT NULL
                  AND messages.to_address != ''
                  AND (
                    lower(COALESCE(folders.type, '')) = 'sent' OR
                    lower(folders.path) LIKE '%sent%'
                  )
                ORDER BY messages.received_at DESC, messages.id DESC
                LIMIT 250
                """;
            recentCommand.Parameters.AddWithValue("$accountId", accountId);
            await using var reader = await recentCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                foreach (Match match in Regex.Matches(
                             reader.GetString(0),
                             """[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Z0-9.-]+\.[A-Z]{2,}""",
                             RegexOptions.IgnoreCase))
                {
                    var address = match.Value.ToLowerInvariant();
                    if (filter.Length == 0 ||
                        address.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        contactNames.GetValueOrDefault(address)?.Contains(
                            filter,
                            StringComparison.OrdinalIgnoreCase) == true)
                        recentAddresses.Add(address);
                }
            }
        }

        var suggestions = new List<RecipientSuggestion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var email in recentAddresses)
        {
            if (!seen.Add(email))
                continue;
            suggestions.Add(new RecipientSuggestion(
                email,
                contactNames.GetValueOrDefault(email),
                "Recent"));
            if (suggestions.Count >= maximum)
                return suggestions;
        }
        foreach (var contact in contacts)
        {
            if (!seen.Add(contact.Email))
                continue;
            suggestions.Add(new RecipientSuggestion(
                contact.Email,
                contact.Name,
                "Contact"));
            if (suggestions.Count >= maximum)
                break;
        }
        return suggestions;
    }

    public async Task<IReadOnlyList<Contact>> GetContactsAsync(
        long accountId,
        string? query = null,
        string? addressBookUrl = null,
        CancellationToken cancellationToken = default)
    {
        var items = new List<Contact>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, account_id, source, source_uid, full_name, email, phone,
                   organization, title, note, etag, address_book_url, resource_url,
                   emails_json, phones_json, addresses_json, websites_json
            FROM contacts
            WHERE account_id = $accountId
              AND ($query = '' OR full_name LIKE $pattern OR email LIKE $pattern
                   OR phone LIKE $pattern OR organization LIKE $pattern
                   OR emails_json LIKE $pattern OR phones_json LIKE $pattern
                   OR addresses_json LIKE $pattern)
              AND ($addressBookUrl = '' OR address_book_url = $addressBookUrl)
            ORDER BY COALESCE(full_name, email), email
            LIMIT 1000
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$query", query?.Trim() ?? "");
        command.Parameters.AddWithValue("$pattern", $"%{query?.Trim() ?? ""}%");
        command.Parameters.AddWithValue("$addressBookUrl", addressBookUrl?.Trim() ?? "");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new Contact(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                ReadStringArray(reader, 13),
                ReadStringArray(reader, 14),
                ReadStringArray(reader, 15),
                ReadStringArray(reader, 16)));
        }
        return items;
    }

    public async Task SaveLocalDraftAsync(
        LocalDraft draft,
        CancellationToken cancellationToken = default)
    {
        var account = await GetAccountAsync(draft.AccountId, cancellationToken) ??
                      throw new InvalidOperationException("The draft account was not found.");
        var existing = await GetLocalDraftAsync(draft.SessionId, cancellationToken);
        var draftCount = await CountLocalDraftsAsync(draft.AccountId, cancellationToken);
        if (existing is null)
            draftCount++;
        var folderId = await UpsertFolderAsync(
            draft.AccountId,
            "Drafts",
            "LOCAL-DRAFTS",
            "drafts",
            0,
            draftCount,
            cancellationToken);
        var uid = StableLocalDraftUid(draft.SessionId);
        var messageId = await UpsertMessageAsync(
            new MailMessage(
                0,
                draft.AccountId,
                folderId,
                uid,
                $"<{draft.SessionId}@local.llamamail>",
                draft.Subject,
                account.DisplayLabel,
                account.Email,
                draft.Recipients,
                draft.UpdatedAt,
                true,
                false,
                null,
                InReplyTo: draft.InReplyTo,
                References: MailMessage.SerializeReferences(draft.References),
                ThreadKey: $"local-draft:{draft.SessionId}"),
            cancellationToken);
        await UpsertMessageBodyAsync(
            messageId,
            draft.Body,
            draft.HtmlBody,
            draft.Attachments.Select((attachment, index) =>
                ((string?)attachment.FileName,
                 (string?)attachment.ContentType,
                 (long?)attachment.Size,
                 index)).ToArray(),
            cancellationToken);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO local_drafts(
                session_id, account_id, message_id, recipients, cc, bcc, subject, body,
                html_body, in_reply_to, references_json, attachments_json, updated_at
            ) VALUES(
                $sessionId, $accountId, $messageId, $recipients, $cc, $bcc, $subject, $body,
                $htmlBody, $inReplyTo, $references, $attachments, $updatedAt
            )
            ON CONFLICT(session_id) DO UPDATE SET
                account_id = excluded.account_id,
                message_id = excluded.message_id,
                recipients = excluded.recipients,
                cc = excluded.cc,
                bcc = excluded.bcc,
                subject = excluded.subject,
                body = excluded.body,
                html_body = excluded.html_body,
                in_reply_to = excluded.in_reply_to,
                references_json = excluded.references_json,
                attachments_json = excluded.attachments_json,
                updated_at = excluded.updated_at
            """;
        command.Parameters.AddWithValue("$sessionId", draft.SessionId);
        command.Parameters.AddWithValue("$accountId", draft.AccountId);
        command.Parameters.AddWithValue("$messageId", messageId);
        command.Parameters.AddWithValue("$recipients", DbValue(draft.Recipients));
        command.Parameters.AddWithValue("$cc", DbValue(draft.Cc));
        command.Parameters.AddWithValue("$bcc", DbValue(draft.Bcc));
        command.Parameters.AddWithValue("$subject", DbValue(draft.Subject));
        command.Parameters.AddWithValue("$body", DbValue(draft.Body));
        command.Parameters.AddWithValue("$htmlBody", DbValue(draft.HtmlBody));
        command.Parameters.AddWithValue("$inReplyTo", DbValue(draft.InReplyTo));
        command.Parameters.AddWithValue(
            "$references",
            JsonSerializer.Serialize(draft.References));
        command.Parameters.AddWithValue(
            "$attachments",
            JsonSerializer.Serialize(draft.Attachments));
        command.Parameters.AddWithValue("$updatedAt", draft.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<LocalDraft?> GetLocalDraftAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, account_id, recipients, cc, bcc, subject, body,
                   html_body, in_reply_to, references_json, attachments_json, updated_at,
                   message_id
            FROM local_drafts
            WHERE session_id = $sessionId
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new LocalDraft(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [],
            JsonSerializer.Deserialize<ComposeAttachment[]>(reader.GetString(10)) ?? [],
            DateTimeOffset.Parse(reader.GetString(11)),
            reader.IsDBNull(12) ? null : reader.GetInt64(12));
    }

    public async Task<LocalDraft?> GetLocalDraftByMessageIdAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id
            FROM local_drafts
            WHERE message_id = $messageId
            """;
        command.Parameters.AddWithValue("$messageId", messageId);
        var sessionId = await command.ExecuteScalarAsync(cancellationToken) as string;
        return sessionId is null
            ? null
            : await GetLocalDraftAsync(sessionId, cancellationToken);
    }

    public async Task DeleteLocalDraftAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var draft = await GetLocalDraftAsync(sessionId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                "DELETE FROM local_drafts WHERE session_id = $sessionId";
            command.Parameters.AddWithValue("$sessionId", sessionId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (draft?.MessageId is { } messageId)
        {
            await using var messageCommand = connection.CreateCommand();
            messageCommand.Transaction = transaction;
            messageCommand.CommandText = "DELETE FROM messages WHERE id = $messageId";
            messageCommand.Parameters.AddWithValue("$messageId", messageId);
            await messageCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (draft is not null)
        {
            var remaining = await CountLocalDraftsAsync(
                draft.AccountId,
                cancellationToken);
            await UpsertFolderAsync(
                draft.AccountId,
                "Drafts",
                "LOCAL-DRAFTS",
                "drafts",
                0,
                remaining,
                cancellationToken);
        }
    }

    private async Task<int> CountLocalDraftsAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM local_drafts WHERE account_id = $accountId";
        command.Parameters.AddWithValue("$accountId", accountId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    internal static uint StableLocalDraftUid(string sessionId)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(sessionId));
        var uid = BitConverter.ToUInt32(bytes, 0);
        return uid == 0 ? 1u : uid;
    }

    public async Task<IReadOnlyList<ContactAddressBook>> GetContactAddressBooksAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        var items = new List<ContactAddressBook>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT account_id, url, name
            FROM contact_address_books
            WHERE account_id = $accountId
            ORDER BY name COLLATE NOCASE, url
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new ContactAddressBook(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2)));
        }
        return items;
    }

    public async Task<long> AddLocalContactAsync(
        long accountId,
        string fullName,
        string email,
        string? phone,
        string? organization,
        string? title = null,
        string? note = null,
        IReadOnlyList<string>? emails = null,
        IReadOnlyList<string>? phones = null,
        IReadOnlyList<string>? addresses = null,
        IReadOnlyList<string>? websites = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO contacts(
                account_id, source, source_uid, full_name, email, phone,
                organization, title, note, emails_json, phones_json,
                addresses_json, websites_json, last_seen_sync
            ) VALUES(
                $accountId, 'local', $uid, $fullName, $email, $phone,
                $organization, $title, $note, $emailsJson, $phonesJson,
                $addressesJson, $websitesJson, $lastSeen
            );
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$fullName", DbValue(fullName.Trim()));
        command.Parameters.AddWithValue("$email", email.Trim());
        command.Parameters.AddWithValue("$phone", DbValue(phone?.Trim()));
        command.Parameters.AddWithValue("$organization", DbValue(organization?.Trim()));
        command.Parameters.AddWithValue("$title", DbValue(title?.Trim()));
        command.Parameters.AddWithValue("$note", DbValue(note?.Trim()));
        command.Parameters.AddWithValue("$emailsJson", JsonSerializer.Serialize(emails ?? []));
        command.Parameters.AddWithValue("$phonesJson", JsonSerializer.Serialize(phones ?? []));
        command.Parameters.AddWithValue("$addressesJson", JsonSerializer.Serialize(addresses ?? []));
        command.Parameters.AddWithValue("$websitesJson", JsonSerializer.Serialize(websites ?? []));
        command.Parameters.AddWithValue("$lastSeen", DateTimeOffset.UtcNow.ToString("O"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task UpdateLocalContactAsync(
        long contactId,
        string fullName,
        string email,
        string? phone,
        string? organization,
        string? title = null,
        string? note = null,
        IReadOnlyList<string>? emails = null,
        IReadOnlyList<string>? phones = null,
        IReadOnlyList<string>? addresses = null,
        IReadOnlyList<string>? websites = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE contacts
            SET full_name = $fullName,
                email = $email,
                phone = $phone,
                organization = $organization,
                title = $title,
                note = $note,
                emails_json = $emailsJson,
                phones_json = $phonesJson,
                addresses_json = $addressesJson,
                websites_json = $websitesJson,
                last_seen_sync = $lastSeen
            WHERE id = $id AND source = 'local'
            """;
        command.Parameters.AddWithValue("$id", contactId);
        command.Parameters.AddWithValue("$fullName", DbValue(fullName.Trim()));
        command.Parameters.AddWithValue("$email", email.Trim());
        command.Parameters.AddWithValue("$phone", DbValue(phone?.Trim()));
        command.Parameters.AddWithValue("$organization", DbValue(organization?.Trim()));
        command.Parameters.AddWithValue("$title", DbValue(title?.Trim()));
        command.Parameters.AddWithValue("$note", DbValue(note?.Trim()));
        command.Parameters.AddWithValue("$emailsJson", JsonSerializer.Serialize(emails ?? []));
        command.Parameters.AddWithValue("$phonesJson", JsonSerializer.Serialize(phones ?? []));
        command.Parameters.AddWithValue("$addressesJson", JsonSerializer.Serialize(addresses ?? []));
        command.Parameters.AddWithValue("$websitesJson", JsonSerializer.Serialize(websites ?? []));
        command.Parameters.AddWithValue("$lastSeen", DateTimeOffset.UtcNow.ToString("O"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new InvalidOperationException("The local contact was not found.");
    }

    public async Task DeleteLocalContactAsync(
        long contactId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM contacts WHERE id = $id AND source = 'local'";
        command.Parameters.AddWithValue("$id", contactId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new InvalidOperationException("The local contact was not found.");
    }

    public async Task ReplaceCardDavContactsAsync(
        long accountId,
        IReadOnlyList<ContactAddressBook> addressBooks,
        IReadOnlyList<RemoteContact> contacts,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var deleteBooksCommand = connection.CreateCommand())
        {
            deleteBooksCommand.Transaction = transaction;
            deleteBooksCommand.CommandText =
                "DELETE FROM contact_address_books WHERE account_id = $accountId";
            deleteBooksCommand.Parameters.AddWithValue("$accountId", accountId);
            await deleteBooksCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var lastSeen = DateTimeOffset.UtcNow.ToString("O");
        foreach (var addressBook in addressBooks)
        {
            await using var bookCommand = connection.CreateCommand();
            bookCommand.Transaction = transaction;
            bookCommand.CommandText =
                """
                INSERT INTO contact_address_books(account_id, url, name, last_seen_sync)
                VALUES($accountId, $url, $name, $lastSeen)
                """;
            bookCommand.Parameters.AddWithValue("$accountId", accountId);
            bookCommand.Parameters.AddWithValue("$url", addressBook.Url);
            bookCommand.Parameters.AddWithValue("$name", addressBook.DisplayName);
            bookCommand.Parameters.AddWithValue("$lastSeen", lastSeen);
            await bookCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                "DELETE FROM contacts WHERE account_id = $accountId AND source = 'carddav'";
            deleteCommand.Parameters.AddWithValue("$accountId", accountId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var contact in contacts)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO contacts(
                    account_id, source, source_uid, full_name, email, phone,
                    organization, title, note, etag, address_book_url, resource_url,
                    emails_json, phones_json, addresses_json, websites_json,
                    last_seen_sync
                ) VALUES(
                    $accountId, 'carddav', $sourceUid, $fullName, $email, $phone,
                    $organization, $title, $note, $etag, $addressBookUrl, $resourceUrl,
                    $emailsJson, $phonesJson, $addressesJson, $websitesJson,
                    $lastSeen
                )
                """;
            command.Parameters.AddWithValue("$accountId", accountId);
            command.Parameters.AddWithValue("$sourceUid", contact.SourceUid);
            command.Parameters.AddWithValue("$fullName", DbValue(contact.FullName));
            command.Parameters.AddWithValue("$email", contact.Email);
            command.Parameters.AddWithValue("$phone", DbValue(contact.Phone));
            command.Parameters.AddWithValue("$organization", DbValue(contact.Organization));
            command.Parameters.AddWithValue("$title", DbValue(contact.Title));
            command.Parameters.AddWithValue("$note", DbValue(contact.Note));
            command.Parameters.AddWithValue("$etag", DbValue(contact.ETag));
            command.Parameters.AddWithValue("$addressBookUrl", DbValue(contact.AddressBookUrl));
            command.Parameters.AddWithValue("$resourceUrl", DbValue(contact.ResourceUrl));
            command.Parameters.AddWithValue(
                "$emailsJson",
                JsonSerializer.Serialize(contact.Emails ?? []));
            command.Parameters.AddWithValue(
                "$phonesJson",
                JsonSerializer.Serialize(contact.Phones ?? []));
            command.Parameters.AddWithValue(
                "$addressesJson",
                JsonSerializer.Serialize(contact.Addresses ?? []));
            command.Parameters.AddWithValue(
                "$websitesJson",
                JsonSerializer.Serialize(contact.Websites ?? []));
            command.Parameters.AddWithValue("$lastSeen", lastSeen);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetCalDavUrlAsync(
        long accountId,
        string calDavUrl,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE accounts SET caldav_url = $url WHERE id = $id";
        command.Parameters.AddWithValue("$url", calDavUrl);
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReplaceCalDavEventsAsync(
        long accountId,
        IReadOnlyList<RemoteCalendarEvent> events,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                "DELETE FROM calendar_events WHERE account_id = $accountId";
            deleteCommand.Parameters.AddWithValue("$accountId", accountId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var lastSeen = DateTimeOffset.UtcNow.ToString("O");
        foreach (var calendarEvent in events)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO calendar_events(
                    account_id, calendar_name, source_uid, summary, description,
                    location, starts_at, ends_at, is_all_day, etag, last_seen_sync
                ) VALUES(
                    $accountId, $calendarName, $sourceUid, $summary, $description,
                    $location, $startsAt, $endsAt, $isAllDay, $etag, $lastSeen
                )
                """;
            command.Parameters.AddWithValue("$accountId", accountId);
            command.Parameters.AddWithValue("$calendarName", calendarEvent.CalendarName);
            command.Parameters.AddWithValue("$sourceUid", calendarEvent.SourceUid);
            command.Parameters.AddWithValue("$summary", calendarEvent.Summary);
            command.Parameters.AddWithValue("$description", DbValue(calendarEvent.Description));
            command.Parameters.AddWithValue("$location", DbValue(calendarEvent.Location));
            command.Parameters.AddWithValue("$startsAt", calendarEvent.StartsAt.ToString("O"));
            command.Parameters.AddWithValue("$endsAt", calendarEvent.EndsAt.ToString("O"));
            command.Parameters.AddWithValue("$isAllDay", calendarEvent.IsAllDay);
            command.Parameters.AddWithValue("$etag", DbValue(calendarEvent.ETag));
            command.Parameters.AddWithValue("$lastSeen", lastSeen);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CalendarEvent>> GetCalendarEventsAsync(
        long accountId,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        var items = new List<CalendarEvent>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, account_id, calendar_name, source_uid, summary, description,
                   location, starts_at, ends_at, is_all_day
            FROM calendar_events
            WHERE account_id = $accountId
              AND ends_at >= $from
              AND starts_at <= $to
            ORDER BY starts_at, ends_at, summary
            LIMIT 2000
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue(
            "$from",
            (from ?? DateTimeOffset.Now.AddYears(-1)).ToString("O"));
        command.Parameters.AddWithValue(
            "$to",
            (to ?? DateTimeOffset.Now.AddYears(2)).ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new CalendarEvent(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7)),
                DateTimeOffset.Parse(reader.GetString(8)),
                reader.GetBoolean(9)));
        }
        return items;
    }

    private static async Task<IReadOnlyList<MailFilterCondition>>
        GetMailFilterConditionsAsync(
            SqliteConnection connection,
            long filterId,
            CancellationToken cancellationToken)
    {
        var items = new List<MailFilterCondition>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, field, operator, value
            FROM mail_filter_conditions
            WHERE filter_id = $filterId
            ORDER BY sort_order, id
            """;
        command.Parameters.AddWithValue("$filterId", filterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(new MailFilterCondition(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        return items;
    }

    private static async Task<IReadOnlyList<MailFilterAction>>
        GetMailFilterActionsAsync(
            SqliteConnection connection,
            long filterId,
            CancellationToken cancellationToken)
    {
        var items = new List<MailFilterAction>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, type, value
            FROM mail_filter_actions
            WHERE filter_id = $filterId
            ORDER BY sort_order, id
            """;
        command.Parameters.AddWithValue("$filterId", filterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(new MailFilterAction(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2)));
        return items;
    }

    private static void AddMailFilterParameters(
        SqliteCommand command,
        long accountId,
        SaveMailFilterRequest request,
        string updatedAt)
    {
        command.Parameters.AddWithValue("$accountId", accountId);
        command.Parameters.AddWithValue(
            "$name",
            string.IsNullOrWhiteSpace(request.Name)
                ? "New rule"
                : request.Name.Trim());
        command.Parameters.AddWithValue("$enabled", request.Enabled);
        command.Parameters.AddWithValue(
            "$runOnIncoming",
            request.RunOnIncoming);
        command.Parameters.AddWithValue(
            "$matchMode",
            request.MatchMode is "any" or "all_messages"
                ? request.MatchMode
                : "all");
        command.Parameters.AddWithValue(
            "$stopProcessing",
            request.StopProcessing);
        command.Parameters.AddWithValue("$updatedAt", updatedAt);
    }

    private static async Task DeleteMailFilterPartsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long filterId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            DELETE FROM mail_filter_conditions WHERE filter_id = $filterId;
            DELETE FROM mail_filter_actions WHERE filter_id = $filterId;
            """;
        command.Parameters.AddWithValue("$filterId", filterId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static MailAccount ReadAccount(SqliteDataReader reader) => new(
        reader.GetInt64(reader.GetOrdinal("id")),
        reader.GetString(reader.GetOrdinal("email")),
        reader.GetString(reader.GetOrdinal("display_name")),
        reader.GetString(reader.GetOrdinal("provider")),
        reader.GetString(reader.GetOrdinal("incoming_protocol")),
        reader.GetString(reader.GetOrdinal("imap_host")),
        reader.GetInt32(reader.GetOrdinal("imap_port")),
        reader.GetBoolean(reader.GetOrdinal("imap_secure")),
        reader.GetString(reader.GetOrdinal("imap_username")),
        reader.GetString(reader.GetOrdinal("smtp_host")),
        reader.GetInt32(reader.GetOrdinal("smtp_port")),
        reader.GetBoolean(reader.GetOrdinal("smtp_secure")),
        reader.GetString(reader.GetOrdinal("smtp_username")),
        reader.IsDBNull(reader.GetOrdinal("carddav_url")) ? null : reader.GetString(reader.GetOrdinal("carddav_url")),
        reader.GetString(reader.GetOrdinal("carddav_username")),
        reader.IsDBNull(reader.GetOrdinal("caldav_url")) ? null : reader.GetString(reader.GetOrdinal("caldav_url")),
        reader.GetString(reader.GetOrdinal("caldav_username")),
        reader.GetBoolean(reader.GetOrdinal("sync_email")),
        reader.GetBoolean(reader.GetOrdinal("sync_contacts")),
        reader.GetBoolean(reader.GetOrdinal("sync_calendar")),
        reader.GetInt32(reader.GetOrdinal("sync_interval_minutes")),
        reader.GetInt32(reader.GetOrdinal("sync_lookback_months")),
        DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at"))),
        reader.IsDBNull(reader.GetOrdinal("reply_to")) ? null : reader.GetString(reader.GetOrdinal("reply_to")),
        reader.IsDBNull(reader.GetOrdinal("organization")) ? null : reader.GetString(reader.GetOrdinal("organization")),
        reader.IsDBNull(reader.GetOrdinal("signature_text")) ? null : reader.GetString(reader.GetOrdinal("signature_text")),
        reader.GetBoolean(reader.GetOrdinal("signature_is_html")),
        reader.GetBoolean(reader.GetOrdinal("attach_vcard")));

    private static MailMessage ReadMessage(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetInt64(2),
        checked((uint)reader.GetInt64(3)),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)),
        reader.GetBoolean(10),
        reader.GetBoolean(11),
        reader.IsDBNull(12) ? null : reader.GetInt64(12),
        reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.GetInt32(17));

    private static async Task<IReadOnlyList<MessageAttachment>> GetAttachmentsAsync(
        SqliteConnection connection,
        long messageId,
        CancellationToken cancellationToken)
    {
        var items = new List<MessageAttachment>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, message_id, file_name, content_type, size, part_index
            FROM attachments
            WHERE message_id = $messageId
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$messageId", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new MessageAttachment(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.GetInt32(5)));
        }
        return items;
    }

    public async Task<MessageAttachment?> GetAttachmentAsync(
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, message_id, file_name, content_type, size, part_index
            FROM attachments
            WHERE id = $attachmentId
            """;
        command.Parameters.AddWithValue("$attachmentId", attachmentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new MessageAttachment(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetInt32(5));
    }

    private static object DbValue(object? value) => value ?? DBNull.Value;

    private static IReadOnlyList<string> ReadStringArray(
        SqliteDataReader reader,
        int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(reader.GetString(ordinal)) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string declaration,
        CancellationToken cancellationToken)
    {
        await using var infoCommand = connection.CreateCommand();
        infoCommand.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await infoCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                return;
        }

        await reader.DisposeAsync();
        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration}";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }
}
