using LlamaMail.Infrastructure.Data;
using LlamaMail.Models;

namespace LlamaMail.Services;

/// <summary>
/// Runs CardDAV and CalDAV synchronization on independent workers. A slow or
/// unavailable DAV service never occupies the UI thread or blocks mail sync.
/// </summary>
public sealed class DavBackgroundMonitorService(
    LlamaMailDatabase database,
    ContactSyncService contactSync,
    CalendarSyncService calendarSync,
    DebugLogService logs) : IAsyncDisposable
{
    private static readonly TimeSpan AccountRefreshInterval =
        TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _reconcileSignal = new(0, 1);
    private readonly Dictionary<long, DavWorker> _contactWorkers = [];
    private readonly Dictionary<long, DavWorker> _calendarWorkers = [];
    private Task? _supervisorTask;

    public event Action<ContactSyncResult>? ContactSynchronized;
    public event Action<CalendarSyncResult>? CalendarSynchronized;
    public event Action<string, long, Exception>? SynchronizationFailed;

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
        logs.Write("SYNC", "info", "dav-monitor", "Background DAV monitor started");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var accounts = await database.GetAccountsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    ReconcileWorkers(
                        _contactWorkers,
                        accounts.Where(account => account.SyncContacts),
                        "carddav",
                        RunContactWorkerAsync,
                        cancellationToken);
                    ReconcileWorkers(
                        _calendarWorkers,
                        accounts.Where(account => account.SyncCalendar),
                        "caldav",
                        RunCalendarWorkerAsync,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (
                    cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logs.Write(
                        "SYNC",
                        "error",
                        "dav-monitor:accounts",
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
            var workers = DrainWorkers(_contactWorkers)
                .Concat(DrainWorkers(_calendarWorkers))
                .ToArray();
            foreach (var worker in workers)
                worker.Cancellation.Cancel();
            await Task.WhenAll(workers.Select(DisposeWorkerWhenCompleteAsync))
                .ConfigureAwait(false);
            logs.Write("SYNC", "info", "dav-monitor", "Background DAV monitor stopped");
        }
    }

    private void ReconcileWorkers(
        Dictionary<long, DavWorker> workers,
        IEnumerable<MailAccount> desiredAccounts,
        string module,
        Func<MailAccount, CancellationToken, Task> runWorker,
        CancellationToken shutdownToken)
    {
        var desired = desiredAccounts.ToDictionary(account => account.Id);
        lock (workers)
        {
            foreach (var (accountId, worker) in workers.ToArray())
            {
                if (desired.TryGetValue(accountId, out var account) &&
                    HasSameDavConfiguration(account, worker.Account, module) &&
                    !worker.Task.IsCompleted)
                    continue;

                worker.Cancellation.Cancel();
                workers.Remove(accountId);
                _ = DisposeWorkerWhenCompleteAsync(worker);
            }

            foreach (var account in desired.Values)
            {
                if (workers.ContainsKey(account.Id))
                    continue;

                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    shutdownToken);
                var task = Task.Run(
                    () => runWorker(account, cancellation.Token),
                    CancellationToken.None);
                workers[account.Id] = new DavWorker(account, cancellation, task);
            }
        }
    }

    private async Task RunContactWorkerAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await contactSync.SyncAccountAsync(
                        account.Id,
                        cancellationToken)
                    .ConfigureAwait(false);
                ContactSynchronized?.Invoke(result);
                await DelayUntilNextRunAsync(account, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                ReportFailure("carddav", account.Id, exception);
                await Task.Delay(RetryDelay, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task RunCalendarWorkerAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await calendarSync.SyncAccountAsync(
                        account.Id,
                        cancellationToken)
                    .ConfigureAwait(false);
                CalendarSynchronized?.Invoke(result);
                await DelayUntilNextRunAsync(account, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                ReportFailure("caldav", account.Id, exception);
                await Task.Delay(RetryDelay, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private void ReportFailure(string module, long accountId, Exception exception)
    {
        logs.Write(
            module.Equals("carddav", StringComparison.OrdinalIgnoreCase)
                ? "CARDDAV"
                : "CALDAV",
            "error",
            $"{module}-monitor:{accountId}",
            exception.ToString());
        SynchronizationFailed?.Invoke(module, accountId, exception);
    }

    private static Task DelayUntilNextRunAsync(
        MailAccount account,
        CancellationToken cancellationToken) =>
        Task.Delay(
            TimeSpan.FromMinutes(
                Math.Clamp(account.SyncIntervalMinutes, 1, 1440)),
            cancellationToken);

    private static bool HasSameDavConfiguration(
        MailAccount left,
        MailAccount right,
        string module)
    {
        if (left.Id != right.Id ||
            !left.Email.Equals(right.Email, StringComparison.OrdinalIgnoreCase) ||
            !left.ImapHost.Equals(right.ImapHost, StringComparison.OrdinalIgnoreCase) ||
            left.SyncIntervalMinutes != right.SyncIntervalMinutes)
            return false;

        return module.Equals("carddav", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(
                  left.CardDavUrl,
                  right.CardDavUrl,
                  StringComparison.OrdinalIgnoreCase) &&
              left.CardDavUsername.Equals(
                  right.CardDavUsername,
                  StringComparison.OrdinalIgnoreCase)
            : string.Equals(
                  left.CalDavUrl,
                  right.CalDavUrl,
                  StringComparison.OrdinalIgnoreCase) &&
              left.CalDavUsername.Equals(
                  right.CalDavUsername,
                  StringComparison.OrdinalIgnoreCase);
    }

    private static DavWorker[] DrainWorkers(
        Dictionary<long, DavWorker> workers)
    {
        lock (workers)
        {
            var result = workers.Values.ToArray();
            workers.Clear();
            return result;
        }
    }

    private static async Task DisposeWorkerWhenCompleteAsync(DavWorker worker)
    {
        try
        {
            await worker.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when a worker is refreshed or the app shuts down.
        }
        catch
        {
            // Failures are already reported by the worker.
        }
        finally
        {
            worker.Cancellation.Dispose();
        }
    }

    private sealed record DavWorker(
        MailAccount Account,
        CancellationTokenSource Cancellation,
        Task Task);
}
