using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace LlamaMail.Services;

public sealed record BackgroundMailSyncEvent(
    long AccountId,
    MailSyncResult Result,
    IReadOnlyList<MailMessage> NewMessages,
    string Reason);

/// <summary>
/// Keeps mail accounts synchronized while the application is running.
/// IMAP accounts use IDLE for immediate Inbox notifications and periodically
/// reconcile all folders. POP3 accounts poll at their configured interval.
/// </summary>
public sealed class MailBackgroundMonitorService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    MailSyncService mailSync,
    MailFilterService mailFilters,
    DebugLogService logs) : IAsyncDisposable
{
    private static readonly TimeSpan AccountRefreshInterval =
        TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryDelay =
        TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumIdleDuration =
        TimeSpan.FromMinutes(9);

    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _reconcileSignal = new(0, 1);
    private readonly Dictionary<long, AccountWorker> _workers = [];
    private Task? _supervisorTask;

    public event EventHandler<BackgroundMailSyncEvent>? AccountSynchronized;

    public void Start()
    {
        lock (_lifecycleLock)
            _supervisorTask ??= Task.Run(() => SuperviseAsync(_shutdown.Token));
    }

    public void RequestReconciliation()
    {
        try
        {
            if (_reconcileSignal.CurrentCount == 0)
                _reconcileSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A reconciliation request is already pending.
        }
        catch (ObjectDisposedException)
        {
            // Application shutdown already completed.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? supervisor;
        lock (_lifecycleLock)
        {
            _shutdown.Cancel();
            supervisor = _supervisorTask;
        }

        if (supervisor is not null)
        {
            try
            {
                await supervisor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal application shutdown.
            }
        }

        _shutdown.Dispose();
        _reconcileSignal.Dispose();
    }

    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        logs.Write("SYNC", "info", "mail-monitor", "Background mail monitor started");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var accounts = await database.GetAccountsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    ReconcileWorkers(
                        accounts.Where(account => account.SyncEmail),
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logs.Write(
                        "SYNC",
                        "error",
                        "mail-monitor:accounts",
                        exception.ToString());
                }

                await _reconcileSignal.WaitAsync(
                        AccountRefreshInterval,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            AccountWorker[] workers;
            lock (_workers)
            {
                workers = _workers.Values.ToArray();
                _workers.Clear();
            }

            foreach (var worker in workers)
                worker.Cancellation.Cancel();
            try
            {
                await Task.WhenAll(workers.Select(worker => worker.Task))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping account monitors.
            }
            finally
            {
                foreach (var worker in workers)
                    worker.Cancellation.Dispose();
            }

            logs.Write("SYNC", "info", "mail-monitor", "Background mail monitor stopped");
        }
    }

    private void ReconcileWorkers(
        IEnumerable<MailAccount> desiredAccounts,
        CancellationToken shutdownToken)
    {
        var desired = desiredAccounts.ToDictionary(account => account.Id);
        lock (_workers)
        {
            foreach (var (accountId, worker) in _workers.ToArray())
            {
                if (desired.TryGetValue(accountId, out var account) &&
                    HasSameMailConfiguration(account, worker.Account) &&
                    !worker.Task.IsCompleted)
                    continue;

                worker.Cancellation.Cancel();
                _workers.Remove(accountId);
                _ = DisposeWorkerWhenCompleteAsync(worker);
            }

            foreach (var account in desired.Values)
            {
                if (_workers.ContainsKey(account.Id))
                    continue;

                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    shutdownToken);
                var task = Task.Run(
                    () => MonitorAccountAsync(account, cancellation.Token),
                    CancellationToken.None);
                _workers[account.Id] =
                    new AccountWorker(account, cancellation, task);
            }
        }
    }

    internal static bool HasSameMailConfiguration(
        MailAccount left,
        MailAccount right) =>
        left.Id == right.Id &&
        left.Email.Equals(right.Email, StringComparison.OrdinalIgnoreCase) &&
        left.IncomingProtocol.Equals(
            right.IncomingProtocol,
            StringComparison.OrdinalIgnoreCase) &&
        left.ImapHost.Equals(right.ImapHost, StringComparison.OrdinalIgnoreCase) &&
        left.ImapPort == right.ImapPort &&
        left.ImapSecure == right.ImapSecure &&
        left.ImapUsername.Equals(
            right.ImapUsername,
            StringComparison.OrdinalIgnoreCase) &&
        left.SyncIntervalMinutes == right.SyncIntervalMinutes &&
        left.SyncLookbackMonths == right.SyncLookbackMonths;

    private static async Task DisposeWorkerWhenCompleteAsync(AccountWorker worker)
    {
        try
        {
            await worker.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when an account is disabled, deleted, or reconfigured.
        }
        catch
        {
            // The worker reports operational failures through the debug log.
        }
        finally
        {
            worker.Cancellation.Dispose();
        }
    }

    private async Task MonitorAccountAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        var scope = $"mail-monitor:{account.Id}";
        logs.Write(
            "SYNC",
            "info",
            scope,
            account.IncomingProtocol.Equals("imap", StringComparison.OrdinalIgnoreCase)
                ? "Starting IMAP IDLE monitor"
                : $"Starting POP3 polling every {account.SyncIntervalMinutes} minutes");

        // Reconcile once when the monitor starts, but do not notify for mail
        // that may simply predate this application session.
        try
        {
            await SynchronizeAndPublishAsync(
                    account,
                    "startup",
                    publishNewMessages: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logs.Write("SYNC", "error", scope, exception.ToString());
            await Task.Delay(RetryDelay, cancellationToken)
                .ConfigureAwait(false);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (account.IncomingProtocol.Equals(
                        "imap",
                        StringComparison.OrdinalIgnoreCase))
                {
                    await MonitorImapSessionAsync(account, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(
                            TimeSpan.FromMinutes(
                                Math.Clamp(account.SyncIntervalMinutes, 1, 1440)),
                            cancellationToken)
                        .ConfigureAwait(false);
                    await SynchronizeAndPublishAsync(
                            account,
                            "poll",
                            publishNewMessages: true,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logs.Write("SYNC", "error", scope, exception.ToString());
                await Task.Delay(RetryDelay, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task MonitorImapSessionAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        var credential = await secretStore.GetAsync(account.Id, "imap") ??
                         throw new InvalidOperationException(
                             "The IMAP password is missing from the system keyring.");
        using var protocolLog = MailProtocolLogging.Create(
            logs,
            "IMAP",
            $"account:{account.Id}:idle");
        using var client = new ImapClient(protocolLog);
        MailTlsValidation.Configure(
            client,
            logs,
            "IMAP",
            $"account:{account.Id}:idle",
            account.ImapHost);
        await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                account.ImapSecure
                    ? SecureSocketOptions.SslOnConnect
                    : SecureSocketOptions.StartTls,
                cancellationToken)
            .ConfigureAwait(false);
        await client.AuthenticateAsync(
                credential.Username,
                credential.Secret,
                cancellationToken)
            .ConfigureAwait(false);

        if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
        {
            logs.Write(
                "IMAP",
                "warn",
                $"account:{account.Id}:idle",
                "Server does not support IDLE; falling back to interval polling");
            await client.DisconnectAsync(true, cancellationToken)
                .ConfigureAwait(false);
            await Task.Delay(
                    TimeSpan.FromMinutes(
                        Math.Clamp(account.SyncIntervalMinutes, 1, 1440)),
                    cancellationToken)
                .ConfigureAwait(false);
            await SynchronizeAndPublishAsync(
                    account,
                    "poll",
                    publishNewMessages: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        var nextReconciliation = DateTimeOffset.UtcNow.AddMinutes(
            Math.Clamp(account.SyncIntervalMinutes, 1, 1440));

        while (!cancellationToken.IsCancellationRequested)
        {
            var inboxChanged = 0;
            using var idleDone = new CancellationTokenSource();
            var untilReconciliation = nextReconciliation - DateTimeOffset.UtcNow;
            var idleDuration = untilReconciliation <= TimeSpan.Zero
                ? TimeSpan.FromMilliseconds(1)
                : TimeSpan.FromTicks(Math.Min(
                    untilReconciliation.Ticks,
                    MaximumIdleDuration.Ticks));
            idleDone.CancelAfter(idleDuration);
            using var shutdownRegistration =
                cancellationToken.Register(idleDone.Cancel);
            EventHandler<EventArgs> countChanged = (_, _) =>
            {
                Interlocked.Exchange(ref inboxChanged, 1);
                idleDone.Cancel();
            };
            inbox.CountChanged += countChanged;
            try
            {
                await client.IdleAsync(idleDone.Token, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                inbox.CountChanged -= countChanged;
            }

            var reconciliationDue =
                DateTimeOffset.UtcNow >= nextReconciliation;
            if (Volatile.Read(ref inboxChanged) == 0 && !reconciliationDue)
                continue;

            await inbox.CloseAsync(expunge: false, cancellationToken)
                .ConfigureAwait(false);
            await client.DisconnectAsync(true, cancellationToken)
                .ConfigureAwait(false);
            await SynchronizeAndPublishAsync(
                    account,
                    Volatile.Read(ref inboxChanged) != 0 ? "imap-idle" : "poll",
                    publishNewMessages: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }
    }

    private async Task SynchronizeAndPublishAsync(
        MailAccount account,
        string reason,
        bool publishNewMessages,
        CancellationToken cancellationToken)
    {
        var knownMessages = await database
            .GetAccountMessageNotificationIdentitiesAsync(
                account.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var result = await mailSync.SyncAccountAsync(account.Id, cancellationToken)
            .ConfigureAwait(false);
        var after = await GetInboxMessagesAsync(account.Id, cancellationToken)
            .ConfigureAwait(false);
        var newInboxMessages = publishNewMessages
            ? after.Where(message =>
                    !knownMessages.Contains(message.NotificationIdentity))
                .OrderBy(message => message.ReceivedAt)
                .ToArray()
            : [];
        if (newInboxMessages.Length > 0)
        {
            await mailFilters.RunAsync(
                    account.Id,
                    newInboxMessages.Select(message => message.Id).ToArray(),
                    incomingOnly: true,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        var notificationMessages = newInboxMessages
            .Where(message => message.IsUnread)
            .ToArray();

        logs.Write(
            "SYNC",
            "info",
            $"mail-monitor:{account.Id}",
            $"{reason}: synchronized {result.MessageCount} messages; " +
            $"{newInboxMessages.Length} new Inbox messages; " +
            $"{notificationMessages.Length} unread notifications");
        AccountSynchronized?.Invoke(
            this,
            new BackgroundMailSyncEvent(
                account.Id,
                result,
                notificationMessages,
                reason));
    }

    private async Task<IReadOnlyList<MailMessage>> GetInboxMessagesAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        var inbox = await database.GetFolderByTypeAsync(
                accountId,
                "inbox",
                cancellationToken)
            .ConfigureAwait(false);
        return inbox is null
            ? []
            : await database.GetMessagesAsync(
                    inbox.Id,
                    limit: 500,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
    }

    private sealed record AccountWorker(
        MailAccount Account,
        CancellationTokenSource Cancellation,
        Task Task);
}
