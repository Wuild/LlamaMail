using System.Collections.Concurrent;
using System.Diagnostics;
using LlamaMail.Services;

namespace LlamaMail.Infrastructure.Background;

/// <summary>
/// Runs network, credential-store, and database work away from Avalonia's UI thread.
/// Jobs with the same key are serialized while unrelated jobs can run concurrently.
/// </summary>
public sealed class BackgroundJobRunner : IDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _capacity;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly object _shutdownLock = new();
    private long _nextJobId;
    private Task? _shutdownTask;
    private readonly DebugLogService? _logs;

    public BackgroundJobRunner(
        int? maximumConcurrency = null,
        DebugLogService? logs = null)
    {
        _logs = logs;
        var concurrency = maximumConcurrency ?? Math.Clamp(Environment.ProcessorCount, 2, 6);
        _capacity = new SemaphoreSlim(concurrency, concurrency);
    }

    public Task RunAsync(
        string key,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default) =>
        RunAsync<object?>(
            key,
            async token =>
            {
                await operation(token).ConfigureAwait(false);
                return null;
            },
            cancellationToken);

    public Task<T> RunAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(operation);

        var jobId = Interlocked.Increment(ref _nextJobId);
        var source = ClassifySource(key);
        var task = Task.Run(
            async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                _logs?.Write(source, "debug", key, "Started");
                Debug.Assert(
                    SynchronizationContext.Current is null,
                    "Background jobs must not inherit a UI synchronization context.");
                using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _shutdown.Token);
                var token = linkedCancellation.Token;
                var keyLock = _keyLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

                // Serialize a key before taking a global execution slot. Otherwise
                // several queued jobs for one busy account can occupy every slot
                // while waiting for the same key lock and starve quick local work.
                await keyLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await _capacity.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        try
                        {
                            var result = await operation(token).ConfigureAwait(false);
                            _logs?.Write(source, "info", key, $"Completed in {stopwatch.ElapsedMilliseconds} ms");
                            return result;
                        }
                        catch (OperationCanceledException)
                        {
                            _logs?.Write(source, "warn", key, $"Cancelled after {stopwatch.ElapsedMilliseconds} ms");
                            throw;
                        }
                        catch (Exception exception)
                        {
                            _logs?.Write(source, "error", key, exception.ToString());
                            throw;
                        }
                    }
                    finally
                    {
                        _capacity.Release();
                    }
                }
                finally
                {
                    keyLock.Release();
                }
            },
            CancellationToken.None);

        _running[jobId] = task;
        _ = task.ContinueWith(
            completedTask => _running.TryRemove(jobId, out var _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private static string ClassifySource(string key)
    {
        if (key.StartsWith("smtp", StringComparison.OrdinalIgnoreCase))
            return "SMTP";
        if (key.StartsWith("imap", StringComparison.OrdinalIgnoreCase))
            return "IMAP";
        if (key.StartsWith("pop3", StringComparison.OrdinalIgnoreCase))
            return "POP3";
        if (key.Contains("carddav", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("contact", StringComparison.OrdinalIgnoreCase))
            return "CARDDAV";
        if (key.Contains("caldav", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("calendar", StringComparison.OrdinalIgnoreCase))
            return "CALDAV";
        if (key.Contains("sync", StringComparison.OrdinalIgnoreCase))
            return "SYNC";
        if (key.Contains("database", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("folder", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("message", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("account", StringComparison.OrdinalIgnoreCase))
            return "SQL";
        return "APP";
    }

    public void Dispose()
    {
        _ = ShutdownAsync();
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownLock)
            return _shutdownTask ??= ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        _shutdown.Cancel();
        while (true)
        {
            var running = _running.Values.ToArray();
            if (running.Length == 0)
                break;
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected while the application is shutting down.
            }
            catch
            {
                // Individual jobs report failures to their callers. Shutdown still
                // waits for them so shared services can be disposed safely.
            }
        }

        _shutdown.Dispose();
        _capacity.Dispose();
        foreach (var keyLock in _keyLocks.Values)
            keyLock.Dispose();
    }
}
