using CommunityToolkit.Mvvm.ComponentModel;
using LlamaMail.Infrastructure;

namespace LlamaMail.Models;

public sealed partial class CalendarEvent :
    ObservableObject, IUiEntity<CalendarEvent>
{
    public CalendarEvent(
        long id, long accountId, string calendarName, string sourceUid,
        string summary, string? description, string? location,
        DateTimeOffset startsAt, DateTimeOffset endsAt, bool isAllDay)
    {
        Id = id;
        AccountId = accountId;
        _calendarName = calendarName;
        SourceUid = sourceUid;
        _summary = summary;
        _description = description;
        _location = location;
        _startsAt = startsAt;
        _endsAt = endsAt;
        _isAllDay = isAllDay;
    }

    public long Id { get; }
    public long AccountId { get; private set; }
    public string SourceUid { get; private set; }
    [ObservableProperty] private string _calendarName;
    [ObservableProperty] private string _summary;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDescription))]
    private string? _description;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocation))]
    private string? _location;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DateDisplay))]
    [NotifyPropertyChangedFor(nameof(DayDisplay))]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    private DateTimeOffset _startsAt;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    private DateTimeOffset _endsAt;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DateDisplay))]
    [NotifyPropertyChangedFor(nameof(DayDisplay))]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    private bool _isAllDay;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasLocation => !string.IsNullOrWhiteSpace(Location);
    public string DayDisplay =>
        LocalDateTimeFormatter.LongDate(StartsAt);
    public string DateDisplay => IsAllDay
        ? LocalDateTimeFormatter.ShortDate(StartsAt)
        : LocalDateTimeFormatter.ShortDateTime(StartsAt);
    public string TimeDisplay => IsAllDay
        ? "All day"
        : LocalDateTimeFormatter.TimeRange(StartsAt, EndsAt);
    public void UpdateFrom(CalendarEvent source)
    {
        AccountId = source.AccountId;
        CalendarName = source.CalendarName;
        SourceUid = source.SourceUid;
        Summary = source.Summary;
        Description = source.Description;
        Location = source.Location;
        StartsAt = source.StartsAt;
        EndsAt = source.EndsAt;
        IsAllDay = source.IsAllDay;
    }
}

public sealed record RemoteCalendarEvent(
    string CalendarName, string SourceUid, string Summary,
    string? Description, string? Location, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, bool IsAllDay, string? ETag);
