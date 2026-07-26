using System.Reflection;
using LlamaMail.Infrastructure.Background;
using Velopack;
using Velopack.Sources;

namespace LlamaMail.Services;

public sealed class AutoUpdateService(
    BackgroundJobRunner backgroundJobs,
    DebugLogService logs)
{
    private const string DefaultRepositoryUrl =
        "https://github.com/Wuild/LlamaMail";
    private readonly object _pendingLock = new();
    private UpdateManager? _pendingManager;
    private VelopackAsset? _pendingRelease;
    private UpdateManager? _availableManager;
    private UpdateInfo? _availableUpdate;

    public Task<AutoUpdateCheckResult> CheckAsync(
        IProgress<AutoUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "application:auto-update",
            async token =>
            {
                try
                {
                    progress?.Report(new AutoUpdateProgress(
                        AutoUpdateStage.Checking,
                        null,
                        0,
                        null));
                    var repositoryUrl =
                        Environment.GetEnvironmentVariable(
                            "LLAMAMAIL_UPDATE_REPOSITORY") ??
                        DefaultRepositoryUrl;
                    var prerelease = IsPrereleaseBuild() ||
                        string.Equals(
                            Environment.GetEnvironmentVariable(
                                "LLAMAMAIL_UPDATE_PRERELEASE"),
                            "1",
                            StringComparison.Ordinal);

                    var manager = new UpdateManager(
                        new GithubSource(
                            repositoryUrl,
                            accessToken: null,
                            prerelease));
                    if (!manager.IsInstalled)
                    {
                        return new AutoUpdateCheckResult(
                            AutoUpdateResult.NotInstalled);
                    }

                    if (manager.UpdatePendingRestart is { } pending)
                    {
                        SetPendingUpdate(manager, pending);
                        progress?.Report(new AutoUpdateProgress(
                            AutoUpdateStage.Ready,
                            pending.Version.ToString(),
                            100,
                            pending.Size));
                        return new AutoUpdateCheckResult(
                            AutoUpdateResult.ReadyToApply,
                            pending.Version.ToString(),
                            pending.Size);
                    }

                    var update = await manager
                        .CheckForUpdatesAsync()
                        .ConfigureAwait(false);
                    if (update is null)
                    {
                        progress?.Report(new AutoUpdateProgress(
                            AutoUpdateStage.UpToDate,
                            manager.CurrentVersion?.ToString(),
                            100,
                            null));
                        return new AutoUpdateCheckResult(
                            AutoUpdateResult.UpToDate);
                    }

                    var target = update.TargetFullRelease;
                    var version = target.Version.ToString();
                    var downloadSize = GetDownloadSize(update);
                    lock (_pendingLock)
                    {
                        _availableManager = manager;
                        _availableUpdate = update;
                    }
                    progress?.Report(new AutoUpdateProgress(
                        AutoUpdateStage.Available,
                        version,
                        0,
                        downloadSize));
                    return new AutoUpdateCheckResult(
                        AutoUpdateResult.Available,
                        version,
                        downloadSize);
                }
                catch (OperationCanceledException)
                    when (token.IsCancellationRequested)
                {
                    return new AutoUpdateCheckResult(
                        AutoUpdateResult.Cancelled);
                }
                catch (Exception exception)
                {
                    return HandleFailure(exception, progress);
                }
            },
            cancellationToken);

    public Task<AutoUpdateCheckResult> DownloadAvailableAsync(
        IProgress<AutoUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "application:auto-update",
            async token =>
            {
                UpdateManager? manager;
                UpdateInfo? update;
                lock (_pendingLock)
                {
                    manager = _availableManager;
                    update = _availableUpdate;
                }
                if (manager is null || update is null)
                {
                    return new AutoUpdateCheckResult(
                        AutoUpdateResult.Failed,
                        Error: "No checked update is available to download.");
                }

                try
                {
                    var target = update.TargetFullRelease;
                    var version = target.Version.ToString();
                    var downloadSize = GetDownloadSize(update);
                    progress?.Report(new AutoUpdateProgress(
                        AutoUpdateStage.Downloading,
                        version,
                        0,
                        downloadSize));
                    await manager.DownloadUpdatesAsync(
                            update,
                            value => progress?.Report(
                                new AutoUpdateProgress(
                                    AutoUpdateStage.Downloading,
                                    version,
                                    Math.Clamp(value, 0, 100),
                                    downloadSize)),
                            token)
                        .ConfigureAwait(false);

                    var release =
                        manager.UpdatePendingRestart ??
                        target;
                    SetPendingUpdate(manager, release);
                    progress?.Report(new AutoUpdateProgress(
                        AutoUpdateStage.Ready,
                        version,
                        100,
                        downloadSize));
                    return new AutoUpdateCheckResult(
                        AutoUpdateResult.ReadyToApply,
                        version,
                        downloadSize);
                }
                catch (OperationCanceledException)
                    when (token.IsCancellationRequested)
                {
                    return new AutoUpdateCheckResult(
                        AutoUpdateResult.Cancelled);
                }
                catch (Exception exception)
                {
                    return HandleFailure(exception, progress);
                }
            },
            cancellationToken);

    public async Task<AutoUpdateCheckResult> CheckAndDownloadAsync(
        IProgress<AutoUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var check = await CheckAsync(progress, cancellationToken)
            .ConfigureAwait(false);
        return check.Result == AutoUpdateResult.Available
            ? await DownloadAvailableAsync(progress, cancellationToken)
                .ConfigureAwait(false)
            : check;
    }

    public void ApplyAndRestart()
    {
        UpdateManager? manager;
        VelopackAsset? release;
        lock (_pendingLock)
        {
            manager = _pendingManager;
            release = _pendingRelease;
        }

        if (manager is null || release is null)
        {
            throw new InvalidOperationException(
                "No downloaded update is ready to apply.");
        }
        manager.ApplyUpdatesAndRestart(release, []);
    }

    private void SetPendingUpdate(
        UpdateManager manager,
        VelopackAsset release)
    {
        lock (_pendingLock)
        {
            _pendingManager = manager;
            _pendingRelease = release;
        }
    }

    private AutoUpdateCheckResult HandleFailure(
        Exception exception,
        IProgress<AutoUpdateProgress>? progress)
    {
        logs.Write(
            "APP",
            "error",
            "auto-update",
            exception.ToString());
        progress?.Report(new AutoUpdateProgress(
            AutoUpdateStage.Failed,
            null,
            0,
            null));
        return new AutoUpdateCheckResult(
            AutoUpdateResult.Failed,
            Error: exception.Message);
    }

    private static long? GetDownloadSize(UpdateInfo update)
    {
        var deltas = update.DeltasToTarget;
        if (!update.IsDowngrade && deltas.Length > 0)
        {
            var deltaSize = deltas.Sum(asset => asset.Size);
            if (deltaSize > 0)
                return deltaSize;
        }
        return update.TargetFullRelease.Size > 0
            ? update.TargetFullRelease.Size
            : null;
    }

    private static bool IsPrereleaseBuild()
    {
        var informationalVersion = typeof(AutoUpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return informationalVersion?.Contains(
            '-',
            StringComparison.Ordinal) == true;
    }
}

public sealed record AutoUpdateCheckResult(
    AutoUpdateResult Result,
    string? Version = null,
    long? DownloadSizeBytes = null,
    string? Error = null);

public sealed record AutoUpdateProgress(
    AutoUpdateStage Stage,
    string? Version,
    int Percentage,
    long? TotalBytes)
{
    public long? DownloadedBytes =>
        TotalBytes is { } total
            ? (long)Math.Round(total * Percentage / 100d)
            : null;
}

public enum AutoUpdateStage
{
    Checking,
    Available,
    Downloading,
    Ready,
    UpToDate,
    Failed
}

public enum AutoUpdateResult
{
    NotInstalled,
    UpToDate,
    Available,
    ReadyToApply,
    Cancelled,
    Failed
}
