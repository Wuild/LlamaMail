namespace LlamaMail.Views.Navigation;

/// <summary>
/// Immutable logical state for one main-window history destination.
/// Database entities are represented by stable IDs and resolved during restore.
/// </summary>
internal sealed record WindowNavigationState(
    string Section,
    string SettingsPage,
    long? MailAccountId,
    long? FolderId,
    long? MessageId,
    long? ContactAccountId,
    long? ContactId,
    long? CalendarAccountId,
    long? CalendarEventId,
    DateTime CalendarDisplayDate,
    int CalendarViewModeIndex,
    bool ShowMessagePane,
    NavigationScrollOffset MailListOffset,
    NavigationScrollOffset ContactListOffset,
    NavigationScrollOffset CalendarListOffset);

internal readonly record struct NavigationScrollOffset(double X, double Y);
