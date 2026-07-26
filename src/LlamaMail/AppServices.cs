using LlamaMail.Infrastructure.Background;
using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Services;

namespace LlamaMail;

public sealed class AppServices : IDisposable
{
    private readonly object _initializationLock = new();
    private readonly object _shutdownLock = new();
    private Task? _initializationTask;
    private Task? _shutdownTask;

    public AppServices()
    {
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LlamaMail");
        Directory.CreateDirectory(dataDirectory);

        Logs = new DebugLogService();
        Database = new LlamaMailDatabase(Path.Combine(dataDirectory, "llamamail.db"));
        BackgroundJobs = new BackgroundJobRunner(logs: Logs);
        SecretStore = new PlatformSecretStore();
        DavDiscovery = new DavDiscoveryService(BackgroundJobs, Logs);
        Accounts = new AccountService(Database, SecretStore, BackgroundJobs, DavDiscovery, Logs);
        DemoData = new DemoDataService(Database);
        MailSync = new MailSyncService(Database, SecretStore, BackgroundJobs, Logs);
        MailFilters = new MailFilterService(Database, MailSync, Logs);
        MailMonitor = new MailBackgroundMonitorService(
            Database,
            SecretStore,
            MailSync,
            MailFilters,
            Logs);
        MailSend = new MailSendService(Database, SecretStore, BackgroundJobs, Logs);
        ContactSync = new ContactSyncService(Database, SecretStore, BackgroundJobs, DavDiscovery, Logs);
        CalendarSync = new CalendarSyncService(Database, SecretStore, BackgroundJobs, DavDiscovery, Logs);
        DavMonitor = new DavBackgroundMonitorService(
            Database,
            ContactSync,
            CalendarSync,
            Logs);
        AutoUpdates = new AutoUpdateService(BackgroundJobs, Logs);
        Settings = new AppSettingsService(Path.Combine(dataDirectory, "settings.json"), BackgroundJobs);
        StartupRegistration = new StartupRegistrationService(
            BackgroundJobs,
            Logs);
    }

    public LlamaMailDatabase Database { get; }
    public DebugLogService Logs { get; }
    public BackgroundJobRunner BackgroundJobs { get; }
    public PlatformSecretStore SecretStore { get; }
    public AccountService Accounts { get; }
    public DemoDataService DemoData { get; }
    public MailSyncService MailSync { get; }
    public MailFilterService MailFilters { get; }
    public MailBackgroundMonitorService MailMonitor { get; }
    public MailSendService MailSend { get; }
    public ContactSyncService ContactSync { get; }
    public CalendarSyncService CalendarSync { get; }
    public DavBackgroundMonitorService DavMonitor { get; }
    public DavDiscoveryService DavDiscovery { get; }
    public AutoUpdateService AutoUpdates { get; }
    public AppSettingsService Settings { get; }
    public StartupRegistrationService StartupRegistration { get; }

    public Task InitializeAsync()
    {
        lock (_initializationLock)
        {
            return _initializationTask ??= BackgroundJobs.RunAsync(
                "application:initialize",
                async token =>
                {
                    await Database.InitializeAsync(token).ConfigureAwait(false);
                    await DemoData.ReconcileAsync(
                            string.Equals(
                                Environment.GetEnvironmentVariable("LLAMAMAIL_DEMO"),
                                "1",
                                StringComparison.Ordinal),
                            token)
                        .ConfigureAwait(false);
                });
        }
    }

    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownLock)
            return _shutdownTask ??= ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        await MailMonitor.DisposeAsync().ConfigureAwait(false);
        await DavMonitor.DisposeAsync().ConfigureAwait(false);
        await BackgroundJobs.ShutdownAsync().ConfigureAwait(false);
        SecretStore.Dispose();
    }
}
