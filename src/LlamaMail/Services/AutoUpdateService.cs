using System.Diagnostics;
using System.Reflection;
using LlamaMail.Infrastructure.Background;
using Velopack;
using Velopack.Sources;

namespace LlamaMail.Services;

public sealed class AutoUpdateService(BackgroundJobRunner backgroundJobs)
{
    private const string DefaultRepositoryUrl = "https://github.com/Wuild/LlamaMail";

    public Task<AutoUpdateResult> CheckAndDownloadAsync(
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "application:auto-update",
            async token =>
            {
                try
                {
                    var repositoryUrl =
                        Environment.GetEnvironmentVariable("LLAMAMAIL_UPDATE_REPOSITORY")
                        ?? DefaultRepositoryUrl;
                    var prerelease = IsPrereleaseBuild() ||
                        string.Equals(
                            Environment.GetEnvironmentVariable(
                                "LLAMAMAIL_UPDATE_PRERELEASE"),
                            "1",
                            StringComparison.Ordinal);

                    var manager = new UpdateManager(
                        new GithubSource(repositoryUrl, accessToken: null, prerelease));
                    if (!manager.IsInstalled)
                        return AutoUpdateResult.NotInstalled;

                    var update = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
                    if (update is null)
                        return AutoUpdateResult.UpToDate;

                    await manager.DownloadUpdatesAsync(
                            update,
                            value => progress?.Report(value),
                            token)
                        .ConfigureAwait(false);
                    return AutoUpdateResult.ReadyToApply;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return AutoUpdateResult.Cancelled;
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"Automatic update check failed: {exception}");
                    return AutoUpdateResult.Failed;
                }
            },
            cancellationToken);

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

public enum AutoUpdateResult
{
    NotInstalled,
    UpToDate,
    ReadyToApply,
    Cancelled,
    Failed
}
