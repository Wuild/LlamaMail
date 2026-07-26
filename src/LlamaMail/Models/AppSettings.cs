namespace LlamaMail.Models;

public sealed record AppSettings(
    string Theme = "dark",
    string Language = "system",
    string MailView = "top-table",
    bool SplitMailView = true,
    bool MinimizeToTray = true,
    bool AutoUpdateEnabled = true,
    bool ShowUnreadInTitleBar = true,
    bool SpellcheckEnabled = true,
    bool PlayNotificationSound = true,
    bool BlockRemoteContent = true,
    bool DeveloperMode = false,
    IReadOnlyList<string>? RemoteContentAllowlist = null,
    IReadOnlyList<string>? MailTableColumns = null,
    string MailTableSortColumn = "date",
    bool MailTableSortDescending = true,
    IReadOnlyList<long>? CollapsedAccountIds = null,
    IReadOnlyList<long>? AccountOrder = null,
    IReadOnlyDictionary<string, IReadOnlyList<long>>? FolderOrder = null,
    bool OnboardingCompleted = false,
    string CalendarView = "month",
    bool StartOnLogin = false);
