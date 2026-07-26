using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LlamaMail.Infrastructure;
using LlamaMail.Services;
using LlamaMail.ViewModels;
using LlamaMail.Views.Navigation;
using Lucide.Avalonia;
using System.Diagnostics;

namespace LlamaMail.Views;

public partial class MainWindow : Window
{
    private const double CalendarHourHeight = 56;
    private const int CalendarSlotMinutes = 30;
    private const int CalendarSlotsPerDay = 24 * 60 / CalendarSlotMinutes;

    private static readonly DataFormat<Models.MailMessage> MessageDragFormat =
        DataFormat.CreateInProcessFormat<Models.MailMessage>("llamamail-message");
    private static readonly DataFormat<IReadOnlyList<Models.MailMessage>>
        MessageBatchDragFormat =
            DataFormat.CreateInProcessFormat<IReadOnlyList<Models.MailMessage>>(
                "llamamail-message-batch");

    private readonly Stack<WindowNavigationState> _backHistory = new();
    private readonly Stack<WindowNavigationState> _forwardHistory = new();
    private readonly SemaphoreSlim _historyNavigationGate = new(1, 1);
    private WindowNavigationState? _currentNavigationState;
    private bool _navigationCaptureScheduled;
    private int _navigationCaptureRevision;
    private bool _restoringNavigation;
    private string? _draggedMailColumn;
    private string? _mailColumnDropTarget;
    private Point _mailHeaderPointerStart;
    private bool _mailHeaderWasDragged;
    private bool _isCompactMail;
    private bool _showCompactMessage;
    private bool _toolbarUpdatePending;
    private bool _responsiveLayoutUpdatePending;
    private double _sideMailListExtent = 420;
    private double _topMailListExtent = 340;
    private long? _draggedAccountId;
    private Dictionary<AccountMailboxViewModel, bool>? _accountCollapseStates;
    private Point _accountDragStart;
    private bool _accountWasDragged;
    private long? _draggedFolderId;
    private long? _draggedFolderAccountId;
    private bool? _draggedFolderIsProtected;
    private Control? _draggedNavigationVisual;
    private Control? _reorderDropTargetVisual;
    private bool _reorderDropAfter;
    private Models.MailMessage? _pendingMessageDrag;
    private IReadOnlyList<Models.MailMessage>? _pendingMessageDragSelection;
    private PointerPressedEventArgs? _messageDragTrigger;
    private Point _messageDragStart;
    private bool _messageDragInProgress;
    private Point? _mailSelectionBoxStart;
    private bool _mailSelectionBoxActive;
    private HashSet<Models.MailMessage> _mailSelectionBoxBase = [];
    private int _messageTapRevision;
    private bool _syncingMailListSelection;
    private bool _mailBulkGestureActive;
    private bool _clearingPreviewForBulkSelection;
    private SettingsWindow? _settingsWindow;
    private AddAccountWindow? _addAccountWindow;
    private SearchOverlayWindow? _searchOverlayWindow;
    private DebugLogWindow? _debugLogWindow;
    private HelpWindow? _helpWindow;
    private Control? _calendarSelectionSurface;
    private Border? _calendarSelectionPreview;
    private TextBlock? _calendarSelectionLabel;
    private CalendarWeekDayViewModel? _calendarSelectionDay;
    private int _calendarSelectionDayIndex;
    private int _calendarSelectionAnchorSlot;
    private bool _calendarSelectionWasDragged;

    private static readonly Dictionary<string, double> MailColumnWeights =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["subject"] = 360, ["from"] = 220, ["recipient"] = 220, ["date"] = 170,
            ["read_status"] = 96, ["flagged"] = 72, ["tag"] = 120, ["account"] = 180,
            ["location"] = 180, ["size"] = 92
        };

    private static readonly IReadOnlyDictionary<string, string> MailColumnLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["subject"] = "SUBJECT", ["from"] = "FROM", ["recipient"] = "RECIPIENT",
            ["date"] = "DATE", ["read_status"] = "READ STATUS", ["flagged"] = "STARRED",
            ["tag"] = "TAG", ["account"] = "ACCOUNT", ["location"] = "LOCATION", ["size"] = "SIZE"
        };

    public MainWindow()
    {
        InitializeComponent();
        HtmlMessageView.PrintRequested += (_, _) => PrintSelectedMessage();
        HtmlMessageView.HistoryNavigationRequested += (_, args) =>
            QueueHistoryNavigation(args.Forward);
        MainAttachmentsView.OpenRequested += attachment => _ = OpenAttachmentAsync(attachment);
        MainAttachmentsView.SaveRequested += attachment => _ = SaveAttachmentAsync(attachment);
        OnboardingAccountView.SetSidebarWidth(440);
        OnboardingAccountView.AccountAdded += OnOnboardingAccountAdded;
        OnboardingAccountView.CancelRequested += OnOnboardingAccountCancelled;
        Closing += OnClosing;
        PropertyChanged += OnWindowPropertyChanged;
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnWindowSizeChanged;
        LayoutUpdated += (_, _) => ScheduleToolbarOverflowUpdate();
        AddHandler(
            PointerPressedEvent,
            OnNavigationSnapshotPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerPressedEvent,
            OnNavigationPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            KeyDownEvent,
            OnGlobalKeyDown,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerPressedEvent,
            CalendarWeekDay_PointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerMovedEvent,
            CalendarWeekDay_PointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerReleasedEvent,
            CalendarWeekDay_PointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerPressedEvent,
            OnReorderPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerMovedEvent,
            OnReorderPointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerReleasedEvent,
            OnReorderPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName ==
                    nameof(MainViewModel.IsNavigationTransitionActive) &&
                !viewModel.IsNavigationTransitionActive)
                ScheduleNavigationCapture();
            var isAutomaticMessageSelection =
                args.PropertyName == nameof(MainViewModel.SelectedMessage) &&
                viewModel.IsAutomaticallySelectingMessage;
            if (args.PropertyName ==
                nameof(MainViewModel.CalendarViewModeIndex))
            {
                RefreshCurrentNavigationSnapshot(viewModel);
            }
            if (!isAutomaticMessageSelection &&
                args.PropertyName is nameof(MainViewModel.CurrentSection) or
                    nameof(MainViewModel.CurrentSettingsPage) or
                    nameof(MainViewModel.SelectedAccount) or
                    nameof(MainViewModel.SelectedContactAccount) or
                    nameof(MainViewModel.SelectedCalendarAccount) or
                    nameof(MainViewModel.SelectedFolder) or
                    nameof(MainViewModel.SelectedMessage) or
                    nameof(MainViewModel.SelectedContact) or
                    nameof(MainViewModel.SelectedCalendarEvent) or
                    nameof(MainViewModel.CalendarDisplayDate))
                ScheduleNavigationCapture();
            if (args.PropertyName == nameof(MainViewModel.SettingsMailViewIndex))
                ApplyMailViewLayout(viewModel.SettingsMailViewIndex);
            if (args.PropertyName == nameof(MainViewModel.SettingsSplitMailView))
                ApplyMailViewLayout(viewModel.SettingsMailViewIndex);
            if (_isCompactMail &&
                args.PropertyName is nameof(MainViewModel.SelectedAccount) or
                    nameof(MainViewModel.SelectedFolder))
            {
                _showCompactMessage = false;
                ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
            }
            if (args.PropertyName == nameof(MainViewModel.SelectedMessage))
            {
                if (!_clearingPreviewForBulkSelection)
                    SyncMailListSelection(viewModel.SelectedMessage);
                ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
            }
            if (args.PropertyName is nameof(MainViewModel.MailTableColumns) or
                nameof(MainViewModel.MailTableSortColumn) or
                nameof(MainViewModel.MailTableSortDescending))
                RefreshMailTableGrids();
            if (args.PropertyName == nameof(MainViewModel.IsSearchModalOpen))
                UpdateSearchOverlay(viewModel);
            if (args.PropertyName == nameof(MainViewModel.CalendarViewModeIndex) &&
                viewModel.IsCalendarListView)
                Dispatcher.UIThread.Post(ScrollCalendarWeekToCurrentTime);
        };
        viewModel.SettingsWindowRequested += (_, _) => OpenSettingsWindow();
        viewModel.NotificationMessageRequested += message =>
            _ = OpenNotificationMessageAsync(viewModel, message);
        viewModel.LocalDraftRequested += draft =>
            _ = OpenLocalDraftAsync(viewModel, draft);
        _currentNavigationState = CaptureWindowState(viewModel);
        ApplyMailViewLayout(viewModel.SettingsMailViewIndex);
    }

    private async Task OpenLocalDraftAsync(
        MainViewModel viewModel,
        Models.LocalDraft draft)
    {
        if (Application.Current is not App app)
            return;
        var dialog = new ComposeWindow(
            app.Services.MailSend,
            viewModel.Accounts,
            draft);
        await dialog.ShowDialog<bool>(this);
    }

    private void CalendarWeekScrollViewer_Loaded(
        object? sender,
        RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(ScrollCalendarWeekToCurrentTime);

    private void ScrollCalendarWeekToCurrentTime()
    {
        var now = DateTime.Now;
        var target = Math.Max(
            0,
            (now.Hour + now.Minute / 60d) * CalendarHourHeight - 220);
        CalendarWeekScrollViewer.Offset =
            new Vector(CalendarWeekScrollViewer.Offset.X, target);
    }

    private void CalendarWeekDay_PointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (!IsCalendarWeekTimelineSource(e.Source) ||
            e.GetCurrentPoint(CalendarWeekTimeline).Properties.PointerUpdateKind !=
            PointerUpdateKind.LeftButtonPressed ||
            e.Source is Visual source &&
            source.GetVisualAncestors()
                .Prepend(source)
                .OfType<Button>()
                .Any())
            return;

        if (DataContext is not MainViewModel viewModel ||
            viewModel.CalendarWeekDays.Count == 0 ||
            CalendarWeekTimeline.Bounds.Width <= 0)
            return;

        var position = e.GetPosition(CalendarWeekTimeline);
        _calendarSelectionDayIndex = Math.Clamp(
            (int)(position.X /
                  (CalendarWeekTimeline.Bounds.Width /
                   viewModel.CalendarWeekDays.Count)),
            0,
            viewModel.CalendarWeekDays.Count - 1);
        _calendarSelectionSurface = CalendarWeekTimeline;
        _calendarSelectionPreview = CalendarTimeSelectionPreview;
        _calendarSelectionLabel = CalendarTimeSelectionLabel;
        _calendarSelectionDay =
            viewModel.CalendarWeekDays[_calendarSelectionDayIndex];
        _calendarSelectionAnchorSlot = GetCalendarSlot(position.Y);
        _calendarSelectionWasDragged = false;
        CalendarTimeHoverPreview.IsVisible = false;
        UpdateCalendarSelectionPreview(_calendarSelectionAnchorSlot);
        CalendarTimeSelectionPreview.IsVisible = true;
        e.Pointer.Capture(CalendarWeekTimeline);
        e.Handled = true;
    }

    private void CalendarWeekDay_PointerMoved(
        object? sender,
        PointerEventArgs e)
    {
        if (_calendarSelectionSurface is not { } surface)
        {
            UpdateCalendarHoverPreview(e);
            return;
        }

        if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed)
            return;

        var currentSlot = GetCalendarSlot(e.GetPosition(surface).Y);
        _calendarSelectionWasDragged |=
            currentSlot != _calendarSelectionAnchorSlot;
        UpdateCalendarSelectionPreview(currentSlot);
        e.Handled = true;
    }

    private void UpdateCalendarHoverPreview(PointerEventArgs e)
    {
        if (!IsCalendarWeekTimelineSource(e.Source) ||
            e.Source is Visual source &&
            source.GetVisualAncestors()
                .Prepend(source)
                .OfType<Button>()
                .Any() ||
            DataContext is not MainViewModel viewModel ||
            viewModel.CalendarWeekDays.Count == 0 ||
            CalendarWeekTimeline.Bounds.Width <= 0)
        {
            CalendarTimeHoverPreview.IsVisible = false;
            return;
        }

        var position = e.GetPosition(CalendarWeekTimeline);
        var dayWidth = CalendarWeekTimeline.Bounds.Width /
                       viewModel.CalendarWeekDays.Count;
        var dayIndex = Math.Clamp(
            (int)(position.X / dayWidth),
            0,
            viewModel.CalendarWeekDays.Count - 1);
        var slot = GetCalendarSlot(position.Y);
        var slotHeight =
            CalendarHourHeight * CalendarSlotMinutes / 60d;
        var slotCount = Math.Min(2, CalendarSlotsPerDay - slot);

        CalendarTimeHoverPreview.Width = Math.Max(4, dayWidth - 6);
        CalendarTimeHoverPreview.Height =
            Math.Max(4, slotCount * slotHeight - 2);
        CalendarTimeHoverPreview.Margin = new Thickness(
            dayIndex * dayWidth + 3,
            slot * slotHeight + 1,
            0,
            0);
        CalendarTimeHoverPreview.IsVisible = true;
    }

    private async void CalendarWeekDay_PointerReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        if (_calendarSelectionSurface is not { } surface ||
            _calendarSelectionDay is not { } day)
            return;

        var releasedSlot = GetCalendarSlot(e.GetPosition(surface).Y);
        var firstSlot = Math.Min(_calendarSelectionAnchorSlot, releasedSlot);
        var lastSlot = _calendarSelectionWasDragged
            ? Math.Max(_calendarSelectionAnchorSlot, releasedSlot)
            : Math.Min(CalendarSlotsPerDay - 1, firstSlot + 1);
        var endSlot = Math.Min(CalendarSlotsPerDay, lastSlot + 1);
        var start = ToLocalDateTimeOffset(
            day.Date.Date.AddMinutes(firstSlot * CalendarSlotMinutes));
        var end = ToLocalDateTimeOffset(
            day.Date.Date.AddMinutes(endSlot * CalendarSlotMinutes));

        ClearCalendarTimeSelection(e.Pointer);
        e.Handled = true;
        await OpenCalendarEventDialogAsync(start, end);
    }

    private bool IsCalendarWeekTimelineSource(object? source)
    {
        if (source is not Visual visual)
            return false;

        return visual.GetVisualAncestors()
            .Prepend(visual)
            .Any(item => ReferenceEquals(item, CalendarWeekTimeline));
    }

    private void UpdateCalendarSelectionPreview(int currentSlot)
    {
        if (_calendarSelectionPreview is null)
            return;

        var firstSlot = Math.Min(_calendarSelectionAnchorSlot, currentSlot);
        var lastSlot = _calendarSelectionWasDragged
            ? Math.Max(_calendarSelectionAnchorSlot, currentSlot)
            : Math.Min(CalendarSlotsPerDay - 1, firstSlot + 1);
        var slotCount = Math.Max(
            1,
            Math.Min(CalendarSlotsPerDay, lastSlot + 1) - firstSlot);
        var slotHeight =
            CalendarHourHeight * CalendarSlotMinutes / 60d;
        var dayCount =
            (DataContext as MainViewModel)?.CalendarWeekDays.Count ?? 7;
        var dayWidth = CalendarWeekTimeline.Bounds.Width /
                       Math.Max(1, dayCount);
        _calendarSelectionPreview.Width = Math.Max(4, dayWidth - 6);
        _calendarSelectionPreview.Margin =
            new Thickness(
                _calendarSelectionDayIndex * dayWidth + 3,
                firstSlot * slotHeight + 1,
                0,
                0);
        _calendarSelectionPreview.Height =
            Math.Max(4, slotCount * slotHeight - 2);
        if (_calendarSelectionLabel is not null)
        {
            var start = TimeSpan.FromMinutes(
                firstSlot * CalendarSlotMinutes);
            var end = TimeSpan.FromMinutes(
                Math.Min(CalendarSlotsPerDay, firstSlot + slotCount) *
                CalendarSlotMinutes);
            _calendarSelectionLabel.Text =
                $"{LocalDateTimeFormatter.ShortTime(start)}–" +
                $"{LocalDateTimeFormatter.ShortTime(end)}";
        }
    }

    private static int GetCalendarSlot(double y)
    {
        var slotHeight =
            CalendarHourHeight * CalendarSlotMinutes / 60d;
        return Math.Clamp(
            (int)Math.Floor(Math.Max(0, y) / slotHeight),
            0,
            CalendarSlotsPerDay - 1);
    }

    private void ClearCalendarTimeSelection(IPointer pointer)
    {
        pointer.Capture(null);
        if (_calendarSelectionPreview is not null)
            _calendarSelectionPreview.IsVisible = false;
        CalendarTimeHoverPreview.IsVisible = false;
        _calendarSelectionSurface = null;
        _calendarSelectionPreview = null;
        _calendarSelectionLabel = null;
        _calendarSelectionDay = null;
        _calendarSelectionWasDragged = false;
    }

    private static DateTimeOffset ToLocalDateTimeOffset(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(
            local,
            TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private async Task OpenNotificationMessageAsync(
        MainViewModel viewModel,
        Models.MailMessage? message)
    {
        if (Application.Current is App app)
            app.ActivateMainWindow();
        _settingsWindow?.Close();
        viewModel.CurrentSection = "mail";
        if (message is not null)
        {
            await viewModel.RestoreNavigationAsync(
                message.AccountId,
                message.FolderId,
                message.Id);
            if (!viewModel.SettingsSplitMailView &&
                viewModel.SelectedMessage is not null)
            {
                _showCompactMessage = true;
                ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
            }
        }
    }

    private void UpdateSearchOverlay(MainViewModel viewModel)
    {
        if (viewModel.IsSearchModalOpen)
        {
            if (_searchOverlayWindow is { IsVisible: true })
            {
                _searchOverlayWindow.Activate();
                return;
            }

            _searchOverlayWindow = new SearchOverlayWindow(this, viewModel);
            _searchOverlayWindow.Closed += (_, _) => _searchOverlayWindow = null;
            _searchOverlayWindow.Show(this);
            return;
        }

        _searchOverlayWindow?.CloseFromViewModel();
    }

    private void OpenSettingsWindow()
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow { DataContext = viewModel };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show(this);
    }

    private void MailTableGrid_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Grid grid)
        {
            ConfigureMailTableGrid(grid);
            if (ReferenceEquals(grid, TopMailHeaderGrid))
            {
                foreach (var header in grid.Children.OfType<Button>()
                             .Where(button => button.Tag is string key &&
                                              MailColumnWeights.ContainsKey(key)))
                {
                    header.RemoveHandler(PointerPressedEvent, MailHeader_PointerPressed);
                    header.RemoveHandler(PointerMovedEvent, MailHeader_PointerMoved);
                    header.RemoveHandler(PointerReleasedEvent, MailHeader_PointerReleased);
                    header.AddHandler(
                        PointerPressedEvent,
                        MailHeader_PointerPressed,
                        RoutingStrategies.Bubble,
                        handledEventsToo: true);
                    header.AddHandler(
                        PointerMovedEvent,
                        MailHeader_PointerMoved,
                        RoutingStrategies.Bubble,
                        handledEventsToo: true);
                    header.AddHandler(
                        PointerReleasedEvent,
                        MailHeader_PointerReleased,
                        RoutingStrategies.Bubble,
                        handledEventsToo: true);
                }
            }
        }
    }

    private void ConfigureMailTableGrid(Grid grid)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        var isHeaderGrid = ReferenceEquals(grid, TopMailHeaderGrid);
        if (isHeaderGrid)
        {
            foreach (var splitter in grid.Children
                         .OfType<GridSplitter>()
                         .Where(splitter => Equals(splitter.Tag, "mail-column-splitter"))
                         .ToList())
                grid.Children.Remove(splitter);
        }

        // Keep a stable definition collection. Removing definitions while the
        // grid is already in a layout pass can leave realized row children
        // pointing at a column index that no longer exists, which causes
        // Avalonia.Grid.MeasureCell to throw. Unused slots are collapsed.
        var requiredDefinitionCount = MailColumnLabels.Count * 2 - 1;
        while (grid.ColumnDefinitions.Count < requiredDefinitionCount)
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(0)));

        foreach (var definition in grid.ColumnDefinitions)
            definition.Width = new GridLength(0);

        for (var index = 0; index < viewModel.MailTableColumns.Count; index++)
        {
            var key = viewModel.MailTableColumns[index];
            grid.ColumnDefinitions[index * 2].Width = new GridLength(
                MailColumnWeights.GetValueOrDefault(key, 100),
                GridUnitType.Star);
            if (index < viewModel.MailTableColumns.Count - 1)
                grid.ColumnDefinitions[index * 2 + 1].Width = new GridLength(1);
        }

        foreach (var child in grid.Children.ToList())
        {
            if (child.Tag is not string key)
                continue;
            var index = viewModel.MailTableColumns.ToList().IndexOf(key);
            child.IsVisible = index >= 0;
            if (index >= 0)
                Grid.SetColumn(child, index * 2);
            if (child is Button header)
            {
                var arrow = viewModel.MailTableSortColumn == key
                    ? viewModel.MailTableSortDescending ? "  ▼" : "  ▲"
                    : "";
                header.Content = MailColumnLabels.GetValueOrDefault(key, key.ToUpperInvariant()) + arrow;
            }
        }

        if (!isHeaderGrid)
            return;
        for (var index = 0; index < viewModel.MailTableColumns.Count - 1; index++)
        {
            var splitter = new GridSplitter
            {
                Tag = "mail-column-splitter",
                Width = 5,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Cursor = new Cursor(StandardCursorType.SizeWestEast)
            };
            splitter.Classes.Add("mail-column-splitter");
            Grid.SetColumn(splitter, index * 2 + 1);
            splitter.DragDelta += (_, _) => SynchronizeMailColumnWidths(viewModel);
            grid.Children.Add(splitter);
        }
    }

    private void SynchronizeMailColumnWidths(MainViewModel viewModel)
    {
        for (var index = 0; index < viewModel.MailTableColumns.Count; index++)
        {
            var definitionIndex = index * 2;
            if (definitionIndex < TopMailHeaderGrid.ColumnDefinitions.Count)
                MailColumnWeights[viewModel.MailTableColumns[index]] =
                    Math.Max(48, TopMailHeaderGrid.ColumnDefinitions[definitionIndex].ActualWidth);
        }

        foreach (var grid in this.GetVisualDescendants().OfType<Grid>()
                     .Where(grid => !ReferenceEquals(grid, TopMailHeaderGrid) &&
                                    grid.Children.Any(child => child.Tag is string key &&
                                                               MailColumnWeights.ContainsKey(key))))
            ConfigureMailTableGrid(grid);
    }

    private void RefreshMailTableGrids()
    {
        foreach (var grid in this.GetVisualDescendants().OfType<Grid>()
                     .Where(grid => grid.Children.Any(child => child.Tag is string key &&
                                                              MailColumnWeights.ContainsKey(key))))
            ConfigureMailTableGrid(grid);
    }

    private void MailHeader_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Button { Tag: string key } button ||
            !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
            return;
        _draggedMailColumn = key;
        _mailColumnDropTarget = null;
        _mailHeaderPointerStart = e.GetPosition(TopMailHeaderGrid);
        _mailHeaderWasDragged = false;
        MailColumnDragGhostText.Text =
            MailColumnLabels.GetValueOrDefault(key, key.ToUpperInvariant());
        e.Pointer.Capture(button);
    }

    private void MailHeader_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedMailColumn is null ||
            DataContext is not MainViewModel viewModel ||
            !e.GetCurrentPoint(TopMailHeaderGrid).Properties.IsLeftButtonPressed)
            return;
        var position = e.GetPosition(TopMailHeaderGrid);
        if (!_mailHeaderWasDragged &&
            Math.Abs(position.X - _mailHeaderPointerStart.X) < 4)
            return;
        _mailHeaderWasDragged = true;
        var dragOverlay = MailColumnDragGhost.GetVisualParent() as Visual;
        if (dragOverlay is null)
            return;
        var overlayPosition = e.GetPosition(dragOverlay);
        MailColumnDragGhost.RenderTransform =
            new TranslateTransform(overlayPosition.X + 12, overlayPosition.Y + 12);
        MailColumnDragGhost.IsVisible = true;

        var target = TopMailHeaderGrid.Children
            .OfType<Button>()
            .FirstOrDefault(button =>
                button.IsVisible &&
                button.Tag is string targetColumn &&
                targetColumn != _draggedMailColumn &&
                button.Bounds.Contains(position));
        if (target?.Tag is not string targetKey || targetKey == _draggedMailColumn)
        {
            _mailColumnDropTarget = null;
            MailColumnDropIndicator.IsVisible = false;
            return;
        }

        _mailColumnDropTarget = targetKey;
        var sourceIndex = viewModel.MailTableColumns.ToList().IndexOf(_draggedMailColumn);
        var targetIndex = viewModel.MailTableColumns.ToList().IndexOf(targetKey);
        var indicatorOverlay = MailColumnDropIndicator.GetVisualParent() as Visual;
        var targetOrigin = indicatorOverlay is null
            ? null
            : target.TranslatePoint(new Point(0, 0), indicatorOverlay);
        if (targetOrigin is null)
        {
            MailColumnDropIndicator.IsVisible = false;
            return;
        }

        MailColumnDropIndicator.Height = Math.Max(24, target.Bounds.Height);
        MailColumnDropIndicator.RenderTransform = new TranslateTransform(
            targetOrigin.Value.X + (sourceIndex < targetIndex ? target.Bounds.Width - 1 : -1),
            targetOrigin.Value.Y);
        MailColumnDropIndicator.IsVisible = true;
    }

    private void MailHeader_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_mailHeaderWasDragged &&
            _draggedMailColumn is not null &&
            _mailColumnDropTarget is not null &&
            DataContext is MainViewModel reorderViewModel)
            _ = reorderViewModel.ReorderMailTableColumnAsync(
                _draggedMailColumn,
                _mailColumnDropTarget);
        else if (!_mailHeaderWasDragged &&
            sender is Button { Tag: string key } &&
            DataContext is MainViewModel viewModel)
            _ = viewModel.SortMailTableAsync(key);

        MailColumnDragGhost.IsVisible = false;
        MailColumnDropIndicator.IsVisible = false;
        _draggedMailColumn = null;
        _mailColumnDropTarget = null;
        _mailHeaderWasDragged = false;
    }

    private void MailColumns_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control || DataContext is not MainViewModel viewModel)
            return;
        var items = new List<object>();
        foreach (var pair in MailColumnLabels)
        {
            var key = pair.Key;
            var item = new MenuItem
            {
                Header = pair.Value.ToLowerInvariant() switch
                {
                    "read status" => "Read status",
                    _ => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(
                        pair.Value.ToLowerInvariant())
                },
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = viewModel.IsMailTableColumnVisible(key),
                StaysOpenOnClick = true
            };
            item.Click += async (_, _) =>
            {
                await viewModel.SetMailTableColumnVisibilityAsync(
                    key,
                    item.IsChecked == true);
                item.IsChecked = viewModel.IsMailTableColumnVisible(key);
            };
            items.Add(item);
        }
        items.Add(new Separator());
        var reset = new MenuItem { Header = "Reset columns" };
        reset.Click += async (_, _) => await viewModel.ResetMailTableColumnsAsync();
        items.Add(reset);
        new ContextMenu { ItemsSource = items }.Open(control);
    }

    private void AccountChevron_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: AccountMailboxViewModel mailbox } &&
            DataContext is MainViewModel viewModel)
        {
            _ = viewModel.ToggleMailboxAccountCommand.ExecuteAsync(mailbox);
            e.Handled = true;
        }
    }

    private void OnReorderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var source = e.Source as Visual ??
                     this.InputHitTest(e.GetPosition(this)) as Visual;
        if (source is null)
            return;
        var dataContexts = source.GetVisualAncestors()
            .Prepend(source)
            .OfType<Control>()
            .Select(control => control.DataContext)
            .Where(dataContext => dataContext is not null)
            .ToList();
        var folder = dataContexts.OfType<FolderSidebarEntry>()
            .FirstOrDefault(entry => entry.Folder is not null);
        if (folder?.Folder is { } draggedFolder)
        {
            _draggedFolderId = draggedFolder.Id;
            _draggedFolderAccountId = draggedFolder.AccountId;
            _draggedFolderIsProtected = draggedFolder.IsProtected;
            _draggedAccountId = null;
            ReorderDragGhostText.Text = draggedFolder.DisplayName;
        }
        else
        {
            var mailbox = dataContexts.OfType<AccountMailboxViewModel>().FirstOrDefault();
            if (mailbox is null)
                return;
            _draggedAccountId = mailbox.Account.Id;
            _draggedFolderId = null;
            _draggedFolderAccountId = null;
            _draggedFolderIsProtected = null;
            ReorderDragGhostText.Text = mailbox.Account.DisplayLabel;
        }
        _draggedNavigationVisual = source.GetVisualAncestors()
            .Prepend(source)
            .OfType<Control>()
            .FirstOrDefault(control =>
                control is Button or Grid &&
                control.DataContext is FolderSidebarEntry or AccountMailboxViewModel);
        _accountDragStart = e.GetPosition(WindowOverlayRoot);
        _accountWasDragged = false;
    }

    private void OnReorderPointerMoved(object? sender, PointerEventArgs e)
    {
        if ((_draggedAccountId is null && _draggedFolderId is null) ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var position = e.GetPosition(WindowOverlayRoot);
        if (Math.Abs(position.X - _accountDragStart.X) >= 4 ||
            Math.Abs(position.Y - _accountDragStart.Y) >= 4)
        {
            _accountWasDragged = true;
            if (_draggedNavigationVisual is not null)
                _draggedNavigationVisual.Opacity = 0.58;
            if (_draggedAccountId is not null &&
                DataContext is MainViewModel viewModel)
            {
                _accountCollapseStates = viewModel.Mailboxes.ToDictionary(
                    mailbox => mailbox,
                    mailbox => mailbox.IsCollapsed);
                foreach (var mailbox in viewModel.Mailboxes)
                {
                    mailbox.ForceFoldersHidden = true;
                    mailbox.IsCollapsed = true;
                }
            }
            ReorderDragGhost.IsVisible = true;
            e.Pointer.Capture(this);
        }
        if (_accountWasDragged)
        {
            ReorderDragGhost.RenderTransform =
                new TranslateTransform(position.X + 14, position.Y + 14);
            UpdateReorderDropTarget(position);
        }
    }

    private void UpdateReorderDropTarget(Point position)
    {
        Control? nextTarget;
        if (_draggedFolderAccountId is { } folderAccountId)
        {
            (nextTarget, _reorderDropAfter) =
                FindFolderInsertionTarget(position, folderAccountId);
        }
        else
        {
            nextTarget = FindNearestReorderTarget(
                position,
                control =>
                    control.Classes.Contains("account-item") &&
                    control.DataContext is AccountMailboxViewModel mailbox &&
                    mailbox.Account.Id != _draggedAccountId);
        }

        if (nextTarget is null)
        {
            _reorderDropTargetVisual = null;
            ReorderDropIndicator.IsVisible = false;
            return;
        }

        _reorderDropTargetVisual = nextTarget;
        var targetOrigin = nextTarget.TranslatePoint(
            new Point(0, 0),
            WindowOverlayRoot);
        if (targetOrigin is null)
        {
            ReorderDropIndicator.IsVisible = false;
            return;
        }
        if (_draggedFolderAccountId is null)
        {
            _reorderDropAfter =
                position.Y >= targetOrigin.Value.Y + nextTarget.Bounds.Height / 2;
        }
        ReorderDropIndicator.Width = nextTarget.Bounds.Width;
        ReorderDropIndicator.RenderTransform = new TranslateTransform(
            targetOrigin.Value.X,
            targetOrigin.Value.Y +
            (_reorderDropAfter ? nextTarget.Bounds.Height - 1 : -1));
        ReorderDropIndicator.IsVisible = true;
    }

    private (Control? Target, bool PlaceAfter) FindFolderInsertionTarget(
        Point pointer,
        long accountId)
    {
        var candidates = this.GetVisualDescendants()
            .OfType<Control>()
            .Where(control =>
                control.IsVisible &&
                control.Bounds.Height > 0 &&
                control.Classes.Contains("folder-entry") &&
                control.DataContext is FolderSidebarEntry
                {
                    Folder: { } candidateFolder
                } &&
                candidateFolder.AccountId == accountId &&
                candidateFolder.Id != _draggedFolderId &&
                _draggedFolderIsProtected is { } draggedFolderIsProtected &&
                candidateFolder.IsProtected == draggedFolderIsProtected)
            .Select(control => new
            {
                Control = control,
                Origin = control.TranslatePoint(
                    new Point(0, 0),
                    WindowOverlayRoot)
            })
            .Where(candidate => candidate.Origin is not null)
            .OrderBy(candidate => candidate.Origin!.Value.Y)
            .ToArray();
        if (candidates.Length == 0)
            return (null, false);

        // Each row center defines an insertion boundary. Above a center means
        // insert before that row; below every center means append after the
        // final folder in the dragged folder's section.
        foreach (var candidate in candidates)
        {
            var center =
                candidate.Origin!.Value.Y + candidate.Control.Bounds.Height / 2;
            if (pointer.Y < center)
                return (candidate.Control, false);
        }

        return (candidates[^1].Control, true);
    }

    private Control? FindNearestReorderTarget(
        Point pointer,
        Func<Control, bool> predicate)
    {
        return this.GetVisualDescendants()
            .OfType<Control>()
            .Where(control =>
                control.IsVisible &&
                control.Bounds.Height > 0 &&
                predicate(control))
            .Select(control => new
            {
                Control = control,
                Origin = control.TranslatePoint(
                    new Point(0, 0),
                    WindowOverlayRoot)
            })
            .Where(candidate => candidate.Origin is not null)
            .OrderBy(candidate => Math.Abs(
                pointer.Y -
                (candidate.Origin!.Value.Y + candidate.Control.Bounds.Height / 2)))
            .Select(candidate => candidate.Control)
            .FirstOrDefault();
    }

    private void OnReorderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggedAccountId is null && _draggedFolderId is null)
            return;

        // This handler is registered in the tunnelling phase. Releasing an
        // uncaptured pointer here cancels Avalonia's normal Button click
        // processing, so only touch capture after a real drag began.
        if (_accountWasDragged)
            e.Pointer.Capture(null);
        if (_draggedNavigationVisual is not null)
            _draggedNavigationVisual.Opacity = 1;
        if (_accountWasDragged && DataContext is MainViewModel viewModel)
        {
            if (_draggedFolderId is { } sourceFolderId &&
                _draggedFolderAccountId is { } sourceFolderAccountId &&
                _reorderDropTargetVisual?.DataContext is FolderSidebarEntry
                {
                    Folder: { } targetFolder
                })
            {
                _ = viewModel.ReorderFoldersAsync(
                    sourceFolderAccountId,
                    sourceFolderId,
                    targetFolder.Id,
                    _reorderDropAfter);
            }
            else if (_draggedAccountId is { } sourceAccountId &&
                     _reorderDropTargetVisual?.DataContext is AccountMailboxViewModel
                         targetAccount)
            {
                _ = viewModel.ReorderAccountsAsync(
                    sourceAccountId,
                    targetAccount.Account.Id,
                    _reorderDropAfter);
            }
        }
        _draggedAccountId = null;
        if (_accountCollapseStates is not null)
        {
            foreach (var (mailbox, wasCollapsed) in _accountCollapseStates)
            {
                mailbox.IsCollapsed = wasCollapsed;
                mailbox.ForceFoldersHidden = false;
            }
            _accountCollapseStates = null;
        }
        _draggedFolderId = null;
        _draggedFolderAccountId = null;
        _draggedFolderIsProtected = null;
        _draggedNavigationVisual = null;
        _reorderDropTargetVisual = null;
        _reorderDropAfter = false;
        ReorderDropIndicator.IsVisible = false;
        ReorderDragGhost.IsVisible = false;
        _accountWasDragged = false;
    }

    private void ApplyMailViewLayout(int viewIndex)
    {
        var sideList = viewIndex == 1;
        MailWorkspace.RowDefinitions.Clear();
        MailWorkspace.ColumnDefinitions.Clear();

        if (sideList)
        {
            MailWorkspace.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(
                new GridLength(_sideMailListExtent))
            {
                MinWidth = 320,
                MaxWidth = 650
            });
            MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(5)));
            MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)
            {
                MinWidth = 360
            });

            Grid.SetRow(MailListPane, 0);
            Grid.SetColumn(MailListPane, 0);
            Grid.SetRow(MailPaneSplitter, 0);
            Grid.SetColumn(MailPaneSplitter, 1);
            Grid.SetRow(MessagePane, 0);
            Grid.SetColumn(MessagePane, 2);
            MailPaneSplitter.ResizeDirection = GridResizeDirection.Columns;
            MailPaneSplitter.Classes.Remove("horizontal");
            MailPaneSplitter.Classes.Add("vertical");
        }
        else
        {
            MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            MailWorkspace.RowDefinitions.Add(new RowDefinition(
                new GridLength(_topMailListExtent))
            {
                MinHeight = 180,
                MaxHeight = 600
            });
            MailWorkspace.RowDefinitions.Add(new RowDefinition(new GridLength(5)));
            MailWorkspace.RowDefinitions.Add(new RowDefinition(GridLength.Star)
            {
                MinHeight = 260
            });

            Grid.SetRow(MailListPane, 0);
            Grid.SetColumn(MailListPane, 0);
            Grid.SetRow(MailPaneSplitter, 1);
            Grid.SetColumn(MailPaneSplitter, 0);
            Grid.SetRow(MessagePane, 2);
            Grid.SetColumn(MessagePane, 0);
            MailPaneSplitter.ResizeDirection = GridResizeDirection.Rows;
            MailPaneSplitter.Classes.Remove("vertical");
            MailPaneSplitter.Classes.Add("horizontal");
        }
        ApplyResponsiveMailLayout(viewIndex);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            ApplyMailViewLayout(viewModel.SettingsMailViewIndex);
    }

    private void MailWorkspace_SizeChanged(
        object? sender,
        SizeChangedEventArgs e) =>
        ScheduleResponsiveMailLayoutUpdate();

    private void MessagePane_SizeChanged(
        object? sender,
        SizeChangedEventArgs e) =>
        ScheduleResponsiveMailLayoutUpdate();

    private void MailPaneSplitter_DragCompleted(
        object? sender,
        VectorEventArgs e)
    {
        if (_isCompactMail ||
            DataContext is not MainViewModel viewModel)
            return;

        if (viewModel.SettingsMailViewIndex == 1 &&
            MailWorkspace.ColumnDefinitions.Count >= 3)
        {
            _sideMailListExtent = Math.Clamp(
                MailWorkspace.ColumnDefinitions[0].ActualWidth,
                320,
                650);
        }
        else if (viewModel.SettingsMailViewIndex != 1 &&
                 MailWorkspace.RowDefinitions.Count >= 3)
        {
            _topMailListExtent = Math.Clamp(
                MailWorkspace.RowDefinitions[0].ActualHeight,
                180,
                600);
        }
        ScheduleResponsiveMailLayoutUpdate();
    }

    private void ScheduleResponsiveMailLayoutUpdate()
    {
        if (_responsiveLayoutUpdatePending)
            return;
        _responsiveLayoutUpdatePending = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _responsiveLayoutUpdatePending = false;
                if (DataContext is MainViewModel viewModel)
                    ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
            },
            DispatcherPriority.Render);
    }

    private void ApplyResponsiveMailLayout(int viewIndex)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        if (!viewModel.SettingsSplitMailView)
        {
            _isCompactMail = true;
            if (viewModel.SelectedMessage is null)
                _showCompactMessage = false;

            MailWorkspace.RowDefinitions.Clear();
            MailWorkspace.ColumnDefinitions.Clear();
            MailWorkspace.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetRow(MailListPane, 0);
            Grid.SetColumn(MailListPane, 0);
            Grid.SetRow(MessagePane, 0);
            Grid.SetColumn(MessagePane, 0);
            Grid.SetRowSpan(MailListPane, 1);
            Grid.SetColumnSpan(MailListPane, 1);
            Grid.SetRowSpan(MessagePane, 1);
            Grid.SetColumnSpan(MessagePane, 1);

            MailListPane.IsVisible = !_showCompactMessage;
            MessagePane.IsVisible = _showCompactMessage;
            MailPaneSplitter.IsVisible = false;
            CompactMailBackButton.IsVisible = _showCompactMessage;
            ScheduleToolbarOverflowUpdate();
            return;
        }

        const double minimumMessagePaneExtent = 480;
        var sideList = viewIndex == 1;
        if (!_isCompactMail)
        {
            if (sideList &&
                MailWorkspace.ColumnDefinitions.Count >= 3 &&
                MailWorkspace.ColumnDefinitions[0].ActualWidth > 0)
            {
                _sideMailListExtent =
                    MailWorkspace.ColumnDefinitions[0].ActualWidth;
            }
            else if (!sideList &&
                     MailWorkspace.RowDefinitions.Count >= 3 &&
                     MailWorkspace.RowDefinitions[0].ActualHeight > 0)
            {
                _topMailListExtent =
                    MailWorkspace.RowDefinitions[0].ActualHeight;
            }
        }

        var availableMessagePaneExtent = sideList
            ? MailWorkspace.Bounds.Width - _sideMailListExtent - 5
            : MailWorkspace.Bounds.Height - _topMailListExtent - 5;
        var compact = availableMessagePaneExtent < minimumMessagePaneExtent;
        var wasCompact = _isCompactMail;
        _isCompactMail = compact;
        ScheduleToolbarOverflowUpdate();

        if (!compact)
        {
            if (wasCompact)
            {
                ApplyMailViewLayout(viewIndex);
                return;
            }
            _showCompactMessage = false;
            MailListPane.IsVisible = true;
            var hasSelectedMessage =
                DataContext is MainViewModel { SelectedMessage: not null };
            MessagePane.IsVisible = hasSelectedMessage;
            MailPaneSplitter.IsVisible = true;
            CompactMailBackButton.IsVisible = false;

            // Keep the configured split geometry stable even when the preview
            // has no selected message. Hiding preview content must not make the
            // list jump to full width/height.
            Grid.SetRowSpan(MailListPane, 1);
            Grid.SetColumnSpan(MailListPane, 1);
            Grid.SetRowSpan(MessagePane, 1);
            Grid.SetColumnSpan(MessagePane, 1);
            return;
        }

        if (DataContext is not MainViewModel { SelectedMessage: not null })
            _showCompactMessage = false;

        // When crossing into compact mode, preserve the message the user was
        // already reading instead of falling back to the list until it is
        // clicked a second time.
        if (!wasCompact && DataContext is MainViewModel { SelectedMessage: not null })
            _showCompactMessage = true;

        MailWorkspace.RowDefinitions.Clear();
        MailWorkspace.ColumnDefinitions.Clear();
        MailWorkspace.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        MailWorkspace.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        Grid.SetRow(MailListPane, 0);
        Grid.SetColumn(MailListPane, 0);
        Grid.SetRow(MessagePane, 0);
        Grid.SetColumn(MessagePane, 0);
        Grid.SetRowSpan(MailListPane, 1);
        Grid.SetColumnSpan(MailListPane, 1);
        Grid.SetRowSpan(MessagePane, 1);
        Grid.SetColumnSpan(MessagePane, 1);
        MailPaneSplitter.IsVisible = false;
        MailListPane.IsVisible = !_showCompactMessage;
        MessagePane.IsVisible = _showCompactMessage;
        CompactMailBackButton.IsVisible = _showCompactMessage;
    }

    private void ScheduleToolbarOverflowUpdate()
    {
        if (_toolbarUpdatePending)
            return;
        _toolbarUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _toolbarUpdatePending = false;
            UpdateToolbarOverflow();
        }, DispatcherPriority.Render);
    }

    private void UpdateToolbarOverflow()
    {
        if (MessageToolbarGrid.Bounds.Width <= 0)
            return;

        var primaryWidth = MeasureToolbarChildren(ToolbarPrimaryActions);
        var secondaryWidth = MeasureToolbarChildren(ToolbarSecondaryActions);
        var backWidth = CompactMailBackButton.IsVisible
            ? CompactMailBackButton.Bounds.Width + CompactMailBackButton.Margin.Left +
              CompactMailBackButton.Margin.Right
            : 0;
        var requiredWidth = backWidth + primaryWidth + secondaryWidth + 24;
        // Single-pane mode is intentionally represented by _isCompactMail,
        // even when the message owns the entire workspace. Toolbar overflow
        // must therefore be driven by its real width, not the pane mode.
        var showSecondary =
            MessageToolbarGrid.Bounds.Width >= requiredWidth;

        if (ToolbarSecondaryActions.IsVisible == showSecondary &&
            ToolbarMoreButton.IsVisible == !showSecondary)
            return;

        ToolbarSecondaryActions.IsVisible = showSecondary;
        ToolbarMoreButton.IsVisible = !showSecondary;
    }

    private static double MeasureToolbarChildren(StackPanel panel)
    {
        var children = panel.Children.OfType<Control>().ToList();
        var width = 0d;
        foreach (var child in children)
        {
            child.Measure(Size.Infinity);
            width += child.DesiredSize.Width + child.Margin.Left + child.Margin.Right;
        }
        if (children.Count > 1)
            width += panel.Spacing * (children.Count - 1);
        return width;
    }

    private void MessageList_Tapped(object? sender, TappedEventArgs e)
    {
        if (_mailSelectionBoxActive ||
            _mailBulkGestureActive ||
            MailMessageList.SelectedItems!.Count > 1)
            return;
        if (!_isCompactMail ||
            e.Source is not Visual source ||
            source.GetVisualAncestors()
                .Prepend(source)
                .OfType<ListBoxItem>()
                .FirstOrDefault() is not
                {
                    DataContext: Models.MailMessage clickedMessage
                } ||
            DataContext is not MainViewModel viewModel)
            return;

        viewModel.SelectedMessage = clickedMessage;
        var revision = ++_messageTapRevision;
        DispatcherTimer.RunOnce(() =>
        {
            if (revision != _messageTapRevision ||
                DataContext is not MainViewModel currentViewModel)
                return;
            _showCompactMessage = true;
            ApplyResponsiveMailLayout(currentViewModel.SettingsMailViewIndex);
            ScheduleNavigationCapture();
        }, TimeSpan.FromMilliseconds(220));
    }

    private void MessageList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        _messageTapRevision++;
        if (e.Source is not Visual source ||
            source.GetVisualAncestors()
                .Prepend(source)
                .OfType<ListBoxItem>()
                .FirstOrDefault() is not
                {
                    DataContext: Models.MailMessage message
                } ||
            Application.Current is not App app)
            return;

        if (DataContext is MainViewModel viewModel)
            viewModel.SelectedMessage = message;
        new MessageWindow(app.Services, message).Show(this);
        e.Handled = true;
    }

    private void MailMessageList_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (_syncingMailListSelection)
            return;

        var count = MailMessageList.SelectedItems?.Count ?? 0;
        var isBulkSelection = count > 1;
        BulkMessageActionsPane.IsVisible = isBulkSelection;
        if (isBulkSelection)
            UpdateBulkToolbarLayout();

        if (DataContext is not MainViewModel viewModel)
            return;

        if (isBulkSelection)
        {
            _clearingPreviewForBulkSelection = true;
            try
            {
                viewModel.SelectedMessage = null;
            }
            finally
            {
                _clearingPreviewForBulkSelection = false;
            }
            MessagePane.IsVisible = false;
            return;
        }

        var selected = MailMessageList.SelectedItems?
            .OfType<Models.MailMessage>()
            .SingleOrDefault();
        if (_mailSelectionBoxStart is not null ||
            _mailBulkGestureActive)
        {
            if (viewModel.SelectedMessage is not null)
            {
                _clearingPreviewForBulkSelection = true;
                try
                {
                    viewModel.SelectedMessage = null;
                }
                finally
                {
                    _clearingPreviewForBulkSelection = false;
                }
            }
            MessagePane.IsVisible = false;
            return;
        }

        viewModel.SelectedMessage = selected;
    }

    private void SyncMailListSelection(Models.MailMessage? message)
    {
        _syncingMailListSelection = true;
        try
        {
            MailMessageList.UnselectAll();
            if (message is null)
                return;
            var row = MailMessageList.ItemsSource?
                .OfType<Models.MailMessage>()
                .FirstOrDefault(item => item.Id == message.Id);
            if (row is not null)
                MailMessageList.SelectedItems!.Add(row);
        }
        finally
        {
            _syncingMailListSelection = false;
        }
    }

    private void BulkClearSelection_Click(
        object? sender,
        RoutedEventArgs e)
    {
        MailMessageList.UnselectAll();
        if (DataContext is MainViewModel viewModel)
            viewModel.SelectedMessage = null;
    }

    private async void BulkDelete_Click(
        object? sender,
        RoutedEventArgs e) =>
        await DeleteSelectedMessagesAsync();

    private async void BulkArchive_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages();
        if (messages.Count > 0)
            await viewModel.ArchiveMessagesAsync(messages);
    }

    private async void BulkMarkRead_Click(
        object? sender,
        RoutedEventArgs e) =>
        await SetBulkReadStateAsync(true);

    private async void BulkMarkUnread_Click(
        object? sender,
        RoutedEventArgs e) =>
        await SetBulkReadStateAsync(false);

    private void MailMessageListHost_SizeChanged(
        object? sender,
        SizeChangedEventArgs e) =>
        UpdateBulkToolbarLayout();

    private void UpdateBulkToolbarLayout()
    {
        var useOverflow = MailMessageListHost.Bounds.Width < 350;
        BulkArchiveButton.IsVisible = !useOverflow;
        BulkMarkReadButton.IsVisible = !useOverflow;
        BulkMarkUnreadButton.IsVisible = !useOverflow;
        BulkTagButton.IsVisible = !useOverflow;
        BulkMoreButton.IsVisible = useOverflow;
    }

    private void BulkMore_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages();
        if (messages.Count == 0)
            return;

        var archive = new MenuItem
        {
            Header = "Archive",
            Icon = new LucideIcon
            {
                Kind = LucideIconKind.Archive,
                Size = 15,
                StrokeWidth = 1.8
            }
        };
        archive.Click += async (_, _) =>
            await viewModel.ArchiveMessagesAsync(messages);

        var markRead = new MenuItem
        {
            Header = "Mark as read",
            Icon = new LucideIcon
            {
                Kind = LucideIconKind.MailOpen,
                Size = 15,
                StrokeWidth = 1.8
            }
        };
        markRead.Click += async (_, _) =>
            await viewModel.SetMessagesReadAsync(messages, true);

        var markUnread = new MenuItem
        {
            Header = "Mark as unread",
            Icon = new LucideIcon
            {
                Kind = LucideIconKind.Mail,
                Size = 15,
                StrokeWidth = 1.8
            }
        };
        markUnread.Click += async (_, _) =>
            await viewModel.SetMessagesReadAsync(messages, false);

        var tag = new MenuItem
        {
            Header = "Tag",
            Icon = new LucideIcon
            {
                Kind = LucideIconKind.Tag,
                Size = 15,
                StrokeWidth = 1.8
            },
            ItemsSource = CreateBulkTagMenuItems(viewModel, messages)
        };

        new ContextMenu
        {
            ItemsSource = new object[]
            {
                archive,
                markRead,
                markUnread,
                new Separator(),
                tag
            }
        }.Open(button);
    }

    private async Task SetBulkReadStateAsync(bool isRead)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages();
        if (messages.Count > 0)
            await viewModel.SetMessagesReadAsync(messages, isRead);
    }

    private void BulkMove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages();
        var accountIds = messages
            .Select(message => message.AccountId)
            .Distinct()
            .ToArray();
        if (messages.Count == 0 || accountIds.Length != 1)
            return;
        var accountId = accountIds[0];

        var currentFolderIds = messages
            .Select(message => message.FolderId)
            .ToHashSet();
        var folders = viewModel.Folders
            .Where(folder =>
                folder.AccountId == accountId &&
                !currentFolderIds.Contains(folder.Id))
            .ToArray();
        var items = new List<object>();
        AddDestinations(folders.Where(folder => folder.IsProtected));
        if (folders.Any(folder => folder.IsProtected) &&
            folders.Any(folder => !folder.IsProtected))
            items.Add(new Separator());
        AddDestinations(folders.Where(folder => !folder.IsProtected));
        if (items.Count == 0)
        {
            items.Add(new MenuItem
            {
                Header = "No other folders",
                IsEnabled = false
            });
        }
        new ContextMenu { ItemsSource = items }.Open(button);
        return;

        void AddDestinations(IEnumerable<Models.MailFolder> destinations)
        {
            foreach (var folder in destinations)
            {
                var item = new MenuItem
                {
                    Header = folder.DisplayName,
                    Icon = new LucideIcon
                    {
                        Kind = folder.IconKind,
                        Size = 14,
                        StrokeWidth = 1.8,
                        Foreground = Brush.Parse(folder.IconColor)
                    }
                };
                item.Click += async (_, _) =>
                    await viewModel.MoveMessagesToFolderAsync(
                        messages,
                        folder);
                items.Add(item);
            }
        }
    }

    private void BulkTag_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages();
        if (messages.Count == 0)
            return;

        new ContextMenu
        {
            ItemsSource = CreateBulkTagMenuItems(viewModel, messages)
        }.Open(button);
    }

    private static IReadOnlyList<object> CreateBulkTagMenuItems(
        MainViewModel viewModel,
        IReadOnlyList<Models.MailMessage> messages)
    {
        var definitions = new[]
        {
            ("important", "Important", "#EF5350"),
            ("work", "Work", "#4A91D3"),
            ("personal", "Personal", "#9B6BE8"),
            ("todo", "To Do", "#E6AD42"),
            ("later", "Later", "#45B88A")
        };
        var items = new List<object>();
        foreach (var (value, label, color) in definitions)
        {
            var item = new MenuItem
            {
                Header = label,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = messages.All(message =>
                    string.Equals(
                        message.Tag,
                        value,
                        StringComparison.OrdinalIgnoreCase)),
                Icon = new Avalonia.Controls.Shapes.Ellipse
                {
                    Width = 9,
                    Height = 9,
                    Fill = Brush.Parse(color)
                }
            };
            item.Click += async (_, _) =>
                await viewModel.SetMessagesTagAsync(messages, value);
            items.Add(item);
        }
        items.Add(new Separator());
        var clear = new MenuItem
        {
            Header = "Remove tag",
            Icon = new LucideIcon
            {
                Kind = LucideIconKind.X,
                Size = 14,
                StrokeWidth = 1.8
            }
        };
        clear.Click += async (_, _) =>
            await viewModel.SetMessagesTagAsync(messages, null);
        items.Add(clear);
        return items;
    }

    private async void MailMessageList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        if (e.Key == Key.A &&
            e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            MailMessageList.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape &&
            MailMessageList.SelectedItems!.Count > 1)
        {
            var active = viewModel.SelectedMessage;
            MailMessageList.UnselectAll();
            if (active is not null)
                MailMessageList.SelectedItems!.Add(active);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete &&
            MailMessageList.SelectedItems!.Count > 0)
        {
            e.Handled = true;
            await DeleteSelectedMessagesAsync();
        }
    }

    private void MailSelectionBox_PointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(MailMessageListHost).Properties.IsLeftButtonPressed ||
            e.Source is Visual source &&
            source.GetVisualAncestors()
                .Prepend(source)
                .Any(visual =>
                    visual is ListBoxItem ||
                    ReferenceEquals(visual, BulkMessageActionsPane)))
            return;

        _mailSelectionBoxStart = e.GetPosition(MailMessageListHost);
        _mailSelectionBoxActive = false;
        _mailSelectionBoxBase = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            ? MailMessageList.SelectedItems!
                .OfType<Models.MailMessage>()
                .ToHashSet()
            : [];
        if (_mailSelectionBoxBase.Count == 0)
            MailMessageList.UnselectAll();
        e.Pointer.Capture(MailMessageListHost);
        e.Handled = true;
    }

    private void MailSelectionBox_PointerMoved(
        object? sender,
        PointerEventArgs e)
    {
        if (_mailSelectionBoxStart is not { } start ||
            !e.GetCurrentPoint(MailMessageListHost).Properties.IsLeftButtonPressed)
            return;

        var current = e.GetPosition(MailMessageListHost);
        if (!_mailSelectionBoxActive &&
            Math.Abs(current.X - start.X) < 4 &&
            Math.Abs(current.Y - start.Y) < 4)
            return;

        _mailSelectionBoxActive = true;
        var selection = RectFromPoints(start, current);
        Canvas.SetLeft(MailSelectionRectangle, selection.X);
        Canvas.SetTop(MailSelectionRectangle, selection.Y);
        MailSelectionRectangle.Width = selection.Width;
        MailSelectionRectangle.Height = selection.Height;
        MailSelectionRectangle.IsVisible = true;

        var selected = new HashSet<Models.MailMessage>(_mailSelectionBoxBase);
        foreach (var container in MailMessageList
                     .GetVisualDescendants()
                     .OfType<ListBoxItem>())
        {
            if (container.DataContext is not Models.MailMessage message ||
                container.TranslatePoint(
                    new Point(0, 0),
                    MailMessageListHost) is not { } origin)
                continue;
            var itemBounds = new Rect(origin, container.Bounds.Size);
            if (RectanglesIntersect(selection, itemBounds))
                selected.Add(message);
        }

        MailMessageList.SelectedItems!.Clear();
        foreach (var message in selected)
            MailMessageList.SelectedItems!.Add(message);
        e.Handled = true;
    }

    private void MailSelectionBox_PointerReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        if (_mailSelectionBoxStart is null)
            return;

        e.Pointer.Capture(null);
        MailSelectionRectangle.IsVisible = false;
        if (_mailSelectionBoxActive &&
            DataContext is MainViewModel viewModel)
        {
            _clearingPreviewForBulkSelection = true;
            try
            {
                viewModel.SelectedMessage = null;
            }
            finally
            {
                _clearingPreviewForBulkSelection = false;
            }
            MessagePane.IsVisible = false;
        }
        _mailSelectionBoxStart = null;
        _mailSelectionBoxActive = false;
        _mailSelectionBoxBase.Clear();
        e.Handled = true;
    }

    private static Rect RectFromPoints(Point first, Point second) =>
        new(
            Math.Min(first.X, second.X),
            Math.Min(first.Y, second.Y),
            Math.Abs(second.X - first.X),
            Math.Abs(second.Y - first.Y));

    private static bool RectanglesIntersect(Rect first, Rect second) =>
        first.Left <= second.Right &&
        first.Right >= second.Left &&
        first.Top <= second.Bottom &&
        first.Bottom >= second.Top;

    private void CompactMailBack_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        _showCompactMessage = false;
        ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
        ScheduleNavigationCapture();
    }

    private void PreviousConversationMessage_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.SelectAdjacentConversationMessage(-1);
    }

    private void NextConversationMessage_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.SelectAdjacentConversationMessage(1);
    }

    private void ToolbarMore_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            button.ContextMenu?.Open(button);
    }

    private void ScheduleNavigationCapture()
    {
        if (_restoringNavigation ||
            DataContext is MainViewModel
            {
                IsNavigationTransitionActive: true
            })
            return;

        _navigationCaptureScheduled = true;
        var revision = ++_navigationCaptureRevision;
        DispatcherTimer.RunOnce(() =>
        {
            if (!_navigationCaptureScheduled ||
                revision != _navigationCaptureRevision)
                return;
            _navigationCaptureScheduled = false;
            CommitNavigationCapture();
        }, TimeSpan.FromMilliseconds(150));
    }

    private void CommitNavigationCapture()
    {
        if (_restoringNavigation || DataContext is not MainViewModel viewModel)
            return;

        var next = CaptureWindowState(viewModel);
        if (_currentNavigationState is { } current &&
            HasSameNavigationTarget(current, next))
        {
            // Scroll and pane visibility are mutable parts of the current
            // snapshot. Refresh them without creating a history destination.
            _currentNavigationState = next;
            return;
        }

        if (_currentNavigationState is { } previous)
            _backHistory.Push(previous);
        _currentNavigationState = next;
        _forwardHistory.Clear();
    }

    private void RefreshCurrentNavigationSnapshot(MainViewModel viewModel)
    {
        if (_restoringNavigation ||
            viewModel.IsNavigationTransitionActive)
            return;

        var next = CaptureWindowState(viewModel);
        if (_currentNavigationState is null ||
            HasSameNavigationTarget(_currentNavigationState, next))
        {
            // Presentation-only changes belong to the current destination.
            // They must not add a Back/Forward entry.
            _currentNavigationState = next;
        }
    }

    private void OnNavigationSnapshotPointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (_restoringNavigation || DataContext is not MainViewModel viewModel)
            return;

        var liveState = CaptureWindowState(viewModel);
        if (_currentNavigationState is null ||
            HasSameNavigationTarget(_currentNavigationState, liveState))
            _currentNavigationState = liveState;
    }

    private void OnNavigationPointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (updateKind == PointerUpdateKind.XButton1Pressed)
        {
            QueueHistoryNavigation(forward: false);
            e.Handled = true;
        }
        else if (updateKind == PointerUpdateKind.XButton2Pressed)
        {
            QueueHistoryNavigation(forward: true);
            e.Handled = true;
        }
    }

    private void QueueHistoryNavigation(bool forward) =>
        _ = NavigateHistoryAsync(
            forward ? _forwardHistory : _backHistory,
            forward ? _backHistory : _forwardHistory);

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        if (e.Key == Key.Escape && viewModel.IsSearchModalOpen)
        {
            viewModel.CloseSearchModalCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.F ||
            !e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            return;

        if (!viewModel.IsSearchModalOpen)
            viewModel.OpenSearchModalCommand.Execute(null);
        _searchOverlayWindow?.Activate();
        e.Handled = true;
    }

    private void MailSearch_Tapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.OpenSearchModalCommand.Execute(null);
        e.Handled = true;
    }

    private async Task NavigateHistoryAsync(
        Stack<WindowNavigationState> source,
        Stack<WindowNavigationState> destination)
    {
        await _historyNavigationGate.WaitAsync();
        try
        {
            // A mouse navigation can arrive before the deferred property-change
            // capture. Commit the current UI state before touching either stack.
            _navigationCaptureScheduled = false;
            _navigationCaptureRevision++;
            CommitNavigationCapture();
            if (source.Count == 0 ||
                DataContext is not MainViewModel viewModel)
                return;

            var current =
                _currentNavigationState ?? CaptureWindowState(viewModel);
            var target = source.Pop();
            destination.Push(current);
            _restoringNavigation = true;
            try
            {
                viewModel.CurrentSettingsPage = target.SettingsPage;
                await viewModel.RestoreSectionNavigationAsync(
                    target.Section,
                    target.MailAccountId,
                    target.FolderId,
                    target.MessageId,
                    target.ContactAccountId,
                    target.ContactId,
                    target.CalendarAccountId,
                    target.CalendarEventId,
                    target.CalendarDisplayDate,
                    target.CalendarViewModeIndex);

                _showCompactMessage =
                    !viewModel.SettingsSplitMailView &&
                    target.ShowMessagePane &&
                    viewModel.SelectedMessage is not null;
                ApplyResponsiveMailLayout(viewModel.SettingsMailViewIndex);
                await RestoreScrollOffsetsAsync(target);
                _currentNavigationState = CaptureWindowState(viewModel);
            }
            catch (Exception exception)
            {
                if (destination.Count > 0 &&
                    destination.Peek() == current)
                    destination.Pop();
                source.Push(target);
                Debug.WriteLine(
                    $"Could not restore navigation history: {exception}");
            }
            finally
            {
                _restoringNavigation = false;
            }
        }
        finally
        {
            _historyNavigationGate.Release();
        }
    }

    private WindowNavigationState CaptureWindowState(MainViewModel viewModel) =>
        new(
            viewModel.CurrentSection,
            viewModel.CurrentSettingsPage,
            viewModel.SelectedAccount?.Id,
            viewModel.SelectedFolder?.AccountId ==
            viewModel.SelectedAccount?.Id
                ? viewModel.SelectedFolder?.Id
                : null,
            viewModel.SelectedMessage?.FolderId == viewModel.SelectedFolder?.Id
                ? viewModel.SelectedMessage?.Id
                : null,
            viewModel.SelectedContactAccount?.Id,
            viewModel.SelectedContact?.AccountId ==
            viewModel.SelectedContactAccount?.Id
                ? viewModel.SelectedContact?.Id
                : null,
            viewModel.SelectedCalendarAccount?.Id,
            viewModel.SelectedCalendarEvent?.AccountId ==
            viewModel.SelectedCalendarAccount?.Id
                ? viewModel.SelectedCalendarEvent?.Id
                : null,
            viewModel.CalendarDisplayDate,
            viewModel.CalendarViewModeIndex,
            !viewModel.SettingsSplitMailView &&
            _showCompactMessage &&
            viewModel.SelectedMessage is not null,
            GetScrollOffset(MailMessageList),
            GetScrollOffset(ContactList),
            GetScrollOffset(CalendarEventList));

    private static bool HasSameNavigationTarget(
        WindowNavigationState left,
        WindowNavigationState right)
    {
        if (left.Section != right.Section)
            return false;

        return left.Section switch
        {
            "mail" =>
                left.MailAccountId == right.MailAccountId &&
                left.FolderId == right.FolderId &&
                left.MessageId == right.MessageId &&
                left.ShowMessagePane == right.ShowMessagePane,
            "contacts" =>
                left.ContactAccountId == right.ContactAccountId &&
                left.ContactId == right.ContactId,
            "calendar" =>
                left.CalendarAccountId == right.CalendarAccountId &&
                left.CalendarEventId == right.CalendarEventId &&
                left.CalendarDisplayDate == right.CalendarDisplayDate,
            "settings" => left.SettingsPage == right.SettingsPage,
            _ => true
        };
    }

    private static NavigationScrollOffset GetScrollOffset(Control list)
    {
        var offset = list.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault()?.Offset ?? default;
        return new NavigationScrollOffset(offset.X, offset.Y);
    }

    private async Task RestoreScrollOffsetsAsync(
        WindowNavigationState state)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SetScrollOffset(MailMessageList, state.MailListOffset);
            SetScrollOffset(ContactList, state.ContactListOffset);
            SetScrollOffset(CalendarEventList, state.CalendarListOffset);
        }, DispatcherPriority.Loaded);
    }

    private static void SetScrollOffset(
        Control list,
        NavigationScrollOffset offset)
    {
        var scrollViewer = list.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault();
        if (scrollViewer is not null)
            scrollViewer.Offset = new Vector(offset.X, offset.Y);
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (Application.Current is App { IsQuitting: false } app &&
            app.Services.Settings.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void OnWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty ||
            WindowState != WindowState.Minimized ||
            Application.Current is not App { IsQuitting: false } app ||
            !app.Services.Settings.Current.MinimizeToTray)
            return;

        // Wait until the native minimize transition has completed before
        // removing the window from the taskbar. Restore its logical state so
        // the tray activation path can show it without a visible transition.
        Dispatcher.UIThread.Post(() =>
        {
            Hide();
            WindowState = WindowState.Normal;
        }, DispatcherPriority.Background);
    }

    public void PrepareForLoadedServices(AppServices services)
    {
        OnboardingAccountView.Initialize(services.Accounts);
    }

    private void AddAccount_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        OnboardingIntro.IsVisible = false;
        OnboardingPreferences.IsVisible = false;
        OnboardingAccountPanel.IsVisible = true;
    }

    private async void SettingsAddAccount_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Application.Current is not App app || DataContext is not MainViewModel viewModel)
            return;

        var dialog = new AddAccountWindow(app.Services.Accounts);
        if (await dialog.ShowDialog<bool>(this) &&
            dialog.AddedAccountId is { } accountId)
            await viewModel.RefreshAndSyncAccountAsync(accountId);
    }

    private void OnOnboardingAccountCancelled(object? sender, EventArgs e)
    {
        OnboardingAccountPanel.IsVisible = false;
        OnboardingIntro.IsVisible = true;
        OnboardingPreferences.IsVisible = true;
    }

    private async void OnOnboardingAccountAdded(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            OnboardingAccountView.AddedAccountId is not { } accountId)
            return;

        await viewModel.RefreshAndSyncAccountAsync(accountId);
        await viewModel.CompleteOnboardingAsync();
    }

    public async Task PromptForAccountAsync()
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel ||
            viewModel.HasAccounts)
            return;

        if (_addAccountWindow is { IsVisible: true })
        {
            _addAccountWindow.Activate();
            return;
        }

        _addAccountWindow = new AddAccountWindow(app.Services.Accounts);
        try
        {
            if (await _addAccountWindow.ShowDialog<bool>(this) &&
                _addAccountWindow.AddedAccountId is { } accountId)
                await viewModel.RefreshAndSyncAccountAsync(accountId);
        }
        finally
        {
            _addAccountWindow = null;
        }
    }

    private async void Compose_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await ComposeFromTrayAsync();
    }

    private async void NewCalendarEvent_Click(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await OpenCalendarEventDialogAsync();
    }

    private async void CreateCalendarEventForDay_Click(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not MenuItem
            {
                CommandParameter: CalendarDayViewModel day
            })
            return;

        var start = ToLocalDateTimeOffset(day.Date.Date.AddHours(9));
        await OpenCalendarEventDialogAsync(start, start.AddHours(1));
    }

    private async Task OpenCalendarEventDialogAsync(
        DateTimeOffset? startsAt = null,
        DateTimeOffset? endsAt = null,
        Models.CalendarEvent? editingEvent = null)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        var account = viewModel.SelectedCalendarAccount ??
                      viewModel.CalendarAccounts.FirstOrDefault();
        if (account is null)
            return;
        if (viewModel.SelectedCalendarAccount is null)
            viewModel.SelectedCalendarAccount = account;

        var dialog = editingEvent is not null
            ? new CalendarEventWindow(
                viewModel.CalendarAccounts,
                account,
                editingEvent)
            : startsAt is { } start && endsAt is { } end
            ? new CalendarEventWindow(
                viewModel.CalendarAccounts,
                account,
                start,
                end)
            : new CalendarEventWindow(
                viewModel.CalendarAccounts,
                account);
        if (!await dialog.ShowDialog<bool>(this) ||
            dialog.EventRequest is not { } calendarEvent ||
            dialog.SelectedAccount is not { } eventAccount)
            return;

        try
        {
            viewModel.SelectedCalendarAccount = eventAccount;
            if (editingEvent is not null)
                await viewModel.UpdateCalendarEventAsync(editingEvent, calendarEvent);
            else
                await viewModel.CreateCalendarEventAsync(calendarEvent);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(
                editingEvent is null
                    ? "Could not create event"
                    : "Could not save event",
                exception.Message);
        }
    }

    private async void EditCalendarEvent_Click(object? sender, RoutedEventArgs e)
    {
        var calendarEvent = GetCalendarEvent(sender);
        if (calendarEvent is null ||
            DataContext is not MainViewModel viewModel)
            return;

        var account = viewModel.CalendarAccounts.FirstOrDefault(item =>
            item.Id == calendarEvent.AccountId);
        if (account is null)
            return;
        viewModel.SelectedCalendarAccount = account;
        viewModel.SelectedCalendarEvent = calendarEvent;
        await OpenCalendarEventDialogAsync(editingEvent: calendarEvent);
    }

    private async void DeleteCalendarEvent_Click(object? sender, RoutedEventArgs e)
    {
        var calendarEvent = GetCalendarEvent(sender);
        if (calendarEvent is null ||
            DataContext is not MainViewModel viewModel)
            return;

        var confirmation = new Window
        {
            Title = "Delete event",
            Width = 460,
            Height = 230,
            CanResize = false,
            CanMinimize = false,
            CanMaximize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        confirmation.Classes.Add("llama-window");
        var cancelButton = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 8),
            IsCancel = true
        };
        var deleteButton = new Button
        {
            Content = "Delete event",
            Padding = new Thickness(16, 8),
            Background = Brushes.Crimson,
            Foreground = Brushes.White,
            IsDefault = true
        };
        cancelButton.Click += (_, _) => confirmation.Close(false);
        deleteButton.Click += (_, _) => confirmation.Close(true);
        confirmation.Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children =
            {
                new TextBlock
                {
                    Text = $"Delete “{calendarEvent.Summary}”?",
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    [Grid.RowProperty] = 1,
                    Text = "This event will be permanently deleted from the calendar server.",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 14, 0, 0)
                },
                new StackPanel
                {
                    [Grid.RowProperty] = 2,
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, deleteButton }
                }
            }
        };
        if (!await confirmation.ShowDialog<bool>(this))
            return;

        try
        {
            var account = viewModel.CalendarAccounts.FirstOrDefault(item =>
                item.Id == calendarEvent.AccountId);
            if (account is not null)
                viewModel.SelectedCalendarAccount = account;
            await viewModel.DeleteCalendarEventAsync(calendarEvent);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync("Could not delete event", exception.Message);
        }
    }

    private static Models.CalendarEvent? GetCalendarEvent(object? sender) =>
        sender switch
        {
            MenuItem { CommandParameter: Models.CalendarEvent calendarEvent } =>
                calendarEvent,
            Control { DataContext: Models.CalendarEvent calendarEvent } =>
                calendarEvent,
            Control
            {
                DataContext: CalendarWeekEventViewModel weekEvent
            } => weekEvent.Event,
            _ => null
        };

    public async Task ComposeFromTrayAsync()
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel)
            return;

        var dialog = new ComposeWindow(
            app.Services.MailSend,
            viewModel.Accounts,
            viewModel.SelectedAccount);
        await dialog.ShowDialog<bool>(this);
    }

    public async Task SyncFromTrayAsync()
    {
        if (DataContext is MainViewModel viewModel && viewModel.HasAccounts)
            await viewModel.SyncCommand.ExecuteAsync(null);
    }

    public void ShowMailFromTray()
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.ShowMailCommand.Execute(null);
    }

    public async Task ShowContactsFromTrayAsync()
    {
        if (DataContext is MainViewModel viewModel)
            await viewModel.ShowContactsCommand.ExecuteAsync(null);
    }

    public async Task ShowCalendarFromTrayAsync()
    {
        if (DataContext is MainViewModel viewModel)
            await viewModel.ShowCalendarCommand.ExecuteAsync(null);
    }

    public void ShowSettingsFromTray() => OpenSettingsWindow();

    private async void Reply_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel ||
            viewModel.ActiveMessage is null)
            return;

        var message = viewModel.ActiveMessage;
        var replyAll = sender is Button { Tag: "reply-all" };
        var subject = message.SubjectDisplay.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
            ? message.SubjectDisplay
            : $"Re: {message.SubjectDisplay}";
        var recipients = new List<string>();
        if (!string.IsNullOrWhiteSpace(message.FromAddress))
            recipients.Add(message.FromAddress);
        if (replyAll && !string.IsNullOrWhiteSpace(message.ToAddress))
        {
            recipients.AddRange(message.ToAddress
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(address => !address.Equals(
                    viewModel.SelectedAccount?.Email,
                    StringComparison.OrdinalIgnoreCase)));
        }
        var body = await app.Services.MailSync.GetMessageBodyAsync(message.Id);
        var quotedBody = QuoteReplyBody(body.TextContent, message);
        var dialog = new ComposeWindow(
            app.Services.MailSend,
            viewModel.Accounts,
            viewModel.SelectedAccount,
            string.Join("; ", recipients.Distinct(StringComparer.OrdinalIgnoreCase)),
            subject,
            quotedBody,
            inReplyTo: message.InternetMessageId,
            references: BuildReplyReferences(message));
        await dialog.ShowDialog<bool>(this);
    }

    private async void Forward_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel ||
            viewModel.ActiveMessage is null)
            return;

        var message = viewModel.ActiveMessage;
        var subject = message.SubjectDisplay.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
            ? message.SubjectDisplay
            : $"Fwd: {message.SubjectDisplay}";
        var body = await app.Services.MailSync.GetMessageBodyAsync(message.Id);
        var forwardedBody =
            $"\n\n---------- Forwarded message ----------\n" +
            $"From: {message.SenderDisplay} <{message.FromAddress}>\n" +
            $"Date: {message.ReceivedDisplay}\n" +
            $"Subject: {message.SubjectDisplay}\n" +
            $"To: {message.ToAddress}\n\n" +
            (body.TextContent ?? "");
        var dialog = new ComposeWindow(
            app.Services.MailSend,
            viewModel.Accounts,
            viewModel.SelectedAccount,
            subject: subject,
            body: forwardedBody);
        await dialog.ShowDialog<bool>(this);
    }

    private static string QuoteReplyBody(string? body, Models.MailMessage message)
    {
        var quoted = string.Join(
            Environment.NewLine,
            (body ?? "").Replace("\r\n", "\n").Split('\n').Select(line => $"> {line}"));
        return $"\n\nOn {message.ReceivedDisplay}, {message.SenderDisplay} wrote:\n{quoted}";
    }

    private static IReadOnlyList<string> BuildReplyReferences(
        Models.MailMessage message)
    {
        var references = (message.References ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.Trim('<', '>'))
            .ToList();
        var ownId = message.InternetMessageId?.Trim().Trim('<', '>');
        if (!string.IsNullOrWhiteSpace(ownId) &&
            !references.Contains(ownId, StringComparer.OrdinalIgnoreCase))
            references.Add(ownId);
        return references;
    }

    private void MessageRow_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control
            {
                DataContext: Models.MailMessage message,
                ContextMenu: { } contextMenu
            } ||
            DataContext is not MainViewModel viewModel)
            return;

        PrepareMessageRowContext(message, contextMenu, viewModel);
    }

    private void PrepareMessageRowContext(
        Models.MailMessage message,
        ContextMenu contextMenu,
        MainViewModel viewModel)
    {
        viewModel.ContextMessage = message;

        var moveMenu = contextMenu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(item =>
                string.Equals(
                    item.Header?.ToString(),
                    "Move to folder",
                    StringComparison.Ordinal));
        if (moveMenu is null)
            return;

        var destinationFolders = viewModel.Folders
            .Where(folder =>
                folder.AccountId == message.AccountId &&
                folder.Id != message.FolderId)
            .ToList();
        var destinations = new List<object>();

        AddFolderDestinations(destinationFolders.Where(folder => folder.IsProtected));
        if (destinationFolders.Any(folder => folder.IsProtected) &&
            destinationFolders.Any(folder => !folder.IsProtected))
        {
            destinations.Add(new Separator());
        }
        AddFolderDestinations(destinationFolders.Where(folder => !folder.IsProtected));

        if (destinations.Count == 0)
        {
            destinations.Add(new MenuItem
            {
                Header = "No other folders",
                IsEnabled = false
            });
        }

        moveMenu.ItemsSource = destinations;
        return;

        void AddFolderDestinations(IEnumerable<Models.MailFolder> folders)
        {
            foreach (var folder in folders)
            {
                var item = new MenuItem
                {
                    Header = folder.DisplayName,
                    Icon = new LucideIcon
                    {
                        Kind = folder.IconKind,
                        Size = 14,
                        StrokeWidth = 1.8,
                        Foreground = Brush.Parse(folder.IconColor)
                    }
                };
                item.Click += async (_, _) =>
                    await MoveSelectedMessagesAsync(message, folder);
                item.Classes.Add("move-destination");
                destinations.Add(item);
            }
        }
    }

    private IReadOnlyList<Models.MailMessage> GetSelectedMessages(
        Models.MailMessage? fallback = null)
    {
        var selected = MailMessageList.SelectedItems!
            .OfType<Models.MailMessage>()
            .DistinctBy(message => message.Id)
            .ToList();
        if (selected.Count > 0 &&
            (fallback is null ||
             selected.Any(message => message.Id == fallback.Id)))
            return selected;
        return fallback is null ? [] : [fallback];
    }

    private async Task MoveSelectedMessagesAsync(
        Models.MailMessage contextMessage,
        Models.MailFolder destination)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        await viewModel.MoveMessagesToFolderAsync(
            GetSelectedMessages(contextMessage),
            destination);
    }

    private async void DeleteMessages_Click(
        object? sender,
        RoutedEventArgs e) =>
        await DeleteSelectedMessagesAsync();

    private async Task DeleteSelectedMessagesAsync()
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages(viewModel.ContextMessage);
        if (messages.Count > 0)
            await viewModel.DeleteMessagesAsync(messages);
    }

    private async void ArchiveMessages_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;
        var messages = GetSelectedMessages(viewModel.ContextMessage);
        if (messages.Count > 0)
            await viewModel.ArchiveMessagesAsync(messages);
    }

    private void MessageRowContextMenu_Closed(
        object? sender,
        RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.ContextMessage = null;
    }

    private void MessageRow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control
            {
                DataContext: Models.MailMessage message
            } row)
            return;

        var point = e.GetCurrentPoint(row);
        if (point.Properties.PointerUpdateKind ==
            PointerUpdateKind.RightButtonPressed)
        {
            if (row.ContextMenu is { } contextMenu &&
                DataContext is MainViewModel contextViewModel)
            {
                EnsureMessageContextSelection(message);
                PrepareMessageRowContext(
                    message,
                    contextMenu,
                    contextViewModel);
                contextMenu.Open(row);
            }
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed)
            return;

        _mailBulkGestureActive =
            e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _pendingMessageDrag = message;
        var selected = GetSelectedMessages(message);
        _pendingMessageDragSelection = selected.Any(item => item.Id == message.Id)
            ? selected
            : [message];
        _messageDragTrigger = e;
        _messageDragStart = e.GetPosition(this);
    }

    private void EnsureMessageContextSelection(Models.MailMessage message)
    {
        if (MailMessageList.SelectedItems!
            .OfType<Models.MailMessage>()
            .Any(selected => selected.Id == message.Id))
            return;

        MailMessageList.UnselectAll();
        MailMessageList.SelectedItems!.Add(message);
        if (DataContext is MainViewModel viewModel)
            viewModel.SelectedMessage = message;
    }

    private async void MessageRow_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_messageDragInProgress ||
            _pendingMessageDrag is null ||
            _messageDragTrigger is null ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _messageDragStart.X) < 5 &&
            Math.Abs(position.Y - _messageDragStart.Y) < 5)
            return;

        var message = _pendingMessageDrag;
        var messages = _pendingMessageDragSelection ?? [message];
        var trigger = _messageDragTrigger;
        _pendingMessageDrag = null;
        _pendingMessageDragSelection = null;
        _messageDragTrigger = null;
        _messageDragInProgress = true;
        if (messages.Count > 1)
        {
            MailMessageList.UnselectAll();
            foreach (var selectedMessage in messages)
                MailMessageList.SelectedItems!.Add(selectedMessage);
        }
        MessageDragGhostSubject.Text = messages.Count == 1
            ? message.SubjectDisplay
            : $"{messages.Count} messages";
        MessageDragGhostSender.Text = messages.Count == 1
            ? message.SenderDisplay
            : "Move selected messages";
        MessageDragGhost.RenderTransform = new TranslateTransform(
            position.X + 16,
            position.Y + 16);
        MessageDragGhost.IsVisible = true;
        HighlightAvailableMessageFolders(messages);
        try
        {
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(
                MessageBatchDragFormat,
                messages));
            transfer.Add(DataTransferItem.Create(MessageDragFormat, message));
            transfer.Add(DataTransferItem.CreateText(
                messages.Count == 1
                    ? message.SubjectDisplay
                    : $"{messages.Count} messages"));
            await DragDrop.DoDragDropAsync(
                trigger,
                transfer,
                DragDropEffects.Move);
        }
        finally
        {
            _messageDragInProgress = false;
            ClearMessageFolderDropHighlights();
            MessageDragGhost.IsVisible = false;
        }
    }

    private void MessageRow_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_messageDragInProgress)
            return;
        _pendingMessageDrag = null;
        _pendingMessageDragSelection = null;
        _messageDragTrigger = null;
        Dispatcher.UIThread.Post(
            () => _mailBulkGestureActive = false,
            DispatcherPriority.Input);
    }

    private void FolderMessage_DragEnter(object? sender, DragEventArgs e) =>
        UpdateFolderMessageDropTarget(sender, e);

    private void FolderMessage_DragOver(object? sender, DragEventArgs e) =>
        UpdateFolderMessageDropTarget(sender, e);

    private void FolderMessage_DragLeave(object? sender, DragEventArgs e)
    {
        if (sender is Control control)
            control.Classes.Remove("mail-drop-target");
    }

    private void WindowMessage_DragOver(object? sender, DragEventArgs e)
    {
        if (!TryGetDraggedMessages(e, out _))
            return;

        UpdateMessageDragGhost(e.GetPosition(this));
        e.DragEffects = DragDropEffects.None;
    }

    private async void FolderMessage_Drop(object? sender, DragEventArgs e)
    {
        if (sender is not Control
            {
                DataContext: FolderSidebarEntry { Folder: { } destination }
            } control ||
            DataContext is not MainViewModel viewModel ||
            !TryGetDraggedMessages(e, out var messages) ||
            messages.Any(message =>
                message.AccountId != destination.AccountId ||
                message.FolderId == destination.Id))
        {
            e.DragEffects = DragDropEffects.None;
            ClearMessageFolderDropHighlights();
            return;
        }

        control.Classes.Remove("mail-drop-target");
        e.DragEffects = DragDropEffects.Move;
        e.Handled = true;
        await viewModel.MoveMessagesToFolderAsync(messages, destination);
        ClearMessageFolderDropHighlights();
    }

    private void UpdateFolderMessageDropTarget(object? sender, DragEventArgs e)
    {
        UpdateMessageDragGhost(e.GetPosition(this));
        if (sender is not Control
            {
                DataContext: FolderSidebarEntry { Folder: { } destination }
            } control ||
            !TryGetDraggedMessages(e, out var messages) ||
            messages.Any(message =>
                message.AccountId != destination.AccountId ||
                message.FolderId == destination.Id))
        {
            if (sender is Control invalidControl)
                invalidControl.Classes.Remove("mail-drop-target");
            e.DragEffects = DragDropEffects.None;
            return;
        }

        ClearMessageFolderTargetHighlights(control);
        control.Classes.Add("mail-drop-target");
        e.DragEffects = DragDropEffects.Move;
        e.Handled = true;
    }

    private static bool TryGetDraggedMessages(
        DragEventArgs e,
        out IReadOnlyList<Models.MailMessage> messages)
    {
        messages =
            e.DataTransfer.TryGetValue(MessageBatchDragFormat) ??
            (e.DataTransfer.TryGetValue(MessageDragFormat) is { } message
                ? [message]
                : []);
        return messages.Count > 0;
    }

    private void ClearMessageFolderDropHighlights(Control? except = null)
    {
        foreach (var control in this.GetVisualDescendants()
                     .OfType<Control>()
                     .Where(control =>
                         !ReferenceEquals(control, except) &&
                         (control.Classes.Contains("mail-drop-target") ||
                          control.Classes.Contains("mail-drop-available"))))
        {
            control.Classes.Remove("mail-drop-target");
            control.Classes.Remove("mail-drop-available");
        }
    }

    private void ClearMessageFolderTargetHighlights(Control? except = null)
    {
        foreach (var control in this.GetVisualDescendants()
                     .OfType<Control>()
                     .Where(control =>
                         !ReferenceEquals(control, except) &&
                         control.Classes.Contains("mail-drop-target")))
            control.Classes.Remove("mail-drop-target");
    }

    private void HighlightAvailableMessageFolders(
        IReadOnlyCollection<Models.MailMessage> messages)
    {
        ClearMessageFolderDropHighlights();
        var accountIds = messages
            .Select(message => message.AccountId)
            .Distinct()
            .ToArray();
        if (accountIds.Length != 1)
            return;
        var accountId = accountIds[0];
        var sourceFolderIds = messages
            .Select(message => message.FolderId)
            .ToHashSet();
        foreach (var control in this.GetVisualDescendants()
                     .OfType<Control>()
                     .Where(control =>
                         control.Classes.Contains("folder-item") &&
                         control.DataContext is FolderSidebarEntry
                         {
                             Folder:
                             {
                                 AccountId: var folderAccountId,
                                 Id: var folderId
                             }
                         } &&
                         folderAccountId == accountId &&
                         !sourceFolderIds.Contains(folderId)))
            control.Classes.Add("mail-drop-available");
    }

    private void UpdateMessageDragGhost(Point position)
    {
        if (!MessageDragGhost.IsVisible)
            return;
        MessageDragGhost.RenderTransform = new TranslateTransform(
            position.X + 16,
            position.Y + 16);
    }

    private void AccountContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget.DataContext: AccountMailboxViewModel mailbox })
            mailbox.IsContextMenuOpen = true;
    }

    private void AccountContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget.DataContext: AccountMailboxViewModel mailbox })
            mailbox.IsContextMenuOpen = false;
    }

    private void FolderContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget.DataContext: FolderSidebarEntry folder })
            folder.IsContextMenuOpen = true;
    }

    private void FolderContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget.DataContext: FolderSidebarEntry folder })
            folder.IsContextMenuOpen = false;
    }

    private async void CreateFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AccountMailboxViewModel mailbox } ||
            DataContext is not MainViewModel viewModel ||
            Application.Current is not App app)
            return;

        var name = await PromptForFolderNameAsync(mailbox.Account.DisplayLabel);
        if (string.IsNullOrWhiteSpace(name))
            return;
        try
        {
            viewModel.StatusText = $"Creating {name.Trim()}…";
            await app.Services.MailSync.CreateFolderAsync(mailbox.Account.Id, name);
            await viewModel.RefreshAccountMailboxAsync(mailbox.Account.Id);
            viewModel.StatusText = $"Created folder {name.Trim()}";
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Could not create folder: {exception.Message}";
        }
    }

    private async void DeleteFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control
            {
                DataContext: FolderSidebarEntry { Folder: { } folder }
            } ||
            folder.IsProtected ||
            DataContext is not MainViewModel viewModel ||
            Application.Current is not App app)
        {
            return;
        }

        var confirmation = new Window
        {
            Title = "Delete folder",
            Width = 460,
            Height = 230,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        confirmation.Classes.Add("llama-window");
        var cancelButton = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 8),
            IsCancel = true
        };
        var deleteButton = new Button
        {
            Content = "Delete folder",
            Padding = new Thickness(16, 8),
            Background = Brushes.Crimson,
            Foreground = Brushes.White,
            IsDefault = true
        };
        cancelButton.Click += (_, _) => confirmation.Close(false);
        deleteButton.Click += (_, _) => confirmation.Close(true);
        confirmation.Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children =
            {
                new TextBlock
                {
                    Text = $"Delete “{folder.DisplayName}”?",
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    [Grid.RowProperty] = 1,
                    Text = "The folder and all messages inside it will be permanently deleted from the mail server.",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 12, 0, 0)
                },
                new StackPanel
                {
                    [Grid.RowProperty] = 2,
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, deleteButton }
                }
            }
        };

        if (!await confirmation.ShowDialog<bool>(this))
            return;

        try
        {
            viewModel.StatusText = $"Deleting {folder.DisplayName}…";
            await app.Services.MailSync.DeleteFolderAsync(folder);
            await viewModel.RefreshAccountMailboxAsync(folder.AccountId);
            viewModel.StatusText = $"Deleted {folder.DisplayName}";
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Could not delete folder: {exception.Message}";
            await ShowErrorAsync("Could not delete folder", exception.Message);
        }
    }

    private async Task<string?> PromptForFolderNameAsync(string accountName)
    {
        var input = new TextBox
        {
            Height = 40,
            PlaceholderText = "Folder name"
        };
        var cancel = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(15, 8),
            IsCancel = true
        };
        var create = new Button
        {
            Content = "Create folder",
            Padding = new Thickness(15, 8),
            IsDefault = true
        };
        create.Classes.Add("primary");

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, create }
        };
        var content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"Create a folder in {accountName}",
                    FontSize = 18,
                    FontWeight = FontWeight.SemiBold
                },
                input,
                actions
            }
        };
        var dialog = new Window
        {
            Title = "Create folder",
            Icon = Icon,
            Width = 440,
            Height = 190,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content
        };
        dialog.Classes.Add("llama-window");
        cancel.Click += (_, _) => dialog.Close(null);
        create.Click += (_, _) => dialog.Close(input.Text?.Trim());
        input.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;
            args.Handled = true;
            dialog.Close(input.Text?.Trim());
        };
        dialog.Opened += (_, _) => input.Focus();
        return await dialog.ShowDialog<string?>(this);
    }

    private void OpenMessage_Click(object? sender, RoutedEventArgs e) =>
        OpenSelectedMessage();

    private void ViewSource_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel { SelectedMessage: { } message })
            return;
        new MessageSourceWindow(app.Services, message).Show(this);
    }

    private void PrintMessage_Click(object? sender, RoutedEventArgs e) =>
        PrintSelectedMessage();

    private async void PrintSelectedMessage()
    {
        if (DataContext is not MainViewModel { ActiveMessage: { } message } viewModel)
            return;
        try
        {
            if (!HtmlMessageView.TryShowStyledPrintUi())
                NativeMailPrintService.Print(
                    this,
                    message,
                    viewModel.MessageBodyText);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync("Could not print email", exception.Message);
        }
    }

    private void Sender_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            DataContext is not MainViewModel { ActiveMessage: { } message } viewModel ||
            string.IsNullOrWhiteSpace(message.FromAddress))
            return;

        var compose = new MenuItem { Header = $"Write to {message.FromAddress}" };
        compose.Click += async (_, _) =>
        {
            if (Application.Current is not App app)
                return;
            var dialog = new ComposeWindow(
                app.Services.MailSend,
                viewModel.Accounts,
                viewModel.SelectedAccount,
                message.FromAddress);
            await dialog.ShowDialog<bool>(this);
        };

        var copy = new MenuItem { Header = "Copy email address" };
        copy.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
                await clipboard.SetTextAsync(message.FromAddress);
        };

        var addContact = new MenuItem { Header = "Add sender to contacts" };
        addContact.Click += async (_, _) =>
        {
            try
            {
                await viewModel.AddLocalContactAsync(
                    message.FromName ?? message.SenderDisplay,
                    message.FromAddress,
                    null,
                    null);
                viewModel.StatusText = $"{message.FromAddress} added to contacts";
            }
            catch (Exception exception)
            {
                viewModel.StatusText = $"Could not add contact: {exception.Message}";
            }
        };

        new ContextMenu
        {
            ItemsSource = new object[] { compose, copy, new Separator(), addContact }
        }.Open(button);
    }

    private void OpenSelectedMessage()
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel)
            return;
        var message = viewModel.ContextMessage ?? viewModel.ActiveMessage;
        if (message is null)
            return;
        new MessageWindow(app.Services, message).Show(this);
    }

    private async Task OpenAttachmentAsync(Models.MessageAttachment attachment)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel { ActiveMessage: { } message } viewModel)
            return;
        try
        {
            viewModel.StatusText = $"Opening {attachment.FileNameDisplay}…";
            await AttachmentActions.OpenAsync(app.Services, message, attachment);
            viewModel.StatusText = $"Opened {attachment.FileNameDisplay}";
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Could not open attachment: {exception.Message}";
            await ShowErrorAsync("Could not open attachment", exception.Message);
        }
    }

    private async Task SaveAttachmentAsync(Models.MessageAttachment attachment)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel { ActiveMessage: { } message } viewModel)
            return;
        try
        {
            await AttachmentActions.SaveAsAsync(this, app.Services, message, attachment);
            viewModel.StatusText = $"Saved {attachment.FileNameDisplay}";
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Could not save attachment: {exception.Message}";
            await ShowErrorAsync("Could not save attachment", exception.Message);
        }
    }

    private async void NewContact_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            (viewModel.SelectedContactAccount ?? viewModel.SelectedAccount) is null)
            return;

        var dialog = new NewContactWindow();
        var added = await dialog.ShowDialog<bool>(this);
        if (!added)
            return;

        try
        {
            await viewModel.AddContactAsync(
                dialog.FullName,
                dialog.Emails,
                dialog.Phones,
                dialog.Organization,
                dialog.ContactTitle,
                dialog.Note,
                dialog.Addresses,
                dialog.Websites);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync("Could not add contact", exception.Message);
        }
    }

    private async void EditContact_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Models.Contact contact } ||
            DataContext is not MainViewModel viewModel)
            return;

        var dialog = new NewContactWindow(contact);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        try
        {
            await viewModel.UpdateContactAsync(
                contact,
                dialog.FullName,
                dialog.Emails,
                dialog.Phones,
                dialog.Organization,
                dialog.ContactTitle,
                dialog.Note,
                dialog.Addresses,
                dialog.Websites);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync("Could not update contact", exception.Message);
        }
    }

    private async void DeleteContact_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Models.Contact contact } ||
            DataContext is not MainViewModel viewModel)
            return;

        var confirmation = new Window
        {
            Title = "Delete contact",
            Width = 430,
            Height = 220,
            CanResize = false,
            CanMinimize = false,
            CanMaximize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        confirmation.Classes.Add("llama-window");
        var cancel = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 8),
            IsCancel = true
        };
        var delete = new Button
        {
            Content = "Delete contact",
            Padding = new Thickness(16, 8),
            Foreground = Brushes.White,
            Background = Brushes.Crimson,
            IsDefault = true
        };
        cancel.Click += (_, _) => confirmation.Close(false);
        delete.Click += (_, _) => confirmation.Close(true);
        confirmation.Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children =
            {
                new TextBlock
                {
                    Text = $"Delete {contact.DisplayName}?",
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    [Grid.RowProperty] = 1,
                    Text = contact.Source.Equals("carddav", StringComparison.OrdinalIgnoreCase)
                        ? "This contact will be deleted from the CardDAV server."
                        : "This local contact will be permanently deleted.",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 12, 0, 0)
                },
                new StackPanel
                {
                    [Grid.RowProperty] = 2,
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, delete }
                }
            }
        };

        if (!await confirmation.ShowDialog<bool>(this))
            return;

        try
        {
            await viewModel.DeleteContactAsync(contact);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync("Could not delete contact", exception.Message);
        }
    }

    private async void EditFolder_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            sender is not Control { DataContext: FolderSidebarEntry { Folder: { } folder } })
            return;

        var dialog = new FolderEditWindow(folder);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        await viewModel.UpdateFolderSettingsAsync(
            folder,
            dialog.CustomName,
            dialog.FolderType,
            dialog.FolderColor);
    }

    private async void DeleteAccount_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel { SelectedAccount: { } account } viewModel)
            return;

        var confirmation = new Window
        {
            Title = "Delete account",
            Width = 430,
            Height = 230,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Delete account?", FontSize = 20, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                    new TextBlock
                    {
                        Text = $"This removes {account.Email} and all locally synchronized data.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                }
            }
        };
        confirmation.Classes.Add("llama-window");
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };
        var cancel = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 8),
            IsCancel = true
        };
        var delete = new Button
        {
            Content = "Delete account",
            Padding = new Thickness(16, 8),
            Foreground = Avalonia.Media.Brushes.White,
            Background = Avalonia.Media.Brushes.Crimson,
            IsDefault = true
        };
        cancel.Click += (_, _) => confirmation.Close(false);
        delete.Click += (_, _) => confirmation.Close(true);
        buttons.Children.Add(cancel);
        buttons.Children.Add(delete);
        ((StackPanel)confirmation.Content).Children.Add(buttons);

        if (await confirmation.ShowDialog<bool>(this))
        {
            await viewModel.DeleteSelectedAccountAsync();
            if (viewModel.HasNoAccounts)
                await PromptForAccountAsync();
        }
    }

    private static void OpenExternal(string target)
    {
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private void OpenPrivacy_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        OpenExternal("https://github.com/Wuild/LlamaMail/blob/main/PRIVACY.md");

    private void OpenTerms_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        OpenExternal("https://github.com/Wuild/LlamaMail/blob/main/TERMS.md");

    private void OpenAppData_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LlamaMail");
        Directory.CreateDirectory(path);
        OpenExternal(path);
    }

    private void OpenDebugLogs_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel { SettingsDeveloperMode: true })
            return;
        if (_debugLogWindow is { IsVisible: true })
        {
            _debugLogWindow.Activate();
            return;
        }
        _debugLogWindow = new DebugLogWindow(app.Services.Logs);
        _debugLogWindow.Closed += (_, _) => _debugLogWindow = null;
        _debugLogWindow.Show(this);
    }

    private void OpenHelp_Click(object? sender, RoutedEventArgs e)
    {
        if (_helpWindow is { IsVisible: true })
        {
            _helpWindow.Activate();
            return;
        }

        _helpWindow = new HelpWindow();
        _helpWindow.Closed += (_, _) => _helpWindow = null;
        _helpWindow.Show(this);
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Thickness(24),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        };
        dialog.Classes.Add("llama-window");
        await dialog.ShowDialog(this);
    }
}
