using Avalonia.Controls;
using Avalonia.Interactivity;
using LlamaMail.Infrastructure;
using LlamaMail.Models;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class CalendarEventWindow : Window
{
    private CalendarEvent? _editingEvent;

    public IReadOnlyList<CalendarTimeOption> TimeOptions { get; } =
        Enumerable.Range(0, 24 * 4)
            .Select(index => new CalendarTimeOption(
                TimeSpan.FromMinutes(index * 15)))
            .ToArray();

    public CalendarEventWindow()
    {
        InitializeComponent();
        var start = DateTimeOffset.Now.AddHours(1);
        start = new DateTimeOffset(
            start.Year,
            start.Month,
            start.Day,
            start.Hour,
            0,
            0,
            start.Offset);
        var end = start.AddHours(1);
        StartDatePicker.SelectedDate = start.LocalDateTime;
        EndDatePicker.SelectedDate = end.LocalDateTime;
        SelectedStartTime = FindClosestTime(start.TimeOfDay);
        SelectedEndTime = FindClosestTime(end.TimeOfDay);
    }

    public CalendarEventWindow(
        IEnumerable<MailAccount> accounts,
        MailAccount selectedAccount) : this()
    {
        Accounts = accounts.ToArray();
        SelectedAccount =
            Accounts.FirstOrDefault(account => account.Id == selectedAccount.Id) ??
            Accounts.FirstOrDefault();
        DataContext = this;
    }

    public CalendarEventWindow(
        IEnumerable<MailAccount> accounts,
        MailAccount selectedAccount,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        bool isAllDay = false) : this(accounts, selectedAccount)
    {
        SetSchedule(startsAt, endsAt, isAllDay);
    }

    public CalendarEventWindow(
        IEnumerable<MailAccount> accounts,
        MailAccount selectedAccount,
        CalendarEvent calendarEvent) : this(
            accounts,
            selectedAccount,
            calendarEvent.StartsAt,
            calendarEvent.EndsAt,
            calendarEvent.IsAllDay)
    {
        _editingEvent = calendarEvent;
        Title = "Edit event";
        SummaryBox.Text = calendarEvent.Summary;
        DescriptionBox.Text = calendarEvent.Description;
        LocationBox.Text = calendarEvent.Location;
        AccountSelect.IsEnabled = false;
        SaveButton.Content = "Save changes";
    }

    public IReadOnlyList<MailAccount> Accounts { get; private set; } = [];
    public MailAccount? SelectedAccount { get; set; }
    public CalendarTimeOption? SelectedStartTime { get; set; }
    public CalendarTimeOption? SelectedEndTime { get; set; }
    public NewCalendarEventRequest? EventRequest { get; private set; }
    public CalendarEvent? EditingEvent => _editingEvent;

    private void SetSchedule(
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        bool isAllDay)
    {
        if (endsAt <= startsAt)
            endsAt = startsAt.AddHours(1);

        StartDatePicker.SelectedDate = startsAt.LocalDateTime;
        EndDatePicker.SelectedDate = endsAt.LocalDateTime;
        SelectedStartTime = FindClosestTime(startsAt.TimeOfDay);
        SelectedEndTime = FindClosestTime(endsAt.TimeOfDay);
        StartTimeSelect.SelectedItem = SelectedStartTime;
        EndTimeSelect.SelectedItem = SelectedEndTime;
        AllDayBox.IsChecked = isAllDay;
    }

    private CalendarTimeOption FindClosestTime(TimeSpan value) =>
        TimeOptions.MinBy(option =>
            Math.Abs((option.Value - value).TotalMinutes)) ??
        TimeOptions[0];

    private void Cancel_Click(object? sender, RoutedEventArgs e) =>
        Close(false);

    private void OpenStartDatePicker_Click(
        object? sender,
        RoutedEventArgs e) =>
        StartDatePicker.IsDropDownOpen = true;

    private void OpenEndDatePicker_Click(
        object? sender,
        RoutedEventArgs e) =>
        EndDatePicker.IsDropDownOpen = true;

    private void Create_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAccount is null)
        {
            ValidationToast.ShowFor(
                "Select an account for this event.",
                AccountSelect);
            return;
        }
        if (string.IsNullOrWhiteSpace(SummaryBox.Text))
        {
            ValidationToast.ShowFor(
                "Enter a title for this event.",
                SummaryBox);
            return;
        }
        if (StartDatePicker.SelectedDate is not { } startDate)
        {
            ValidationToast.ShowFor(
                "Select a start date.",
                StartDatePicker);
            return;
        }
        if (EndDatePicker.SelectedDate is not { } endDate)
        {
            ValidationToast.ShowFor(
                "Select an end date.",
                EndDatePicker);
            return;
        }

        var allDay = AllDayBox.IsChecked == true;
        var start = allDay
            ? startDate.Date
            : startDate.Date + (SelectedStartTime?.Value ?? TimeSpan.Zero);
        var end = allDay
            ? endDate.Date.AddDays(1)
            : endDate.Date + (SelectedEndTime?.Value ?? TimeSpan.Zero);
        if (end <= start)
        {
            if (allDay)
                ValidationToast.ShowFor(
                    "The event must end after it starts.",
                    EndDatePicker);
            else
                ValidationToast.ShowFor(
                    "The event must end after it starts.",
                    EndTimeSelect,
                    EndDatePicker);
            return;
        }

        EventRequest = new NewCalendarEventRequest(
            SummaryBox.Text.Trim(),
            DescriptionBox.Text?.Trim(),
            LocationBox.Text?.Trim(),
            start,
            end,
            allDay);
        Close(true);
    }
}

public sealed record CalendarTimeOption(TimeSpan Value)
{
    public string Display => LocalDateTimeFormatter.ShortTime(Value);
}
