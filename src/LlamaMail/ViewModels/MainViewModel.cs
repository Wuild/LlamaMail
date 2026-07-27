using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LlamaMail.Models;
using LlamaMail.Services;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using Lucide.Avalonia;
using System.Diagnostics;
using System.Globalization;
using LlamaMail.Infrastructure;

namespace LlamaMail.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private static readonly CultureInfo SystemCulture =
        CultureInfo.CurrentCulture;
    private static readonly CultureInfo SystemUiCulture =
        CultureInfo.CurrentUICulture;
    private static readonly string[] DefaultMailTableColumns = ["subject", "from", "date"];
    private static readonly HashSet<string> ValidMailTableColumns =
        ["subject", "from", "recipient", "date", "read_status", "flagged", "tag", "account", "location", "size"];
    private readonly AppServices? _services;
    private List<string> _mailTableColumns = [.. DefaultMailTableColumns];
    private string _mailTableSortColumn = "date";
    private bool _mailTableSortDescending = true;
    private bool _isLoadingSettings;
    private bool _isLoadingAccountEditor;
    private int _settingsSaveRevision;
    private int _accountSaveRevision;
    private int _lastReportedUnreadCount = -1;
    private bool _suppressFolderMessageReload;
    private bool _suppressAccountContentReload;
    private bool _suppressContactContentReload;
    private bool _suppressCalendarContentReload;
    private CancellationTokenSource? _messageBodyLoadCancellation;
    private HashSet<long> _collapsedAccountIds = [];
    private List<long> _accountOrder = [];
    private Dictionary<long, List<long>> _folderOrder = [];
    private long _nextOptimisticEntityId;

    public MainViewModel()
    {
        StatusText = "Add an account to begin";
    }

    public MainViewModel(AppServices services)
    {
        _services = services;
        services.MailSync.ProgressChanged += OnSyncProgressChanged;
        services.MailSync.MutationCompleted += OnMailMutationCompleted;
        services.MailMonitor.AccountSynchronized += OnBackgroundMailSynchronized;
        services.MailSend.LocalDraftChanged += OnLocalDraftChanged;
        services.DavMonitor.ContactSynchronized += OnBackgroundContactSynchronized;
        services.DavMonitor.CalendarSynchronized += OnBackgroundCalendarSynchronized;
        services.DavMonitor.SynchronizationFailed += OnBackgroundDavFailed;
        RecordStatusMessage(StatusText);
    }

    public ObservableCollection<MailAccount> Accounts { get; } = [];
    public ObservableCollection<AccountSettingsNavItem> AccountSettingsItems { get; } = [];
    public ObservableCollection<MailAccount> ContactAccounts { get; } = [];
    public ObservableCollection<MailAccount> CalendarAccounts { get; } = [];
    public ObservableCollection<AccountMailboxViewModel> Mailboxes { get; } = [];
    public ObservableCollection<MailFolder> Folders { get; } = [];
    public ObservableCollection<MailMessage> Messages { get; } = [];
    public ObservableCollection<MailMessage> ConversationMessages { get; } = [];
    public ObservableCollection<MessageAttachment> MessageAttachments { get; } = [];
    public ObservableCollection<Contact> Contacts { get; } = [];
    public ObservableCollection<ContactAddressBook> ContactAddressBooks { get; } = [];
    public ObservableCollection<CalendarEvent> CalendarEvents { get; } = [];
    public ObservableCollection<CalendarDayViewModel> CalendarDays { get; } = [];
    public ObservableCollection<CalendarWeekDayViewModel> CalendarWeekDays { get; } = [];
    public IReadOnlyList<string> CalendarHourLabels { get; } =
        Enumerable.Range(0, 24)
            .Select(hour => LocalDateTimeFormatter.ShortTime(
                DateTime.Today.AddHours(hour)))
            .ToArray();
    public ObservableCollection<MailMessage> SearchResults { get; } = [];
    public ObservableCollection<MailFolder> SearchFolders { get; } = [];
    public ObservableCollection<string> RemoteContentAllowlist { get; } = [];
    public ObservableCollection<StatusHistoryItem> StatusHistory { get; } = [];
    public event EventHandler? SettingsWindowRequested;
    public event Action<MailMessage?>? NotificationMessageRequested;

    private void RaiseNotificationMessageRequested(MailMessage? message) =>
        NotificationMessageRequested?.Invoke(message);
    public event Action<LocalDraft>? LocalDraftRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMailSection))]
    [NotifyPropertyChangedFor(nameof(IsContactsSection))]
    [NotifyPropertyChangedFor(nameof(IsCalendarSection))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSection))]
    private string _currentSection = "mail";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsApplicationSettings))]
    [NotifyPropertyChangedFor(nameof(IsAppearanceSettings))]
    [NotifyPropertyChangedFor(nameof(IsWhitelistSettings))]
    [NotifyPropertyChangedFor(nameof(IsLegalSettings))]
    [NotifyPropertyChangedFor(nameof(IsDeveloperSettings))]
    [NotifyPropertyChangedFor(nameof(IsAccountSettings))]
    private string _currentSettingsPage = "application";

    [ObservableProperty] private string _settingsTheme = "dark";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLightTheme))]
    [NotifyPropertyChangedFor(nameof(IsDarkTheme))]
    [NotifyPropertyChangedFor(nameof(IsSystemTheme))]
    private int _settingsThemeIndex = 1;
    [ObservableProperty] private string _settingsLanguage = "system";
    [ObservableProperty] private int _settingsLanguageIndex;
    [ObservableProperty] private string _settingsMailView = "top-table";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTopMailView))]
    [NotifyPropertyChangedFor(nameof(IsSideMailView))]
    private int _settingsMailViewIndex;
    [ObservableProperty] private bool _settingsSplitMailView = true;
    [ObservableProperty] private bool _settingsMinimizeToTray = true;
    [ObservableProperty] private bool _settingsStartOnLogin;
    [ObservableProperty] private bool _settingsAutoUpdateEnabled = true;
    [ObservableProperty] private bool _settingsShowUnreadInTitleBar = true;
    [ObservableProperty] private bool _settingsSpellcheckEnabled = true;
    [ObservableProperty] private bool _settingsPlayNotificationSound = true;
    [ObservableProperty] private bool _settingsBlockRemoteContent = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOnboarding))]
    [NotifyPropertyChangedFor(nameof(ShowApplicationShell))]
    private bool _onboardingCompleted;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreDeveloperToolsVisible))]
    private bool _settingsDeveloperMode;
    [ObservableProperty] private string _settingsStatus = "";
    [ObservableProperty] private string _allowlistEntry = "";
    [ObservableProperty] private string _accountDisplayName = "";
    [ObservableProperty] private string _accountIncomingHost = "";
    [ObservableProperty] private string _accountIncomingPort = "";
    [ObservableProperty] private string _accountSmtpHost = "";
    [ObservableProperty] private string _accountSmtpPort = "";
    [ObservableProperty] private string _accountCardDavUrl = "";
    [ObservableProperty] private string _accountCalDavUrl = "";
    [ObservableProperty] private bool _accountSyncEmail;
    [ObservableProperty] private bool _accountSyncContacts;
    [ObservableProperty] private bool _accountSyncCalendar;
    [ObservableProperty] private string _accountSyncIntervalMinutes = "15";
    [ObservableProperty] private string _accountSyncLookbackMonths = "3";
    [ObservableProperty] private string _accountReplyTo = "";
    [ObservableProperty] private string _accountOrganization = "";
    [ObservableProperty] private string _accountSignatureText = "";
    [ObservableProperty] private bool _accountSignatureIsHtml;
    [ObservableProperty] private bool _accountAttachVCard;
    [ObservableProperty] private bool _isContactSyncing;
    [ObservableProperty] private bool _isCalendarSyncing;
    private readonly HashSet<long> _contactSyncingAccountIds = [];
    private readonly HashSet<long> _calendarSyncingAccountIds = [];
    [ObservableProperty] private string _windowTitle = "LlamaMail";

    [ObservableProperty]
    private MailAccount? _selectedAccount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedContactAccount))]
    private MailAccount? _selectedContactAccount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedCalendarAccount))]
    private MailAccount? _selectedCalendarAccount;

    [ObservableProperty]
    private Contact? _selectedContact;

    [ObservableProperty]
    private ContactAddressBook? _selectedContactAddressBook;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedCalendarEvent))]
    private CalendarEvent? _selectedCalendarEvent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalendarMonthView))]
    [NotifyPropertyChangedFor(nameof(IsCalendarListView))]
    private int _calendarViewModeIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalendarPeriodLabel))]
    private DateTime _calendarDisplayDate = DateTime.Today;

    [ObservableProperty]
    private MailFolder? _selectedFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveMessage))]
    private MailMessage? _selectedMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveMessage))]
    private MailMessage? _selectedConversationMessage;

    public MailMessage? ContextMessage { get; set; }
    private MailMessage? ActionMessage => ContextMessage ?? ActiveMessage;

    [ObservableProperty]
    private string _messageBodyText = "";

    [ObservableProperty]
    private bool _isMessageBodyLoading;

    [ObservableProperty]
    private bool _isNavigationTransitionActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHtmlMessage))]
    private string? _messageBodyHtml;

    [ObservableProperty]
    private bool _hasBlockedRemoteImages;

    [ObservableProperty]
    private bool _allowRemoteImages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MessageDetailsButtonText))]
    private bool _showMessageDetails;

    [ObservableProperty]
    private string _statusText = "Ready";

    public bool HasStatusHistory => StatusHistory.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _searchText = "";
    [ObservableProperty]
    private string _contactSearchText = "";

    [ObservableProperty]
    private bool _isMailFolderEmpty;
    [ObservableProperty] private bool _isContactLoading;
    [ObservableProperty] private string _contactError = "";
    [ObservableProperty] private bool _isSearchModalOpen;
    [ObservableProperty] private bool _isAdvancedSearchOpen;
    [ObservableProperty] private bool _isSearchLoading;
    [ObservableProperty] private string _searchModalQuery = "";
    [ObservableProperty] private string _searchFrom = "";
    [ObservableProperty] private string _searchTo = "";
    [ObservableProperty] private string _searchSubject = "";
    [ObservableProperty] private string _searchMinimumSizeKb = "";
    [ObservableProperty] private string _searchMaximumSizeKb = "";
    [ObservableProperty] private int _searchReadFilterIndex;
    [ObservableProperty] private int _searchStarFilterIndex;
    [ObservableProperty] private int _searchDateRangeIndex;
    [ObservableProperty] private MailAccount? _searchAccount;
    [ObservableProperty] private MailFolder? _searchFolder;
    [ObservableProperty] private string _searchStatus = "Type something to search your synchronized mail.";

    public bool IsMailSection => CurrentSection == "mail";
    public bool IsContactsSection => CurrentSection == "contacts";
    public bool IsCalendarSection => CurrentSection == "calendar";
    public bool IsSettingsSection => CurrentSection == "settings";
    public bool IsApplicationSettings => CurrentSettingsPage == "application";
    public bool IsAppearanceSettings => CurrentSettingsPage == "appearance";
    public bool IsWhitelistSettings => CurrentSettingsPage == "whitelist";
    public bool IsLegalSettings => CurrentSettingsPage == "legal";
    public bool IsDeveloperSettings => CurrentSettingsPage == "developer";
    public bool AreDeveloperToolsVisible => SettingsDeveloperMode;
    public bool IsAccountSettings => CurrentSettingsPage == "account";
    public bool IsLightTheme => SettingsThemeIndex == 0;
    public bool IsDarkTheme => SettingsThemeIndex == 1;
    public bool IsSystemTheme => SettingsThemeIndex == 2;
    public bool IsTopMailView => SettingsMailViewIndex == 0;
    public bool IsSideMailView => SettingsMailViewIndex == 1;
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasNoAccounts => !HasAccounts;
    public bool ShowOnboarding => HasNoAccounts && !OnboardingCompleted;
    public bool ShowApplicationShell => HasAccounts || OnboardingCompleted;
    public bool HasCalendarEvents => CalendarEvents.Count > 0;
    public bool HasNoCalendarEvents => !HasCalendarEvents;
    public bool HasContacts => Contacts.Count > 0;
    public bool HasNoContacts => !HasContacts;
    public bool HasContactError => !string.IsNullOrWhiteSpace(ContactError);
    public bool HasSelectedContactAccount => SelectedContactAccount is not null;
    public bool HasSelectedCalendarAccount => SelectedCalendarAccount is not null;
    public bool IsCalendarMonthView => CalendarViewModeIndex == 0;
    public bool IsCalendarListView => CalendarViewModeIndex == 1;
    public bool HasSelectedCalendarEvent => SelectedCalendarEvent is not null;
    public string CalendarPeriodLabel
    {
        get
        {
            if (IsCalendarMonthView)
                return LocalDateTimeFormatter.MonthAndYear(
                    CalendarDisplayDate);
            var start = StartOfWeek(CalendarDisplayDate);
            var end = start.AddDays(6);
            return LocalDateTimeFormatter.DateRange(start, end);
        }
    }
    public bool HasHtmlMessage => !string.IsNullOrWhiteSpace(MessageBodyHtml);
    public bool HasConversation => ConversationMessages.Count > 1;
    public MailMessage? ActiveMessage => SelectedConversationMessage ?? SelectedMessage;
    public bool CanSelectPreviousConversationMessage =>
        SelectedConversationMessage is not null &&
        ConversationMessages.IndexOf(SelectedConversationMessage) > 0;
    public bool CanSelectNextConversationMessage =>
        SelectedConversationMessage is not null &&
        ConversationMessages.IndexOf(SelectedConversationMessage) is var index &&
        index >= 0 &&
        index < ConversationMessages.Count - 1;
    public string ConversationPositionDisplay
    {
        get
        {
            var index = SelectedConversationMessage is null
                ? -1
                : ConversationMessages.IndexOf(SelectedConversationMessage);
            return index < 0
                ? $"{ConversationMessages.Count} messages"
                : $"{index + 1} of {ConversationMessages.Count}";
        }
    }
    public bool HasMessageAttachments => MessageAttachments.Count > 0;
    public int TotalUnreadCount =>
        Mailboxes.Sum(mailbox => mailbox.UnreadCount);
    public string MessageDetailsButtonText => ShowMessageDetails
        ? "Hide message details"
        : "Show message details";
    public IReadOnlyList<string> MailTableColumns => _mailTableColumns;
    public string MailTableSortColumn => _mailTableSortColumn;
    public bool MailTableSortDescending => _mailTableSortDescending;
    public bool IsAutomaticallySelectingMessage { get; private set; }

    public async Task InitializeAsync()
    {
        if (_services is null)
            return;

        await LoadSettingsAsync();
        _suppressAccountContentReload = true;
        try
        {
            await RefreshAccountsAsync();
        }
        finally
        {
            _suppressAccountContentReload = false;
        }

        // Startup is cache-first. Load the selected account's folders and
        // messages explicitly before the main window is shown. Background
        // synchronization starts only after this method has completed.
        if (SelectedAccount is { SyncEmail: true })
        {
            _suppressFolderMessageReload = true;
            try
            {
                await LoadFoldersAsync();
            }
            finally
            {
                _suppressFolderMessageReload = false;
            }

            if (SelectedFolder is not null)
                await LoadMessagesAsync();
        }
    }

    public async Task RefreshAccountsAsync()
    {
        if (_services is null)
            return;

        var previousId = SelectedAccount?.Id;
        var accounts = await _services.Accounts.GetAccountsAsync();
        var orderedAccounts = accounts
            .OrderBy(account =>
            {
                var index = _accountOrder.IndexOf(account.Id);
                return index < 0 ? int.MaxValue : index;
            })
            .ThenBy(account => account.CreatedAt)
            .ToList();
        ReconcileByKey(Accounts, orderedAccounts, account => account.Id);
        ReconcileByKey(
            AccountSettingsItems,
            orderedAccounts.Select(account => new AccountSettingsNavItem(account)),
            item => item.Account.Id);
        ReconcileByKey(
            ContactAccounts,
            orderedAccounts.Where(account => account.SyncContacts),
            account => account.Id);
        ReconcileByKey(
            CalendarAccounts,
            orderedAccounts.Where(account => account.SyncCalendar),
            account => account.Id);
        SelectedContactAccount =
            ContactAccounts.FirstOrDefault(account => account.Id == SelectedContactAccount?.Id) ??
            ContactAccounts.FirstOrDefault();
        SelectedCalendarAccount =
            CalendarAccounts.FirstOrDefault(account => account.Id == SelectedCalendarAccount?.Id) ??
            CalendarAccounts.FirstOrDefault();
        ReconcileEnabledAccountSections();
        await RefreshMailboxTreeAsync();
        UpdateWindowTitle();

        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasNoAccounts));
        OnPropertyChanged(nameof(ShowOnboarding));
        OnPropertyChanged(nameof(ShowApplicationShell));
        SelectedAccount =
            Accounts.FirstOrDefault(account =>
                account.Id == previousId && account.SyncEmail) ??
            Accounts.FirstOrDefault(account => account.SyncEmail) ??
            Accounts.FirstOrDefault(account => account.Id == previousId) ??
            Accounts.FirstOrDefault();
        UpdateAccountSettingsIndicators();
        StatusText = Accounts.Count == 0 ? "Add an account to begin" : "Ready";
    }

    [RelayCommand]
    private void OpenSearchModal()
    {
        SearchModalQuery = "";
        SearchFrom = "";
        SearchTo = "";
        SearchSubject = "";
        SearchMinimumSizeKb = "";
        SearchMaximumSizeKb = "";
        SearchReadFilterIndex = 0;
        SearchStarFilterIndex = 0;
        SearchDateRangeIndex = 0;
        SearchAccount = null;
        SearchFolder = null;
        IsAdvancedSearchOpen = false;
        SearchResults.Clear();
        SearchStatus = "Type something to search your synchronized mail.";
        IsSearchModalOpen = true;
    }

    [RelayCommand]
    private void CloseSearchModal() => IsSearchModalOpen = false;

    [RelayCommand]
    private void ToggleAdvancedSearch() => IsAdvancedSearchOpen = !IsAdvancedSearchOpen;

    partial void OnSearchAccountChanged(MailAccount? value)
    {
        SearchFolder = null;
        _ = LoadSearchFoldersAsync(value);
    }

    private async Task LoadSearchFoldersAsync(MailAccount? account)
    {
        if (_services is null || account is null)
        {
            ReconcileByKey(
                SearchFolders,
                Array.Empty<MailFolder>(),
                folder => folder.Id);
            return;
        }
        var folders = await _services.BackgroundJobs.RunAsync(
            $"search-folders:{account.Id}",
            token => _services.Database.GetFoldersAsync(account.Id, token));
        if (SearchAccount?.Id != account.Id)
            return;
        ReconcileByKey(SearchFolders, folders, folder => folder.Id);
    }

    [RelayCommand]
    private async Task ExecuteMailSearchAsync()
    {
        if (_services is null)
            return;
        IsSearchLoading = true;
        SearchStatus = "Searching…";
        try
        {
            static long? SizeInBytes(string value) =>
                long.TryParse(value, out var kb) && kb >= 0 ? kb * 1024 : null;
            var dateDays = SearchDateRangeIndex switch
            {
                1 => 7,
                2 => 30,
                3 => 365,
                _ => 0
            };
            var criteria = new MailSearchCriteria(
                SearchModalQuery,
                SearchAccount?.Id,
                SearchFolder?.Id,
                SearchFrom,
                SearchTo,
                SearchSubject,
                SearchReadFilterIndex,
                SearchStarFilterIndex,
                dateDays,
                SizeInBytes(SearchMinimumSizeKb),
                SizeInBytes(SearchMaximumSizeKb));
            var results = await _services.BackgroundJobs.RunAsync(
                "global-mail-search",
                token => _services.Database.SearchMessagesAsync(criteria, cancellationToken: token));
            ReconcileByKey(SearchResults, results, message => message.Id);
            SearchStatus = results.Count == 0
                ? "No messages match these filters."
                : $"{results.Count} matching message{(results.Count == 1 ? "" : "s")}";
        }
        finally
        {
            IsSearchLoading = false;
        }
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(MailMessage message)
    {
        IsSearchModalOpen = false;
        CurrentSection = "mail";
        await RestoreNavigationAsync(message.AccountId, message.FolderId, message.Id);
    }

    public async Task AddLocalContactAsync(
        string fullName,
        string email,
        string? phone,
        string? organization,
        string? title = null,
        string? note = null,
        IReadOnlyList<string>? emails = null,
        IReadOnlyList<string>? phones = null,
        IReadOnlyList<string>? addresses = null,
        IReadOnlyList<string>? websites = null)
    {
        var account = SelectedContactAccount;
        if (_services is null || account is null)
            throw new InvalidOperationException("Select an account before adding a contact.");
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new ArgumentException("Enter a valid email address.");

        var accountId = account.Id;
        await _services.BackgroundJobs.RunAsync(
            $"contacts-local:{accountId}",
            token => _services.Database.AddLocalContactAsync(
                accountId,
                fullName,
                email,
                phone,
                organization,
                title,
                note,
                emails,
                phones,
                addresses,
                websites,
                token));
        await LoadContactsAsync();
        StatusText = $"Added {email.Trim()}";
    }

    public async Task AddContactAsync(
        string fullName,
        IReadOnlyList<string> emails,
        IReadOnlyList<string> phones,
        string? organization,
        string? title,
        string? note,
        IReadOnlyList<string> addresses,
        IReadOnlyList<string> websites)
    {
        var account = SelectedContactAccount;
        if (_services is null || account is null)
            throw new InvalidOperationException("Select an account before adding a contact.");
        var email = emails.FirstOrDefault() ?? "";
        var phone = phones.FirstOrDefault();
        ValidateContactEmail(email);

        if (!account.SyncContacts)
        {
            await AddLocalContactAsync(
                fullName, email, phone, organization, title, note,
                emails, phones, addresses, websites);
            return;
        }

        var addressBook = SelectedContactAddressBook?.Url is { Length: > 0 } selectedUrl
            ? selectedUrl
            : ContactAddressBooks.FirstOrDefault(book =>
                !string.IsNullOrWhiteSpace(book.Url))?.Url;
        var mutation = new ContactMutation(
            fullName.Trim(),
            email.Trim(),
            phone,
            organization,
            title,
            note,
            SourceUid: Guid.NewGuid().ToString("N"));
        mutation = mutation with
        {
            Emails = NormalizeContactValues(emails),
            Phones = NormalizeContactValues(phones),
            Addresses = NormalizeContactValues(addresses),
            Websites = NormalizeContactValues(websites)
        };
        var optimistic = new Contact(
            Interlocked.Decrement(ref _nextOptimisticEntityId),
            account.Id,
            "syncing",
            mutation.SourceUid!,
            mutation.FullName,
            mutation.Email,
            mutation.Phone,
            mutation.Organization,
            mutation.Title,
            mutation.Note,
            addressBookUrl: addressBook,
            emails: mutation.Emails,
            phones: mutation.Phones,
            addresses: mutation.Addresses,
            websites: mutation.Websites);
        Contacts.Add(optimistic);
        OnPropertyChanged(nameof(HasContacts));
        OnPropertyChanged(nameof(HasNoContacts));

        StatusText = $"Adding {email.Trim()}…";
        StatusText = $"Added {email.Trim()} locally; syncing…";
        _ = ConfirmContactCreateAsync(account, addressBook, mutation, optimistic);
    }

    public async Task UpdateContactAsync(
        Contact contact,
        string fullName,
        IReadOnlyList<string> emails,
        IReadOnlyList<string> phones,
        string? organization,
        string? title,
        string? note,
        IReadOnlyList<string> addresses,
        IReadOnlyList<string> websites)
    {
        if (_services is null)
            return;
        var email = emails.FirstOrDefault() ?? "";
        var phone = phones.FirstOrDefault();
        ValidateContactEmail(email);

        StatusText = $"Updating {contact.DisplayName}…";
        if (contact.Source.Equals("carddav", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = new Contact(
                contact.Id,
                contact.AccountId,
                contact.Source,
                contact.SourceUid,
                contact.FullName,
                contact.Email,
                contact.Phone,
                contact.Organization,
                contact.Title,
                contact.Note,
                contact.ETag,
                contact.AddressBookUrl,
                contact.ResourceUrl,
                contact.Emails,
                contact.Phones,
                contact.Addresses,
                contact.Websites);
            contact.FullName = fullName.Trim();
            contact.Email = email.Trim();
            contact.Phone = phone;
            contact.Organization = organization;
            contact.Title = title;
            contact.Note = note;
            contact.UpdateDetails(
                emails,
                phones,
                addresses,
                websites);
            StatusText = $"Updated {contact.Email} locally; syncing…";
            _ = ConfirmContactUpdateAsync(
                contact,
                snapshot,
                new ContactMutation(
                    contact.FullName,
                    contact.Email,
                    contact.Phone,
                    contact.Organization,
                    contact.Title,
                    contact.Note,
                    contact.SourceUid,
                    contact.Emails,
                    contact.Phones,
                    contact.Addresses,
                    contact.Websites));
            return;
        }
        else
        {
            await _services.BackgroundJobs.RunAsync(
                $"contacts-local:{contact.AccountId}",
                token => _services.Database.UpdateLocalContactAsync(
                    contact.Id,
                    fullName,
                    email,
                    phone,
                    organization,
                    title,
                    note,
                    emails,
                    phones,
                    addresses,
                    websites,
                    token));
        }

        await LoadContactsAsync(SelectedContactAccount);
        StatusText = $"Updated {email.Trim()}";
    }

    public async Task DeleteContactAsync(Contact contact)
    {
        if (_services is null)
            return;

        StatusText = $"Deleting {contact.DisplayName}…";
        if (contact.Source.Equals("carddav", StringComparison.OrdinalIgnoreCase))
        {
            var index = Contacts.IndexOf(contact);
            Contacts.Remove(contact);
            OnPropertyChanged(nameof(HasContacts));
            OnPropertyChanged(nameof(HasNoContacts));
            StatusText = $"Deleted {contact.DisplayName} locally; syncing…";
            _ = ConfirmContactDeleteAsync(contact, index);
            return;
        }
        else
        {
            await _services.BackgroundJobs.RunAsync(
                $"contacts-local:{contact.AccountId}",
                token => _services.Database.DeleteLocalContactAsync(contact.Id, token));
        }

        await LoadContactsAsync(SelectedContactAccount);
        StatusText = $"Deleted {contact.DisplayName}";
    }

    private async Task ConfirmContactCreateAsync(
        MailAccount account,
        string? addressBook,
        ContactMutation mutation,
        Contact optimistic)
    {
        try
        {
            await _services!.ContactSync.CreateContactAsync(
                account.Id,
                addressBook,
                mutation);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadContactsAsync(account);
                StatusText = $"Added {mutation.Email}; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Contacts.Remove(optimistic);
                OnPropertyChanged(nameof(HasContacts));
                OnPropertyChanged(nameof(HasNoContacts));
                StatusText = $"Could not add {mutation.Email}: {exception.Message}";
            });
        }
    }

    private async Task ConfirmContactUpdateAsync(
        Contact contact,
        Contact snapshot,
        ContactMutation mutation)
    {
        try
        {
            await _services!.ContactSync.UpdateContactAsync(contact, mutation);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadContactsAsync(SelectedContactAccount);
                StatusText = $"Updated {mutation.Email}; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                contact.UpdateFrom(snapshot);
                StatusText = $"Contact update rolled back: {exception.Message}";
            });
        }
    }

    private async Task ConfirmContactDeleteAsync(Contact contact, int index)
    {
        try
        {
            await _services!.ContactSync.DeleteContactAsync(contact);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadContactsAsync(SelectedContactAccount);
                StatusText = $"Deleted {contact.DisplayName}; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Contacts.Insert(Math.Clamp(index, 0, Contacts.Count), contact);
                OnPropertyChanged(nameof(HasContacts));
                OnPropertyChanged(nameof(HasNoContacts));
                StatusText = $"Contact deletion rolled back: {exception.Message}";
            });
        }
    }

    private static void ValidateContactEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new ArgumentException("Enter a valid email address.");
    }

    private static IReadOnlyList<string> NormalizeContactValues(
        IEnumerable<string>? values) =>
        (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public async Task UpdateFolderSettingsAsync(
        MailFolder folder,
        string? customName,
        string? type,
        string? color)
    {
        if (_services is null)
            return;
        await _services.BackgroundJobs.RunAsync(
            $"folder-settings:{folder.Id}",
            token => _services.Database.UpdateFolderSettingsAsync(
                folder.Id, customName, type, color, token));
        await RefreshAccountMailboxAsync(folder.AccountId);
        StatusText = $"Updated {customName ?? folder.Name}";
    }

    public async Task RefreshAccountMailboxAsync(long accountId)
    {
        if (SelectedAccount?.Id == accountId)
        {
            await LoadFoldersAsync(preserveMessageSelection: true);
            UpdateMailboxFolders(accountId, Folders);
        }
        else
        {
            await RefreshMailboxAsync(accountId);
        }
        UpdateWindowTitle();
    }

    public async Task RestoreNavigationAsync(long? accountId, long? folderId, long? messageId)
    {
        if (_services is null)
            return;

        if (accountId is { } requestedAccountId)
        {
            var account = Accounts.FirstOrDefault(item => item.Id == requestedAccountId);
            if (account is not null && SelectedAccount?.Id != requestedAccountId)
            {
                _suppressAccountContentReload = true;
                try
                {
                    SelectedAccount = account;
                }
                finally
                {
                    _suppressAccountContentReload = false;
                }
            }
        }

        if (SelectedAccount is null)
            return;

        _suppressFolderMessageReload = true;
        try
        {
            await LoadFoldersAsync();
            if (folderId is { } requestedFolderId)
            {
                var folder = Folders.FirstOrDefault(item => item.Id == requestedFolderId);
                SelectedFolder = folder;
            }
            else
                SelectedFolder = null;
        }
        finally
        {
            _suppressFolderMessageReload = false;
        }

        if (SelectedFolder is null)
        {
            Messages.Clear();
            SelectedMessage = null;
            IsMailFolderEmpty = false;
            return;
        }

        // Folder restoration must always restore its message collection. The
        // folder property callback was intentionally suppressed above so it
        // cannot race this exact history restoration.
        await LoadMessagesAsync();
        if (messageId is { } requestedMessageId)
        {
            var message = Messages.FirstOrDefault(item => item.Id == requestedMessageId);
            SelectedMessage = message;
        }
    }

    public async Task RestoreSectionNavigationAsync(
        string section,
        long? mailAccountId,
        long? folderId,
        long? messageId,
        long? contactAccountId,
        long? contactId,
        long? calendarAccountId,
        long? calendarEventId,
        DateTime calendarDisplayDate,
        int calendarViewModeIndex)
    {
        CurrentSection = section;
        if (section == "contacts")
        {
            _suppressContactContentReload = true;
            try
            {
                SelectedContactAccount =
                    contactAccountId is { } requestedAccountId
                        ? ContactAccounts.FirstOrDefault(account =>
                            account.Id == requestedAccountId)
                        : ContactAccounts.FirstOrDefault();
            }
            finally
            {
                _suppressContactContentReload = false;
            }

            if (SelectedContactAccount is null)
            {
                Contacts.Clear();
                SelectedContact = null;
                return;
            }

            await LoadContactsAsync(SelectedContactAccount);
            SelectedContact = contactId is { } requestedContactId
                ? Contacts.FirstOrDefault(contact =>
                    contact.Id == requestedContactId)
                : null;
            return;
        }

        if (section == "calendar")
        {
            CalendarViewModeIndex = Math.Clamp(calendarViewModeIndex, 0, 1);
            CalendarDisplayDate = calendarDisplayDate;
            _suppressCalendarContentReload = true;
            try
            {
                SelectedCalendarAccount =
                    calendarAccountId is { } requestedAccountId
                        ? CalendarAccounts.FirstOrDefault(account =>
                            account.Id == requestedAccountId)
                        : CalendarAccounts.FirstOrDefault();
            }
            finally
            {
                _suppressCalendarContentReload = false;
            }

            if (SelectedCalendarAccount is null)
            {
                CalendarEvents.Clear();
                SelectedCalendarEvent = null;
                return;
            }

            await LoadCalendarEventsAsync(SelectedCalendarAccount);
            SelectedCalendarEvent =
                calendarEventId is { } requestedCalendarEventId
                    ? CalendarEvents.FirstOrDefault(calendarEvent =>
                        calendarEvent.Id == requestedCalendarEventId)
                    : null;
            return;
        }

        if (section == "mail")
            await RestoreNavigationAsync(mailAccountId, folderId, messageId);
    }

    [RelayCommand]
    private void ShowMail()
    {
        IsNavigationTransitionActive = true;
        try
        {
            CurrentSection = "mail";
        }
        finally
        {
            IsNavigationTransitionActive = false;
        }
    }

    [RelayCommand]
    private async Task ShowContacts()
    {
        IsNavigationTransitionActive = true;
        try
        {
            CurrentSection = "contacts";
            var account = SelectedContactAccount ?? ContactAccounts.FirstOrDefault();
            if (account is null)
            {
                Contacts.Clear();
                ContactAddressBooks.Clear();
                SelectedContact = null;
                SelectedContactAddressBook = null;
                OnPropertyChanged(nameof(HasContacts));
                OnPropertyChanged(nameof(HasNoContacts));
                StatusText = "Add an account to view contacts.";
                return;
            }

            SelectedContactAccount = account;
            await LoadContactsAsync(account);
        }
        finally
        {
            IsNavigationTransitionActive = false;
        }
    }

    [RelayCommand]
    private async Task ShowCalendar()
    {
        IsNavigationTransitionActive = true;
        try
        {
            CurrentSection = "calendar";
            var account = SelectedCalendarAccount ?? CalendarAccounts.FirstOrDefault();
            if (account is null)
            {
                CalendarEvents.Clear();
                SelectedCalendarEvent = null;
                OnPropertyChanged(nameof(HasCalendarEvents));
                OnPropertyChanged(nameof(HasNoCalendarEvents));
                StatusText = "Add an account to view calendars.";
                return;
            }

            SelectedCalendarAccount = account;
            await LoadCalendarEventsAsync(account);
        }
        finally
        {
            IsNavigationTransitionActive = false;
        }
    }

    [RelayCommand]
    private async Task SelectContactAccountAsync(MailAccount account)
    {
        SelectedContactAccount = account;
        await LoadContactsAsync(account);
    }

    [RelayCommand]
    private async Task SelectCalendarAccountAsync(MailAccount account)
    {
        SelectedCalendarAccount = account;
        await LoadCalendarEventsAsync(account);
    }

    [RelayCommand]
    private async Task SyncSelectedContactAccountAsync()
    {
        if (SelectedContactAccount is { } account)
            await SyncContactAccountAsync(account);
    }

    [RelayCommand]
    private async Task SyncSelectedCalendarAccountAsync()
    {
        if (SelectedCalendarAccount is { } account)
            await SyncCalendarAccountAsync(account);
    }

    private async Task SyncContactAccountAsync(MailAccount account)
    {
        if (_services is null)
            return;
        if (!account.SyncContacts)
        {
            StatusText = "Contact synchronization is disabled for this account";
            return;
        }
        if (!_contactSyncingAccountIds.Add(account.Id))
            return;

        UpdateDavSyncIndicators();
        StatusText = $"Syncing contacts for {account.DisplayLabel}…";
        try
        {
            var result = await _services.ContactSync.SyncAccountAsync(account.Id);
            if (IsContactsSection &&
                SelectedContactAccount?.Id == account.Id)
                await LoadContactsAsync(account);
            StatusText =
                $"Synced {result.ContactCount} contacts from " +
                $"{result.AddressBookCount} address books";
        }
        catch (Exception exception)
        {
            ContactError = exception.Message;
            OnPropertyChanged(nameof(HasContactError));
            StatusText = $"Contact sync failed: {exception.Message}";
        }
        finally
        {
            _contactSyncingAccountIds.Remove(account.Id);
            UpdateDavSyncIndicators();
        }
    }

    private async Task SyncCalendarAccountAsync(MailAccount account)
    {
        if (_services is null)
            return;
        if (!account.SyncCalendar)
        {
            StatusText = "Calendar synchronization is disabled for this account";
            return;
        }
        if (!_calendarSyncingAccountIds.Add(account.Id))
            return;

        UpdateDavSyncIndicators();
        StatusText = $"Syncing calendar for {account.DisplayLabel}…";
        try
        {
            var result = await _services.CalendarSync.SyncAccountAsync(account.Id);
            if (SelectedCalendarAccount?.Id == account.Id)
                await LoadCalendarEventsAsync(account);
            StatusText =
                $"Synced {result.EventCount} calendar events from " +
                $"{result.CalendarCount} calendars";
        }
        catch (Exception exception)
        {
            StatusText = $"Calendar sync failed: {exception.Message}";
        }
        finally
        {
            _calendarSyncingAccountIds.Remove(account.Id);
            UpdateDavSyncIndicators();
        }
    }

    private void UpdateDavSyncIndicators()
    {
        IsContactSyncing = SelectedContactAccount is { } contactAccount
            ? _contactSyncingAccountIds.Contains(contactAccount.Id)
            : _contactSyncingAccountIds.Count > 0;
        IsCalendarSyncing = SelectedCalendarAccount is { } calendarAccount
            ? _calendarSyncingAccountIds.Contains(calendarAccount.Id)
            : _calendarSyncingAccountIds.Count > 0;
    }

    public Task CreateCalendarEventAsync(
        NewCalendarEventRequest calendarEvent)
    {
        if (_services is null || SelectedCalendarAccount is not { } account)
            throw new InvalidOperationException("Select a calendar account first.");

        StatusText = "Creating calendar event…";
        var optimisticRequest = calendarEvent with
        {
            SourceUid = $"{Guid.NewGuid():N}@llamamail"
        };
        var optimistic = new CalendarEvent(
            Interlocked.Decrement(ref _nextOptimisticEntityId),
            account.Id,
            CalendarEvents.FirstOrDefault()?.CalendarName ?? "Calendar",
            optimisticRequest.SourceUid!,
            optimisticRequest.Summary,
            optimisticRequest.Description,
            optimisticRequest.Location,
            optimisticRequest.StartsAt,
            optimisticRequest.EndsAt,
            optimisticRequest.IsAllDay);
        CalendarEvents.Add(optimistic);
        RebuildCalendarDays();
        OnPropertyChanged(nameof(HasCalendarEvents));
        OnPropertyChanged(nameof(HasNoCalendarEvents));
        var eventDate = calendarEvent.StartsAt.LocalDateTime.Date;
        CalendarDisplayDate = IsCalendarMonthView
            ? new DateTime(eventDate.Year, eventDate.Month, 1)
            : eventDate;
        StatusText = $"Created “{calendarEvent.Summary}” locally; syncing…";
        _ = ConfirmCalendarCreateAsync(account, optimisticRequest, optimistic);
        return Task.CompletedTask;
    }

    public Task UpdateCalendarEventAsync(
        CalendarEvent existingEvent,
        NewCalendarEventRequest calendarEvent)
    {
        if (_services is null || SelectedCalendarAccount is not { } account)
            throw new InvalidOperationException("Select a calendar account first.");

        StatusText = "Saving calendar event…";
        var snapshot = new CalendarEvent(
            existingEvent.Id,
            existingEvent.AccountId,
            existingEvent.CalendarName,
            existingEvent.SourceUid,
            existingEvent.Summary,
            existingEvent.Description,
            existingEvent.Location,
            existingEvent.StartsAt,
            existingEvent.EndsAt,
            existingEvent.IsAllDay);
        existingEvent.Summary = calendarEvent.Summary;
        existingEvent.Description = calendarEvent.Description;
        existingEvent.Location = calendarEvent.Location;
        existingEvent.StartsAt = calendarEvent.StartsAt;
        existingEvent.EndsAt = calendarEvent.EndsAt;
        existingEvent.IsAllDay = calendarEvent.IsAllDay;
        RebuildCalendarDays();
        StatusText = $"Saved “{calendarEvent.Summary}” locally; syncing…";
        _ = ConfirmCalendarUpdateAsync(
            account,
            existingEvent,
            snapshot,
            calendarEvent);
        return Task.CompletedTask;
    }

    public Task DeleteCalendarEventAsync(CalendarEvent calendarEvent)
    {
        if (_services is null || SelectedCalendarAccount is not { } account)
            throw new InvalidOperationException("Select a calendar account first.");

        StatusText = "Deleting calendar event…";
        var index = CalendarEvents.IndexOf(calendarEvent);
        CalendarEvents.Remove(calendarEvent);
        SelectedCalendarEvent = null;
        RebuildCalendarDays();
        OnPropertyChanged(nameof(HasCalendarEvents));
        OnPropertyChanged(nameof(HasNoCalendarEvents));
        StatusText = $"Deleted “{calendarEvent.Summary}” locally; syncing…";
        _ = ConfirmCalendarDeleteAsync(account, calendarEvent, index);
        return Task.CompletedTask;
    }

    private async Task ConfirmCalendarCreateAsync(
        MailAccount account,
        NewCalendarEventRequest request,
        CalendarEvent optimistic)
    {
        try
        {
            await _services!.CalendarSync.CreateEventAsync(account.Id, request);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadCalendarEventsAsync(account);
                StatusText = $"Created “{request.Summary}”; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CalendarEvents.Remove(optimistic);
                RebuildCalendarDays();
                OnPropertyChanged(nameof(HasCalendarEvents));
                OnPropertyChanged(nameof(HasNoCalendarEvents));
                StatusText = $"Event creation rolled back: {exception.Message}";
            });
        }
    }

    private async Task ConfirmCalendarUpdateAsync(
        MailAccount account,
        CalendarEvent calendarEvent,
        CalendarEvent snapshot,
        NewCalendarEventRequest request)
    {
        try
        {
            await _services!.CalendarSync.UpdateEventAsync(
                account.Id,
                calendarEvent,
                request);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadCalendarEventsAsync(account);
                SelectedCalendarEvent = CalendarEvents.FirstOrDefault(item =>
                    item.SourceUid.Equals(
                        calendarEvent.SourceUid,
                        StringComparison.OrdinalIgnoreCase));
                StatusText = $"Saved “{request.Summary}”; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                calendarEvent.UpdateFrom(snapshot);
                RebuildCalendarDays();
                StatusText = $"Event update rolled back: {exception.Message}";
            });
        }
    }

    private async Task ConfirmCalendarDeleteAsync(
        MailAccount account,
        CalendarEvent calendarEvent,
        int index)
    {
        try
        {
            await _services!.CalendarSync.DeleteEventAsync(
                account.Id,
                calendarEvent);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await LoadCalendarEventsAsync(account);
                StatusText = $"Deleted “{calendarEvent.Summary}”; server confirmed";
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CalendarEvents.Insert(
                    Math.Clamp(index, 0, CalendarEvents.Count),
                    calendarEvent);
                RebuildCalendarDays();
                OnPropertyChanged(nameof(HasCalendarEvents));
                OnPropertyChanged(nameof(HasNoCalendarEvents));
                StatusText = $"Event deletion rolled back: {exception.Message}";
            });
        }
    }

    [RelayCommand]
    private void ShowSettings()
    {
        CurrentSettingsPage = "application";
        SettingsWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ShowApplicationSettings() => CurrentSettingsPage = "application";

    [RelayCommand]
    private void ShowAppearanceSettings() => CurrentSettingsPage = "appearance";

    [RelayCommand]
    private void ShowWhitelistSettings() => CurrentSettingsPage = "whitelist";

    [RelayCommand]
    private void ShowLegalSettings() => CurrentSettingsPage = "legal";

    [RelayCommand]
    private void ShowDeveloperSettings() => CurrentSettingsPage = "developer";

    [RelayCommand]
    private void ShowAccountSettings(MailAccount account)
    {
        SelectedAccount = account;
        LoadAccountEditor(account);
        CurrentSettingsPage = "account";
        SettingsWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadSettingsAsync()
    {
        if (_services is null)
            return;
        var settings = await _services.Settings.LoadAsync();
        _isLoadingSettings = true;
        try
        {
        SettingsTheme = settings.Theme;
        SettingsThemeIndex = settings.Theme switch
        {
            "light" => 0,
            "system" => 2,
            _ => 1
        };
        SettingsLanguage = settings.Language;
        SettingsLanguageIndex = settings.Language switch
        {
            "en-US" => 1,
            "sv-SE" => 2,
            _ => 0
        };
        SettingsMailView = settings.MailView;
        SettingsMailViewIndex = settings.MailView == "side-list" ? 1 : 0;
        SettingsSplitMailView = settings.SplitMailView;
        SettingsMinimizeToTray = settings.MinimizeToTray;
        SettingsStartOnLogin = settings.StartOnLogin;
        SettingsAutoUpdateEnabled = settings.AutoUpdateEnabled;
        SettingsShowUnreadInTitleBar = settings.ShowUnreadInTitleBar;
        SettingsSpellcheckEnabled = settings.SpellcheckEnabled;
        SettingsPlayNotificationSound = settings.PlayNotificationSound;
        SettingsBlockRemoteContent = settings.BlockRemoteContent;
        SettingsDeveloperMode = settings.DeveloperMode;
        _services.Logs.SetVerboseEnabled(settings.DeveloperMode);
        OnboardingCompleted = settings.OnboardingCompleted;
        CalendarViewModeIndex = settings.CalendarView == "list" ? 1 : 0;
        RemoteContentAllowlist.Clear();
        foreach (var entry in settings.RemoteContentAllowlist ?? [])
            RemoteContentAllowlist.Add(entry);
        _mailTableColumns = (settings.MailTableColumns ?? DefaultMailTableColumns)
            .Where(ValidMailTableColumns.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (_mailTableColumns.Count == 0)
            _mailTableColumns = [.. DefaultMailTableColumns];
        _mailTableSortColumn = ValidMailTableColumns.Contains(settings.MailTableSortColumn)
            ? settings.MailTableSortColumn
            : "date";
        _mailTableSortDescending = settings.MailTableSortDescending;
        _collapsedAccountIds = (settings.CollapsedAccountIds ?? []).ToHashSet();
        _accountOrder = (settings.AccountOrder ?? []).Distinct().ToList();
        _folderOrder = (settings.FolderOrder ?? new Dictionary<string, IReadOnlyList<long>>())
            .Where(pair => long.TryParse(pair.Key, out _))
            .ToDictionary(
                pair => long.Parse(pair.Key),
                pair => pair.Value.Distinct().ToList());
        OnPropertyChanged(nameof(MailTableColumns));
        OnPropertyChanged(nameof(MailTableSortColumn));
        OnPropertyChanged(nameof(MailTableSortDescending));
        if (Messages.Count > 0)
        {
            var selectedId = SelectedMessage?.Id;
            var sorted = SortMessages(Messages).ToList();
            ReconcileByKey(Messages, sorted, message => message.Id);
            SelectedMessage = selectedId is null
                ? null
                : Messages.FirstOrDefault(message => message.Id == selectedId);
        }
        }
        finally
        {
            _isLoadingSettings = false;
        }
        ApplyTheme(settings.Theme);
        ApplyLanguage(settings.Language);
        UpdateWindowTitle();
        try
        {
            await _services.StartupRegistration.SetEnabledAsync(
                settings.StartOnLogin);
        }
        catch (Exception exception)
        {
            _services.Logs.Write(
                "APP",
                "error",
                "startup-registration",
                exception.ToString());
            SettingsStatus =
                $"Could not update start-on-login: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (_services is null)
            return;
        SettingsStatus = "Saving…";
        var settings = CreateAppSettingsSnapshot();
        await _services.Settings.SaveAsync(settings);
        ApplyTheme(SettingsTheme);
        UpdateWindowTitle();
        SettingsStatus = "Settings saved.";
    }

    private AppSettings CreateAppSettingsSnapshot() =>
        new(
            SettingsTheme, SettingsLanguage, SettingsMailView, SettingsSplitMailView,
            SettingsMinimizeToTray,
            SettingsAutoUpdateEnabled, SettingsShowUnreadInTitleBar, SettingsSpellcheckEnabled,
            SettingsPlayNotificationSound, SettingsBlockRemoteContent, SettingsDeveloperMode,
            RemoteContentAllowlist.ToArray(), _mailTableColumns.ToArray(),
            _mailTableSortColumn, _mailTableSortDescending,
            _collapsedAccountIds.ToArray(), _accountOrder.ToArray(),
            _folderOrder.ToDictionary(
                pair => pair.Key.ToString(),
                pair => (IReadOnlyList<long>)pair.Value.ToArray()),
            OnboardingCompleted,
            CalendarViewModeIndex == 1 ? "list" : "month",
            SettingsStartOnLogin);

    public async Task CompleteOnboardingAsync()
    {
        if (OnboardingCompleted || _services is null)
            return;

        OnboardingCompleted = true;
        await _services.Settings.SaveAsync(
            _services.Settings.Current with { OnboardingCompleted = true });
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_services is null)
            return;
        SettingsStatus = "Checking for updates…";
        var result = await _services.AutoUpdates.CheckAndDownloadAsync();
        SettingsStatus = result.Result switch
        {
            AutoUpdateResult.NotInstalled => "Updates are available in packaged builds.",
            AutoUpdateResult.UpToDate => "LlamaMail is up to date.",
            AutoUpdateResult.ReadyToApply => "Update downloaded. It will be applied when LlamaMail restarts.",
            AutoUpdateResult.Cancelled => "Update check cancelled.",
            AutoUpdateResult.Available => "An update is available.",
            _ => string.IsNullOrWhiteSpace(result.Error)
                ? "Update check failed. See the application log for details."
                : $"Update check failed: {result.Error}"
        };
    }

    [RelayCommand]
    private Task SimulateNotificationAsync() =>
        ShowRandomMessageNotificationAsync();

    [RelayCommand]
    private Task SimulateNewMailNotificationAsync() =>
        ShowRandomMessageNotificationAsync();

    private async Task ShowRandomMessageNotificationAsync()
    {
        if (!SettingsDeveloperMode || _services is null)
            return;

        try
        {
            var message = await _services.BackgroundJobs.RunAsync(
                "developer:new-mail-notification",
                token => _services.Database.GetRandomReceivedMessageAsync(token));
            if (message is null)
            {
                SettingsStatus =
                    "No synchronized received messages are available to simulate.";
                return;
            }
            var account = Accounts.FirstOrDefault(item => item.Id == message.AccountId);
#if WINDOWS
            var icon = CreateWindowsNotificationIcon();
            var clickHandled = 0;
            icon.BalloonTipClicked += (_, _) =>
            {
                if (Interlocked.Exchange(ref clickHandled, 1) != 0)
                    return;

                Dispatcher.UIThread.Post(() =>
                    RaiseNotificationMessageRequested(message));
            };
            icon.ShowBalloonTip(
                10000,
                message.SenderDisplay,
                $"{message.SubjectDisplay}\nAccount: {account?.Email ?? "Unknown"}",
                System.Windows.Forms.ToolTipIcon.None);
            SettingsStatus = $"Simulated “{message.SubjectDisplay}” for " +
                             $"{account?.DisplayLabel ?? account?.Email ?? "a random account"}; click it to open.";
            _ = DisposeNotificationIconAsync(icon, 30000);
#else
            var shown = PlatformNotificationService.Show(
                message.SenderDisplay,
                $"{message.SubjectDisplay}\nAccount: {account?.Email ?? "Unknown"}");
            SettingsStatus = shown
                ? $"Simulated “{message.SubjectDisplay}” for " +
                  $"{account?.DisplayLabel ?? account?.Email ?? "a random account"}."
                : "Desktop notifications are unavailable. Install notify-send on Linux.";
#endif
        }
        catch (Exception exception)
        {
            SettingsStatus =
                $"Could not show new-mail notification: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task RunBackgroundJobTestAsync()
    {
        if (!SettingsDeveloperMode || _services is null)
            return;

        SettingsStatus = "Running test job in the background…";
        var uiThreadId = Environment.CurrentManagedThreadId;
        var stopwatch = Stopwatch.StartNew();
        var workerThreadId = await _services.BackgroundJobs.RunAsync(
            $"developer-test:{Guid.NewGuid():N}",
            async token =>
            {
                await Task.Delay(1500, token).ConfigureAwait(false);
                return Environment.CurrentManagedThreadId;
            });
        stopwatch.Stop();
        SettingsStatus =
            $"Background job completed in {stopwatch.ElapsedMilliseconds} ms " +
            $"(UI thread {uiThreadId}, worker thread {workerThreadId}).";
    }

    [RelayCommand]
    private async Task SendBackgroundTestEmailAsync()
    {
        if (!SettingsDeveloperMode || _services is null)
            return;

        var account = SelectedAccount ?? Accounts.FirstOrDefault();
        if (account is null)
        {
            SettingsStatus = "Add an account before sending a test message.";
            return;
        }

        SettingsStatus = $"Sending a test message to {account.Email} in the background…";
        try
        {
            await _services.MailSend.SendAsync(
                account.Id,
                account.Email,
                null,
                null,
                $"LlamaMail background send test — {DateTimeOffset.Now:g}",
                "This message was generated by the LlamaMail Developer settings background-send test.");
            SettingsStatus = $"Test message sent to {account.Email}.";
        }
        catch (Exception exception)
        {
            SettingsStatus = $"Background send failed: {exception.Message}";
        }
    }

#if WINDOWS
    private static System.Windows.Forms.NotifyIcon CreateWindowsNotificationIcon()
    {
        using var iconStream = AssetLoader.Open(
            new Uri("avares://LlamaMail/Assets/LlamaMail.ico"));
        using var sourceIcon = new System.Drawing.Icon(iconStream);
        return new System.Windows.Forms.NotifyIcon
        {
            Visible = true,
            Text = "LlamaMail",
            Icon = (System.Drawing.Icon)sourceIcon.Clone()
        };
    }

    private static async Task DisposeNotificationIconAsync(
        System.Windows.Forms.NotifyIcon icon,
        int delayMilliseconds = 6000)
    {
        await Task.Delay(delayMilliseconds).ConfigureAwait(false);
        icon.Visible = false;
        var applicationIcon = icon.Icon;
        icon.Dispose();
        applicationIcon?.Dispose();
    }
#endif

    [RelayCommand]
    private async Task AddAllowlistEntryAsync()
    {
        var entry = AllowlistEntry.Trim().ToLowerInvariant();
        var valid = entry.Contains('.') && !entry.Contains(' ');
        if (!valid)
        {
            SettingsStatus = "Enter a valid sender email or domain.";
            return;
        }
        if (!RemoteContentAllowlist.Contains(entry, StringComparer.OrdinalIgnoreCase))
            RemoteContentAllowlist.Add(entry);
        AllowlistEntry = "";
        await SaveSettingsAsync();
        SettingsStatus = "Allowlist updated.";
    }

    [RelayCommand]
    private async Task RemoveAllowlistEntryAsync(string entry)
    {
        RemoteContentAllowlist.Remove(entry);
        await SaveSettingsAsync();
        SettingsStatus = "Allowlist updated.";
    }

    [RelayCommand]
    private async Task SaveAccountSettingsAsync()
    {
        if (!TryCreateAccountSettingsSnapshot(out var snapshot))
        {
            SettingsStatus = "Enter valid server and synchronization settings.";
            return;
        }
        SettingsStatus = "Saving account…";
        await PersistAccountSettingsAsync(snapshot);
        var accountId = snapshot.AccountId;
        await RefreshAccountsAsync();
        SelectedAccount = Accounts.FirstOrDefault(item => item.Id == accountId);
        if (SelectedAccount is not null)
            LoadAccountEditor(SelectedAccount);
        SettingsStatus = "Account settings saved.";
    }

    public async Task FlushPendingSettingsAsync()
    {
        if (_services is null)
            return;

        // Invalidate delayed callbacks, then persist the current snapshots
        // synchronously as part of application shutdown.
        _settingsSaveRevision++;
        _accountSaveRevision++;
        var settings = CreateAppSettingsSnapshot();
        var hasAccountSnapshot =
            TryCreateAccountSettingsSnapshot(out var accountSnapshot);
        await _services.Settings.SaveAsync(settings).ConfigureAwait(false);
        if (hasAccountSnapshot)
            await PersistAccountSettingsAsync(accountSnapshot)
                .ConfigureAwait(false);
    }

    public async Task DeleteSelectedAccountAsync()
    {
        if (_services is null || SelectedAccount is null)
            return;
        var accountId = SelectedAccount.Id;
        await _services.Accounts.DeleteAccountAsync(accountId);
        CurrentSettingsPage = "application";
        await RefreshAccountsAsync();
        SettingsStatus = "Account deleted.";
    }

    private void LoadAccountEditor(MailAccount account)
    {
        _isLoadingAccountEditor = true;
        try
        {
        AccountDisplayName = account.DisplayName;
        AccountIncomingHost = account.ImapHost;
        AccountIncomingPort = account.ImapPort.ToString();
        AccountSmtpHost = account.SmtpHost;
        AccountSmtpPort = account.SmtpPort.ToString();
        AccountCardDavUrl = account.CardDavUrl ?? "";
        AccountCalDavUrl = account.CalDavUrl ?? "";
        AccountSyncEmail = account.SyncEmail;
        AccountSyncContacts = account.SyncContacts;
        AccountSyncCalendar = account.SyncCalendar;
        AccountSyncIntervalMinutes = account.SyncIntervalMinutes.ToString();
        AccountSyncLookbackMonths = account.SyncLookbackMonths.ToString();
        AccountReplyTo = account.ReplyTo ?? "";
        AccountOrganization = account.Organization ?? "";
        AccountSignatureText = account.SignatureText ?? "";
        AccountSignatureIsHtml = account.SignatureIsHtml;
        AccountAttachVCard = account.AttachVCard;
        }
        finally
        {
            _isLoadingAccountEditor = false;
        }
    }

    private static void ApplyTheme(string theme)
    {
        if (Application.Current is null)
            return;
        Application.Current.RequestedThemeVariant = theme switch
        {
            "light" => ThemeVariant.Light,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
    }

    private void ApplyLanguage(string language)
    {
        LocalizationService.Apply(language);
        OnPropertyChanged(nameof(CalendarPeriodLabel));
        RebuildCalendarDays();
        OnPropertyChanged(nameof(CalendarHourLabels));
    }

    [RelayCommand]
    private void SelectTheme(string theme)
    {
        SettingsThemeIndex = theme switch
        {
            "light" => 0,
            "system" => 2,
            _ => 1
        };
    }

    partial void OnSettingsThemeIndexChanged(int value)
    {
        SettingsTheme = value switch
        {
            0 => "light",
            2 => "system",
            _ => "dark"
        };
        ApplyTheme(SettingsTheme);
        ScheduleSettingsSave();
    }

    partial void OnSettingsMailViewIndexChanged(int value)
    {
        SettingsMailView = value == 1 ? "side-list" : "top-table";
        if (!_isLoadingSettings)
            ResortVisibleMessages();
        ScheduleSettingsSave();
    }

    partial void OnSettingsSplitMailViewChanged(bool value) => ScheduleSettingsSave();

    partial void OnSettingsLanguageChanged(string value)
    {
        ApplyLanguage(value);
        ScheduleSettingsSave();
    }
    partial void OnSettingsLanguageIndexChanged(int value)
    {
        SettingsLanguage = value switch
        {
            1 => "en-US",
            2 => "sv-SE",
            _ => "system"
        };
        ScheduleSettingsSave();
    }
    partial void OnSettingsMinimizeToTrayChanged(bool value) => ScheduleSettingsSave();
    partial void OnSettingsStartOnLoginChanged(bool value)
    {
        ScheduleSettingsSave();
        if (_isLoadingSettings || _services is null)
            return;
        _ = UpdateStartupRegistrationAsync(value);
    }
    partial void OnSettingsAutoUpdateEnabledChanged(bool value) => ScheduleSettingsSave();
    partial void OnSettingsShowUnreadInTitleBarChanged(bool value)
    {
        UpdateWindowTitle();
        ScheduleSettingsSave();
    }
    partial void OnSettingsSpellcheckEnabledChanged(bool value) => ScheduleSettingsSave();
    partial void OnSettingsPlayNotificationSoundChanged(bool value) => ScheduleSettingsSave();
    partial void OnSettingsBlockRemoteContentChanged(bool value) => ScheduleSettingsSave();
    partial void OnSettingsDeveloperModeChanged(bool value)
    {
        _services?.Logs.SetVerboseEnabled(value);
        ScheduleSettingsSave();
    }
    partial void OnCalendarViewModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CalendarPeriodLabel));
        RebuildCalendarDays();
        ScheduleSettingsSave();
    }
    partial void OnCalendarDisplayDateChanged(DateTime value) => RebuildCalendarDays();
    partial void OnStatusTextChanged(string value) => RecordStatusMessage(value);

    private void RecordStatusMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            StatusHistory.FirstOrDefault()?.Message == message)
            return;

        StatusHistory.Insert(
            0,
            new StatusHistoryItem(message.Trim(), DateTimeOffset.Now));
        while (StatusHistory.Count > 100)
            StatusHistory.RemoveAt(StatusHistory.Count - 1);
        OnPropertyChanged(nameof(HasStatusHistory));
    }

    partial void OnAccountDisplayNameChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountIncomingHostChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountIncomingPortChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSmtpHostChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSmtpPortChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountCardDavUrlChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountCalDavUrlChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSyncEmailChanged(bool value)
    {
        ApplyAccountModuleSetting(account => account.SyncEmail = value);
        ScheduleAccountSettingsSave();
        if (!_isLoadingAccountEditor && value)
            _ = RefreshMailboxTreeAsync();
    }

    partial void OnAccountSyncContactsChanged(bool value)
    {
        ApplyAccountModuleSetting(account => account.SyncContacts = value);
        ScheduleAccountSettingsSave();
    }

    partial void OnAccountSyncCalendarChanged(bool value)
    {
        ApplyAccountModuleSetting(account => account.SyncCalendar = value);
        ScheduleAccountSettingsSave();
    }
    partial void OnAccountSyncIntervalMinutesChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSyncLookbackMonthsChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountReplyToChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountOrganizationChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSignatureTextChanged(string value) => ScheduleAccountSettingsSave();
    partial void OnAccountSignatureIsHtmlChanged(bool value) => ScheduleAccountSettingsSave();
    partial void OnAccountAttachVCardChanged(bool value) => ScheduleAccountSettingsSave();

    partial void OnCurrentSettingsPageChanged(string value) => UpdateAccountSettingsIndicators();

    private async Task UpdateStartupRegistrationAsync(bool enabled)
    {
        if (_services is null)
            return;

        try
        {
            await _services.StartupRegistration.SetEnabledAsync(enabled);
            SettingsStatus = enabled
                ? "LlamaMail will start when you sign in."
                : "Start on login disabled.";
        }
        catch (Exception exception)
        {
            _services.Logs.Write(
                "APP",
                "error",
                "startup-registration",
                exception.ToString());
            SettingsStatus =
                $"Could not update start-on-login: {exception.Message}";
        }
    }

    private void ScheduleSettingsSave()
    {
        if (_isLoadingSettings || _services is null)
            return;
        var revision = ++_settingsSaveRevision;
        _ = SaveAfterDelayAsync();
        return;

        async Task SaveAfterDelayAsync()
        {
            await Task.Delay(200);
            if (revision != _settingsSaveRevision)
                return;
            try
            {
                await SaveSettingsAsync();
            }
            catch (Exception exception)
            {
                SettingsStatus = $"Could not save settings: {exception.Message}";
            }
        }
    }

    private void ScheduleAccountSettingsSave()
    {
        if (_isLoadingAccountEditor || _services is null || SelectedAccount is null)
            return;
        var revision = ++_accountSaveRevision;
        _ = SaveAfterDelayAsync();
        return;

        async Task SaveAfterDelayAsync()
        {
            await Task.Delay(650);
            if (revision != _accountSaveRevision ||
                !TryCreateAccountSettingsSnapshot(out var snapshot))
                return;
            try
            {
                await PersistAccountSettingsAsync(snapshot);
                SettingsStatus = "Account settings saved automatically.";
            }
            catch (Exception exception)
            {
                SettingsStatus = $"Could not save account settings: {exception.Message}";
            }
        }
    }

    private bool TryCreateAccountSettingsSnapshot(
        out AccountSettingsSnapshot snapshot)
    {
        snapshot = null!;
        if (_services is null ||
            SelectedAccount is null ||
            !int.TryParse(AccountIncomingPort, out var incomingPort) ||
            !int.TryParse(AccountSmtpPort, out var smtpPort) ||
            !int.TryParse(AccountSyncIntervalMinutes, out var syncIntervalMinutes) ||
            !int.TryParse(AccountSyncLookbackMonths, out var syncLookbackMonths) ||
            syncIntervalMinutes is < 1 or > 1440 ||
            syncLookbackMonths is < 1 or > 120 ||
            string.IsNullOrWhiteSpace(AccountIncomingHost) ||
            string.IsNullOrWhiteSpace(AccountSmtpHost))
            return false;

        snapshot = new AccountSettingsSnapshot(
            SelectedAccount.Id,
            AccountDisplayName,
            AccountIncomingHost,
            incomingPort,
            AccountSmtpHost,
            smtpPort,
            AccountCardDavUrl,
            AccountCalDavUrl,
            AccountSyncEmail,
            AccountSyncContacts,
            AccountSyncCalendar,
            syncIntervalMinutes,
            syncLookbackMonths,
            AccountReplyTo,
            AccountOrganization,
            AccountSignatureText,
            AccountSignatureIsHtml,
            AccountAttachVCard);
        return true;
    }

    private async Task PersistAccountSettingsAsync(AccountSettingsSnapshot snapshot)
    {
        await _services!.BackgroundJobs.RunAsync(
            $"account-settings:{snapshot.AccountId}",
            token => _services.Database.UpdateAccountSettingsAsync(
                snapshot.AccountId,
                snapshot.DisplayName,
                snapshot.IncomingHost,
                snapshot.IncomingPort,
                snapshot.SmtpHost,
                snapshot.SmtpPort,
                snapshot.CardDavUrl,
                snapshot.CalDavUrl,
                snapshot.SyncEmail,
                snapshot.SyncContacts,
                snapshot.SyncCalendar,
                snapshot.SyncIntervalMinutes,
                snapshot.SyncLookbackMonths,
                snapshot.ReplyTo,
                snapshot.Organization,
                snapshot.SignatureText,
                snapshot.SignatureIsHtml,
                snapshot.AttachVCard,
                token));
        _services.MailMonitor.RequestReconciliation();
        _services.DavMonitor.RequestReconciliation();
    }

    private void ApplyAccountModuleSetting(Action<MailAccount> update)
    {
        if (_isLoadingAccountEditor || SelectedAccount is null)
            return;

        update(SelectedAccount);
        ReconcileEnabledAccountSections();
    }

    private void ReconcileEnabledAccountSections()
    {
        var orderedAccounts = Accounts.ToList();
        ReconcileByKey(
            ContactAccounts,
            orderedAccounts.Where(account => account.SyncContacts),
            account => account.Id);
        ReconcileByKey(
            CalendarAccounts,
            orderedAccounts.Where(account => account.SyncCalendar),
            account => account.Id);

        var contactAccountId = SelectedContactAccount?.Id;
        SelectedContactAccount =
            ContactAccounts.FirstOrDefault(account =>
                account.Id == contactAccountId) ??
            ContactAccounts.FirstOrDefault();
        if (SelectedContactAccount is null)
        {
            SelectedContactAddressBook = null;
            ContactAddressBooks.Clear();
            SelectedContact = null;
            Contacts.Clear();
            OnPropertyChanged(nameof(HasContacts));
            OnPropertyChanged(nameof(HasNoContacts));
        }

        var calendarAccountId = SelectedCalendarAccount?.Id;
        SelectedCalendarAccount =
            CalendarAccounts.FirstOrDefault(account =>
                account.Id == calendarAccountId) ??
            CalendarAccounts.FirstOrDefault();
        if (SelectedCalendarAccount is null)
        {
            SelectedCalendarEvent = null;
            CalendarEvents.Clear();
            RebuildCalendarDays();
            OnPropertyChanged(nameof(HasCalendarEvents));
            OnPropertyChanged(nameof(HasNoCalendarEvents));
        }

        var enabledMailAccountIds = orderedAccounts
            .Where(account => account.SyncEmail)
            .Select(account => account.Id)
            .ToHashSet();
        for (var index = Mailboxes.Count - 1; index >= 0; index--)
        {
            if (!enabledMailAccountIds.Contains(Mailboxes[index].Account.Id))
                Mailboxes.RemoveAt(index);
        }

        if (SelectedFolder is { } folder &&
            !enabledMailAccountIds.Contains(folder.AccountId))
        {
            SelectedFolder = null;
            SelectedMessage = null;
            Messages.Clear();
        }
        UpdateSelectedAccountIndicators();
        UpdateSelectedFolderIndicators();
    }

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync()
    {
        if (_services is null || SelectedAccount is null)
            return;

        await SyncMailAccountAsync(SelectedAccount);
    }

    public async Task RefreshAndSyncAccountAsync(long accountId)
    {
        await RefreshAccountsAsync();
        var account = Accounts.FirstOrDefault(item => item.Id == accountId);
        if (account is null)
            return;

        SelectedAccount = account;
        var serviceSyncs = new List<Task>();
        if (account.SyncEmail)
            serviceSyncs.Add(SyncMailAccountAsync(account));
        if (account.SyncContacts)
            serviceSyncs.Add(SyncContactAccountAsync(account));
        if (account.SyncCalendar)
            serviceSyncs.Add(SyncCalendarAccountAsync(account));
        await Task.WhenAll(serviceSyncs);
    }

    private async Task SyncMailAccountAsync(MailAccount syncingAccount)
    {
        if (_services is null)
            return;

        var mailbox = Mailboxes.FirstOrDefault(item => item.Account.Id == syncingAccount.Id);
        if (mailbox?.IsSyncing == true)
            return;
        if (mailbox is not null)
            mailbox.IsSyncing = true;
        IsBusy = true;
        try
        {
            if (!syncingAccount.SyncEmail)
            {
                StatusText =
                    "Email synchronization is disabled for this account";
                return;
            }

            StatusText = $"Syncing mail for {syncingAccount.DisplayLabel}…";
            var result = await _services.MailSync.SyncAccountAsync(
                syncingAccount.Id);
            if (SelectedAccount?.Id == syncingAccount.Id)
            {
                await LoadFoldersAsync(preserveMessageSelection: true);
                if (SelectedFolder?.AccountId == syncingAccount.Id)
                    await LoadMessagesAsync(preserveSelection: true);
            }
            StatusText = result.Warnings.Count == 0
                ? $"Synced {result.MessageCount} messages"
                : $"Synced {result.MessageCount} messages " +
                  $"({result.Warnings.Count} folder warnings)";
            if (SelectedAccount?.Id == syncingAccount.Id)
                UpdateMailboxFolders(syncingAccount.Id, Folders);
            else
                await RefreshMailboxAsync(syncingAccount.Id);
            UpdateWindowTitle();
        }
        catch (Exception exception)
        {
            StatusText = $"Mail sync failed: {exception.Message}";
        }
        finally
        {
            var currentMailbox = Mailboxes.FirstOrDefault(item => item.Account.Id == syncingAccount.Id);
            if (currentMailbox is not null)
                currentMailbox.IsSyncing = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadFoldersAsync(preserveMessageSelection: true);
        if (SelectedFolder is not null)
            await LoadMessagesAsync(preserveSelection: true);
    }

    [RelayCommand]
    private async Task ArchiveSelectedAsync()
    {
        var message = ActionMessage;
        if (_services is null || message is null)
            return;
        var subject = message.SubjectDisplay;
        try
        {
            await _services.MailSync.ArchiveAsync(message.Id);
            await RefreshLocalMailboxAsync();
            StatusText = $"Archived “{subject}”";
        }
        catch (Exception exception)
        {
            StatusText = $"Archive failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        var message = ActionMessage;
        if (_services is null || message is null)
            return;
        var subject = message.SubjectDisplay;
        try
        {
            var deletedCount = await _services.MailSync.DeleteThreadAsync(message);
            await RefreshLocalMailboxAsync();
            StatusText = deletedCount > 1
                ? $"Moved thread “{subject}” ({deletedCount} messages) to Trash"
                : $"Moved “{subject}” to Trash";
        }
        catch (Exception exception)
        {
            StatusText = $"Delete failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private Task MarkSelectedReadAsync() =>
        ActionMessage is not { } message
            ? Task.CompletedTask
            : SetMessageReadLocallyAsync(message, true);

    [RelayCommand]
    private Task MarkSelectedUnreadAsync() =>
        ActionMessage is not { } message
            ? Task.CompletedTask
            : SetMessageReadLocallyAsync(message, false);

    [RelayCommand]
    private async Task MoveSelectedToFolderAsync(MailFolder? destination)
    {
        var message = ActionMessage;
        if (_services is null || message is null || destination is null)
            return;
        await MoveMessageToFolderAsync(message, destination);
    }

    public async Task MoveMessageToFolderAsync(
        MailMessage message,
        MailFolder destination)
    {
        if (_services is null)
            return;
        if (message.AccountId != destination.AccountId)
        {
            StatusText = "Messages can only be moved within their account.";
            return;
        }
        if (message.FolderId == destination.Id)
            return;

        var subject = message.SubjectDisplay;
        try
        {
            await _services.MailSync.MoveAsync(message.Id, destination);
            var row = Messages.FirstOrDefault(item => item.Id == message.Id);
            if (row is not null)
                Messages.Remove(row);
            if (SelectedMessage?.Id == message.Id)
                SelectedMessage = null;
            IsMailFolderEmpty = Messages.Count == 0;
            await LoadFoldersAsync(preserveMessageSelection: true);
            UpdateMailboxFolders(message.AccountId, Folders);
            UpdateWindowTitle();
            StatusText = $"Moved “{subject}” to {destination.DisplayName} locally; syncing…";
        }
        catch (Exception exception)
        {
            StatusText = $"Move failed: {exception.Message}";
        }
    }

    public async Task MoveMessagesToFolderAsync(
        IReadOnlyCollection<MailMessage> messages,
        MailFolder destination)
    {
        if (_services is null)
            return;
        var targets = messages
            .DistinctBy(message => message.Id)
            .Where(message => message.FolderId != destination.Id)
            .ToArray();
        if (targets.Length == 0)
            return;
        if (targets.Any(message => message.AccountId != destination.AccountId))
        {
            StatusText = "Messages can only be moved within their account.";
            return;
        }

        var moved = new List<MailMessage>();
        try
        {
            await _services.MailSync.MoveManyAsync(
                targets.Select(message => message.Id).ToArray(),
                destination);
            moved.AddRange(targets);

            var movedIds = moved.Select(message => message.Id).ToHashSet();
            for (var index = Messages.Count - 1; index >= 0; index--)
            {
                if (movedIds.Contains(Messages[index].Id))
                    Messages.RemoveAt(index);
            }
            if (SelectedMessage is not null &&
                movedIds.Contains(SelectedMessage.Id))
                SelectedMessage = null;
            IsMailFolderEmpty = Messages.Count == 0;
            await LoadFoldersAsync(preserveMessageSelection: true);
            UpdateMailboxFolders(destination.AccountId, Folders);
            UpdateWindowTitle();
            StatusText =
                $"Moved {moved.Count} message{(moved.Count == 1 ? "" : "s")} " +
                $"to {destination.DisplayName} locally; syncingâ€¦";
        }
        catch (Exception exception)
        {
            StatusText = moved.Count == 0
                ? $"Move failed: {exception.Message}"
                : $"Moved {moved.Count} messages; remaining move failed: " +
                  exception.Message;
        }
    }

    public async Task DeleteMessagesAsync(
        IReadOnlyCollection<MailMessage> messages)
    {
        if (_services is null)
            return;
        var targets = messages
            .DistinctBy(message =>
                string.IsNullOrWhiteSpace(message.ThreadKey)
                    ? $"message:{message.Id}"
                    : $"thread:{message.AccountId}:{message.ThreadKey}")
            .ToArray();
        if (targets.Length == 0)
            return;

        try
        {
            var deletedCount =
                await _services.MailSync.DeleteThreadsManyAsync(targets);
            await RefreshLocalMailboxAsync();
            StatusText =
                $"Moved {deletedCount} message{(deletedCount == 1 ? "" : "s")} " +
                "to Trash";
        }
        catch (Exception exception)
        {
            StatusText = $"Delete failed: {exception.Message}";
        }
    }

    public async Task ArchiveMessagesAsync(
        IReadOnlyCollection<MailMessage> messages)
    {
        if (_services is null)
            return;
        var targets = messages
            .DistinctBy(message => message.Id)
            .ToArray();
        if (targets.Length == 0)
            return;

        try
        {
            await _services.MailSync.ArchiveManyAsync(
                targets.Select(message => message.Id).ToArray());
            await RefreshLocalMailboxAsync();
            StatusText =
                $"Archived {targets.Length} message" +
                $"{(targets.Length == 1 ? "" : "s")}";
        }
        catch (Exception exception)
        {
            StatusText = $"Archive failed: {exception.Message}";
        }
    }

    public async Task SetMessagesReadAsync(
        IReadOnlyCollection<MailMessage> messages,
        bool isRead)
    {
        if (_services is null)
            return;
        var targets = messages
            .DistinctBy(message => message.Id)
            .Where(message => message.IsRead != isRead)
            .ToArray();
        if (targets.Length == 0)
            return;

        var previousStates = targets.ToDictionary(
            message => message.Id,
            message => message.IsRead);
        foreach (var message in targets)
            ApplyOptimisticMessageReadState(message, isRead);
        try
        {
            await _services.MailSync.MarkReadManyAsync(
                targets.Select(message => message.Id).ToArray(),
                isRead);
            StatusText =
                $"Marked {targets.Length} messages as " +
                (isRead ? "read" : "unread") +
                " locally; syncingâ€¦";
        }
        catch (Exception exception)
        {
            foreach (var message in targets)
            {
                var current =
                    Messages.FirstOrDefault(item => item.Id == message.Id) ??
                    message;
                if (current.IsRead == isRead)
                {
                    ApplyOptimisticMessageReadState(
                        current,
                        previousStates[message.Id]);
                }
            }
            StatusText = $"Could not update messages: {exception.Message}";
        }
    }

    public async Task SetMessagesTagAsync(
        IReadOnlyCollection<MailMessage> messages,
        string? tag)
    {
        if (_services is null)
            return;
        var targets = messages
            .DistinctBy(message => message.Id)
            .ToArray();
        if (targets.Length == 0)
            return;

        var normalized = string.IsNullOrWhiteSpace(tag)
            ? null
            : tag.Trim().ToLowerInvariant();
        if (normalized is not null &&
            targets.All(message => string.Equals(
                message.Tag,
                normalized,
                StringComparison.OrdinalIgnoreCase)))
            normalized = null;

        try
        {
            await _services.BackgroundJobs.RunAsync(
                $"message-tags:{targets[0].AccountId}",
                token => _services.Database.SetMessagesTagAsync(
                    targets.Select(message => message.Id).ToArray(),
                    normalized,
                    token));
            foreach (var message in targets)
            {
                foreach (var item in Messages
                             .Concat(ConversationMessages)
                             .Concat(SearchResults)
                             .Where(item => item.Id == message.Id)
                             .Distinct())
                    item.Tag = normalized;
            }
            StatusText = normalized is null
                ? $"Removed tags from {targets.Length} messages"
                : $"Tagged {targets.Length} messages";
        }
        catch (Exception exception)
        {
            StatusText = $"Could not update tags: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task SetSelectedMessageTagAsync(string? tag)
    {
        var message = ActionMessage;
        if (_services is null || message is null)
            return;

        var normalized = string.IsNullOrWhiteSpace(tag)
            ? null
            : tag.Trim().ToLowerInvariant();
        if (normalized is not null &&
            string.Equals(
                message.Tag?.Trim(),
                normalized,
                StringComparison.OrdinalIgnoreCase))
        {
            normalized = null;
        }
        try
        {
            await _services.BackgroundJobs.RunAsync(
                $"message-tag:{message.Id}",
                token => _services.Database.SetMessageTagAsync(message.Id, normalized, token));
            foreach (var item in Messages
                         .Concat(ConversationMessages)
                         .Concat(SearchResults)
                         .Where(item => item.Id == message.Id)
                         .Distinct())
                item.Tag = normalized;
            StatusText = normalized is null
                ? "Removed message tag"
                : $"Tagged as {message.TagDisplay}";
        }
        catch (Exception exception)
        {
            StatusText = $"Could not update tag: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task SelectMailboxAccountAsync(MailAccount account)
    {
        IsNavigationTransitionActive = true;
        try
        {
            _suppressAccountContentReload = true;
            _suppressFolderMessageReload = true;
            try
            {
                SelectedAccount = account;
                await LoadFoldersAsync();
            }
            finally
            {
                _suppressFolderMessageReload = false;
                _suppressAccountContentReload = false;
            }

            if (SelectedFolder is not null)
                await LoadMessagesAsync();
        }
        finally
        {
            IsNavigationTransitionActive = false;
        }
    }

    [RelayCommand]
    private async Task SelectMailboxFolderAsync(MailFolder folder)
    {
        IsNavigationTransitionActive = true;
        try
        {
            // In single-pane mode the active folder acts as a "back to list"
            // target. Keep the already loaded rows and close only the message
            // instead of needlessly re-reading the same folder.
            if (!SettingsSplitMailView &&
                SelectedFolder?.Id == folder.Id)
            {
                SelectedMessage = null;
                return;
            }

            _suppressAccountContentReload = true;
            _suppressFolderMessageReload = true;
            try
            {
                SelectedAccount = Accounts.FirstOrDefault(account =>
                    account.Id == folder.AccountId);
                SelectedFolder = folder;
                SelectedMessage = null;
                Messages.Clear();
            }
            finally
            {
                _suppressFolderMessageReload = false;
                _suppressAccountContentReload = false;
            }

            await LoadMessagesAsync();
        }
        finally
        {
            IsNavigationTransitionActive = false;
        }
    }

    [RelayCommand]
    private async Task SyncMailboxAccountAsync(MailAccount account)
    {
        SelectedAccount = account;
        await SyncAsync();
    }

    [RelayCommand]
    private async Task RefreshMailboxFolderAsync(MailFolder folder)
    {
        await SelectMailboxFolderAsync(folder);
        await SyncAsync();
    }

    [RelayCommand]
    private async Task ShowMailboxContactsAsync(MailAccount account)
    {
        SelectedContactAccount = account;
        await ShowContacts();
    }

    partial void OnSelectedAccountChanged(MailAccount? value)
    {
        UpdateSelectedAccountIndicators();
        UpdateAccountSettingsIndicators();
        if (_suppressAccountContentReload || _services is null || value is null)
            return;

        _ = LoadAccountContentAsync();
    }

    partial void OnSelectedContactAccountChanged(MailAccount? value)
    {
        UpdateDavSyncIndicators();
        if (_suppressContactContentReload ||
            _services is null || value is null || !IsContactsSection)
            return;

        SelectedContactAddressBook = null;
        _ = LoadContactsAsync(value);
    }

    partial void OnSelectedContactAddressBookChanged(ContactAddressBook? value)
    {
        if (_suppressContactContentReload ||
            _services is null || !IsContactsSection)
            return;

        _ = LoadContactsAsync(SelectedContactAccount);
    }

    partial void OnSelectedCalendarAccountChanged(MailAccount? value)
    {
        UpdateDavSyncIndicators();
        if (_suppressCalendarContentReload ||
            _services is null || value is null || !IsCalendarSection)
            return;

        _ = LoadCalendarEventsAsync(value);
    }

    private void UpdateAccountSettingsIndicators()
    {
        var selectedId = CurrentSettingsPage == "account" ? SelectedAccount?.Id : null;
        foreach (var item in AccountSettingsItems)
            item.IsActive = item.Account.Id == selectedId;
    }

    partial void OnSelectedFolderChanged(MailFolder? value)
    {
        IsMailFolderEmpty = false;
        UpdateSelectedFolderIndicators();
        if (_suppressFolderMessageReload)
            return;

        if (SelectedMessage?.FolderId != value?.Id)
            SelectedMessage = null;
        Messages.Clear();
        if (_services is null || value is null)
            return;

        _ = LoadMessagesAsync();
    }

    partial void OnSelectedMessageChanged(MailMessage? value)
    {
        _messageBodyLoadCancellation?.Cancel();
        ConversationMessages.Clear();
        SelectedConversationMessage = null;
        OnPropertyChanged(nameof(HasConversation));
        ShowMessageDetails = false;
        HasBlockedRemoteImages = false;
        MessageBodyHtml = null;
        MessageAttachments.Clear();
        OnPropertyChanged(nameof(HasMessageAttachments));
        if (_services is null || value is null)
        {
            IsMessageBodyLoading = false;
            MessageBodyText = "";
            return;
        }

        if (SelectedFolder?.Type?.Equals(
                "drafts",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            _ = OpenLocalDraftAsync(value);
            return;
        }

        IsMessageBodyLoading = true;
        MessageBodyText = "";
        _ = LoadConversationAsync(value);
    }

    private async Task OpenLocalDraftAsync(MailMessage message)
    {
        if (_services is null)
            return;
        var draft = await _services.BackgroundJobs.RunAsync(
            $"local-draft-read:{message.Id}",
            token => _services.Database.GetLocalDraftByMessageIdAsync(
                message.Id,
                token));
        if (draft is null || SelectedMessage?.Id != message.Id)
        {
            if (draft is null && SelectedMessage?.Id == message.Id)
            {
                IsMessageBodyLoading = true;
                _ = LoadConversationAsync(message);
            }
            return;
        }

        SelectedMessage = null;
        IsMessageBodyLoading = false;
        LocalDraftRequested?.Invoke(draft);
    }

    partial void OnSelectedConversationMessageChanged(MailMessage? value)
    {
        NotifyConversationNavigationChanged();
        if (value is null)
            return;

        AllowRemoteImages =
            !SettingsBlockRemoteContent ||
            IsRemoteContentAllowed(value.FromAddress);
        HasBlockedRemoteImages = false;
        MessageBodyHtml = null;
        MessageAttachments.Clear();
        OnPropertyChanged(nameof(HasMessageAttachments));
        _messageBodyLoadCancellation?.Cancel();
        _messageBodyLoadCancellation?.Dispose();
        _messageBodyLoadCancellation =
            new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IsMessageBodyLoading = true;
        _ = LoadMessageBodyAsync(
            value,
            _messageBodyLoadCancellation.Token);
    }

    private bool IsRemoteContentAllowed(string? sender)
    {
        if (string.IsNullOrWhiteSpace(sender))
            return false;
        var normalized = sender.Trim().ToLowerInvariant();
        var domain = normalized.Contains('@') ? normalized[(normalized.LastIndexOf('@') + 1)..] : normalized;
        return RemoteContentAllowlist.Any(entry =>
            normalized.Equals(entry, StringComparison.OrdinalIgnoreCase) ||
            domain.Equals(entry.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateWindowTitle()
    {
        var unread = TotalUnreadCount;
        if (_lastReportedUnreadCount != unread)
        {
            _lastReportedUnreadCount = unread;
            OnPropertyChanged(nameof(TotalUnreadCount));
        }
        WindowTitle = SettingsShowUnreadInTitleBar && unread > 0
            ? $"LlamaMail ({unread})"
            : "LlamaMail";
    }

    [RelayCommand]
    private void LoadRemoteImagesOnce()
    {
        AllowRemoteImages = true;
        HasBlockedRemoteImages = false;
    }

    [RelayCommand]
    private void ToggleMessageDetails() => ShowMessageDetails = !ShowMessageDetails;

    [RelayCommand]
    private async Task AlwaysAllowRemoteImagesForSenderAsync()
    {
        if (ActiveMessage is null)
            return;

        var source = ActiveMessage.FromAddress ?? "";
        var match = Regex.Match(source, @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase);
        var sender = (match.Success ? match.Value : source).Trim().Trim('<', '>').ToLowerInvariant();
        if (!sender.Contains('@'))
        {
            StatusText = "Could not determine the sender address.";
            return;
        }

        if (!RemoteContentAllowlist.Contains(sender, StringComparer.OrdinalIgnoreCase))
            RemoteContentAllowlist.Add(sender);
        await SaveSettingsAsync();
        AllowRemoteImages = true;
        HasBlockedRemoteImages = false;
        StatusText = $"Remote content is now allowed for {sender}.";
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_services is null)
            return;
        if (SelectedFolder is not null)
            _ = LoadMessagesAsync();
    }

    partial void OnContactSearchTextChanged(string value)
    {
        if (_services is not null && IsContactsSection)
            _ = LoadContactsAsync();
    }

    private bool CanSync() => !IsBusy && SelectedAccount is not null;

    private async Task LoadAccountContentAsync()
    {
        if (IsMailSection)
            await LoadFoldersAsync();
        else if (IsContactsSection)
            await LoadContactsAsync(SelectedContactAccount);
        else if (IsCalendarSection)
            await LoadCalendarEventsAsync(SelectedCalendarAccount);
    }

    private async Task LoadFoldersAsync(bool preserveMessageSelection = false)
    {
        if (_services is null || SelectedAccount is null)
            return;

        var accountId = SelectedAccount.Id;
        var selectedFolderId = SelectedFolder?.AccountId == accountId
            ? SelectedFolder.Id
            : (long?)null;
        var folders = await _services.BackgroundJobs.RunAsync(
            $"folders-read:{accountId}",
            token => _services.Database.GetFoldersAsync(accountId, token));

        // The user may have changed accounts or selected a folder while the
        // database read was running. Never let that older read undo their click.
        if (SelectedAccount?.Id != accountId)
            return;
        if (SelectedFolder?.AccountId == accountId)
            selectedFolderId = SelectedFolder.Id;

        ReconcileByKey(Folders, folders, folder => folder.Id);
        var nextFolder = Folders.FirstOrDefault(folder => folder.Id == selectedFolderId) ??
                         Folders.FirstOrDefault(folder => folder.Type == "inbox") ??
                         Folders.FirstOrDefault();
        if (preserveMessageSelection &&
            nextFolder?.Id == selectedFolderId)
        {
            _suppressFolderMessageReload = true;
            try
            {
                SelectedFolder = nextFolder;
            }
            finally
            {
                _suppressFolderMessageReload = false;
            }
        }
        else
        {
            SelectedFolder = nextFolder;
        }
    }

    private async Task RefreshMailboxTreeAsync()
    {
        if (_services is null)
            return;

        var enabledAccounts = Accounts
            .Where(account => account.SyncEmail)
            .ToList();
        var enabledAccountIds = enabledAccounts
            .Select(account => account.Id)
            .ToHashSet();
        for (var index = Mailboxes.Count - 1; index >= 0; index--)
        {
            if (!enabledAccountIds.Contains(Mailboxes[index].Account.Id))
                Mailboxes.RemoveAt(index);
        }

        for (var targetIndex = 0; targetIndex < enabledAccounts.Count; targetIndex++)
        {
            var account = enabledAccounts[targetIndex];
            var folders = await _services.BackgroundJobs.RunAsync(
                $"folders-read:{account.Id}",
                token => _services.Database.GetFoldersAsync(account.Id, token));
            var orderedFolders = ApplyFolderOrder(account.Id, folders);
            var currentIndex = Mailboxes.ToList()
                .FindIndex(mailbox => mailbox.Account.Id == account.Id);
            if (currentIndex < 0)
            {
                Mailboxes.Insert(
                    targetIndex,
                    new AccountMailboxViewModel(
                        account,
                        orderedFolders,
                        _collapsedAccountIds.Contains(account.Id)));
            }
            else
            {
                if (currentIndex != targetIndex)
                    Mailboxes.Move(currentIndex, targetIndex);
                Mailboxes[targetIndex].Update(account, orderedFolders);
            }
        }
        UpdateSelectedAccountIndicators();
        UpdateSelectedFolderIndicators();
    }

    private async Task RefreshMailboxAsync(long accountId)
    {
        if (_services is null)
            return;
        var account = Accounts.FirstOrDefault(item => item.Id == accountId);
        if (account is null || !account.SyncEmail)
            return;
        var folders = await _services.BackgroundJobs.RunAsync(
            $"folders-read:{account.Id}",
            token => _services.Database.GetFoldersAsync(account.Id, token));
        var orderedFolders = ApplyFolderOrder(account.Id, folders);
        var mailbox = Mailboxes.FirstOrDefault(item => item.Account.Id == accountId);
        if (mailbox is null)
        {
            var accountIndex = Accounts
                .Where(item => item.SyncEmail)
                .ToList()
                .IndexOf(account);
            Mailboxes.Insert(
                Math.Clamp(accountIndex, 0, Mailboxes.Count),
                new AccountMailboxViewModel(
                    account,
                    orderedFolders,
                    _collapsedAccountIds.Contains(account.Id)));
        }
        else
        {
            mailbox.Update(account, orderedFolders);
        }
        UpdateSelectedAccountIndicators();
        UpdateSelectedFolderIndicators();
    }

    private void UpdateMailboxFolders(long accountId, IEnumerable<MailFolder> folders)
    {
        var mailbox = Mailboxes.FirstOrDefault(item => item.Account.Id == accountId);
        var account = Accounts.FirstOrDefault(item => item.Id == accountId);
        if (mailbox is null || account is null)
            return;
        mailbox.Update(account, ApplyFolderOrder(accountId, folders.ToList()));
        UpdateSelectedFolderIndicators();
    }

    private void UpdateSelectedAccountIndicators()
    {
        var selectedAccountId = SelectedAccount?.Id;
        foreach (var mailbox in Mailboxes)
            mailbox.IsSelected = mailbox.Account.Id == selectedAccountId;
    }

    [RelayCommand]
    private async Task ToggleMailboxAccountAsync(AccountMailboxViewModel? mailbox)
    {
        if (mailbox is null)
            return;
        mailbox.IsCollapsed = !mailbox.IsCollapsed;
        if (mailbox.IsCollapsed)
            _collapsedAccountIds.Add(mailbox.Account.Id);
        else
            _collapsedAccountIds.Remove(mailbox.Account.Id);
        await PersistNavigationSettingsAsync();
    }

    public async Task ReorderAccountsAsync(
        long sourceAccountId,
        long targetAccountId,
        bool placeAfter = false)
    {
        var sourceIndex = Mailboxes.ToList().FindIndex(item => item.Account.Id == sourceAccountId);
        var targetIndex = Mailboxes.ToList().FindIndex(item => item.Account.Id == targetAccountId);
        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex)
            return;
        var destinationIndex = targetIndex + (placeAfter ? 1 : 0);
        if (sourceIndex < destinationIndex)
            destinationIndex--;
        destinationIndex = Math.Clamp(destinationIndex, 0, Mailboxes.Count - 1);
        if (sourceIndex == destinationIndex)
            return;
        Mailboxes.Move(sourceIndex, destinationIndex);
        var accountSourceIndex = Accounts.ToList().FindIndex(item => item.Id == sourceAccountId);
        var accountTargetIndex = Accounts.ToList().FindIndex(item => item.Id == targetAccountId);
        if (accountSourceIndex >= 0 && accountTargetIndex >= 0)
        {
            var accountDestinationIndex =
                accountTargetIndex + (placeAfter ? 1 : 0);
            if (accountSourceIndex < accountDestinationIndex)
                accountDestinationIndex--;
            accountDestinationIndex = Math.Clamp(
                accountDestinationIndex,
                0,
                Accounts.Count - 1);
            if (accountSourceIndex != accountDestinationIndex)
                Accounts.Move(accountSourceIndex, accountDestinationIndex);
        }
        _accountOrder = Mailboxes.Select(item => item.Account.Id).ToList();
        await PersistNavigationSettingsAsync();
    }

    public async Task ReorderFoldersAsync(
        long accountId,
        long sourceFolderId,
        long targetFolderId,
        bool placeAfter = false)
    {
        var mailbox = Mailboxes.FirstOrDefault(item => item.Account.Id == accountId);
        if (mailbox is null)
            return;
        var source = mailbox.FolderEntries.FirstOrDefault(item => item.Folder?.Id == sourceFolderId);
        var target = mailbox.FolderEntries.FirstOrDefault(item => item.Folder?.Id == targetFolderId);
        if (source is null || target is null || source == target)
            return;
        if (source.Folder is null ||
            target.Folder is null ||
            source.Folder.IsProtected != target.Folder.IsProtected)
            return;
        var sourceIndex = mailbox.FolderEntries.IndexOf(source);
        var targetIndex = mailbox.FolderEntries.IndexOf(target);
        var destinationIndex = targetIndex + (placeAfter ? 1 : 0);
        if (sourceIndex < destinationIndex)
            destinationIndex--;
        destinationIndex = Math.Clamp(
            destinationIndex,
            0,
            mailbox.FolderEntries.Count - 1);
        if (sourceIndex == destinationIndex)
            return;
        mailbox.FolderEntries.Move(sourceIndex, destinationIndex);
        mailbox.UpdateTreeEndpoint();
        _folderOrder[accountId] = mailbox.FolderEntries
            .Where(entry => entry.Folder is not null)
            .Select(entry => entry.Folder!.Id)
            .ToList();
        await PersistNavigationSettingsAsync();
    }

    private IReadOnlyList<MailFolder> ApplyFolderOrder(
        long accountId,
        IReadOnlyList<MailFolder> folders)
    {
        if (!_folderOrder.TryGetValue(accountId, out var order))
            return folders;
        return folders
            .OrderBy(folder =>
            {
                var index = order.IndexOf(folder.Id);
                return index < 0 ? int.MaxValue : index;
            })
            .ThenBy(folder => folder.DisplayName)
            .ToList();
    }

    private Task PersistNavigationSettingsAsync()
    {
        if (_services is null)
            return Task.CompletedTask;
        var current = _services.Settings.Current;
        return _services.Settings.SaveAsync(current with
        {
            CollapsedAccountIds = _collapsedAccountIds.ToArray(),
            AccountOrder = _accountOrder.ToArray(),
            FolderOrder = _folderOrder.ToDictionary(
                pair => pair.Key.ToString(),
                pair => (IReadOnlyList<long>)pair.Value.ToArray())
        });
    }

    private void UpdateSelectedFolderIndicators()
    {
        var selectedFolderId = SelectedFolder?.Id;
        foreach (var entry in Mailboxes.SelectMany(mailbox => mailbox.FolderEntries))
            entry.IsSelected = entry.Folder?.Id == selectedFolderId;
    }

    private async Task LoadMessagesAsync(bool preserveSelection = false)
    {
        if (_services is null || SelectedFolder is null)
            return;

        StatusText = $"Loading {SelectedFolder.DisplayName}…";
        var folderId = SelectedFolder.Id;
        var selectedMessageId = preserveSelection && SelectedMessage?.FolderId == folderId
            ? SelectedMessage.Id
            : (long?)null;
        var query = SearchText;
        var messages = await _services.BackgroundJobs.RunAsync(
            $"messages-read:{folderId}",
            token => _services.Database.GetMessagesAsync(folderId, query, cancellationToken: token));
        if (SelectedFolder?.Id != folderId)
            return;
        var sortedMessages = SortMessages(messages);
        ReconcileByKey(Messages, sortedMessages, message => message.Id);
        IsMailFolderEmpty = sortedMessages.Count == 0;
        var nextSelection = selectedMessageId is null
            ? null
            : Messages.FirstOrDefault(message => message.Id == selectedMessageId);
        IsAutomaticallySelectingMessage = false;
        try
        {
            SelectedMessage = nextSelection;
        }
        finally
        {
            IsAutomaticallySelectingMessage = false;
        }
        StatusText = $"{sortedMessages.Count} messages";
    }

    public bool IsMailTableColumnVisible(string key) => _mailTableColumns.Contains(key);

    public async Task SetMailTableColumnVisibilityAsync(string key, bool isVisible)
    {
        if (!ValidMailTableColumns.Contains(key) ||
            isVisible == _mailTableColumns.Contains(key))
            return;
        if (!isVisible && _mailTableColumns.Count == 1)
            return;

        if (isVisible)
            _mailTableColumns.Add(key);
        else
            _mailTableColumns.Remove(key);
        OnPropertyChanged(nameof(MailTableColumns));
        await PersistMailTableSettingsAsync();
    }

    public async Task ToggleMailTableColumnAsync(string key)
    {
        await SetMailTableColumnVisibilityAsync(
            key,
            !_mailTableColumns.Contains(key));
    }

    public async Task ReorderMailTableColumnAsync(string source, string target)
    {
        var sourceIndex = _mailTableColumns.IndexOf(source);
        var targetIndex = _mailTableColumns.IndexOf(target);
        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex)
            return;
        _mailTableColumns.RemoveAt(sourceIndex);
        _mailTableColumns.Insert(targetIndex, source);
        OnPropertyChanged(nameof(MailTableColumns));
        await PersistMailTableSettingsAsync();
    }

    public async Task ResetMailTableColumnsAsync()
    {
        _mailTableColumns = [.. DefaultMailTableColumns];
        OnPropertyChanged(nameof(MailTableColumns));
        await PersistMailTableSettingsAsync();
    }

    public async Task SortMailTableAsync(string key)
    {
        if (!ValidMailTableColumns.Contains(key))
            return;
        if (_mailTableSortColumn == key)
            _mailTableSortDescending = !_mailTableSortDescending;
        else
        {
            _mailTableSortColumn = key;
            _mailTableSortDescending = key == "date";
        }
        OnPropertyChanged(nameof(MailTableSortColumn));
        OnPropertyChanged(nameof(MailTableSortDescending));
        ResortVisibleMessages();
        await PersistMailTableSettingsAsync();
    }

    private IReadOnlyList<MailMessage> SortMessages(IEnumerable<MailMessage> source)
    {
        if (IsSideMailView)
        {
            return source
                .OrderByDescending(message => message.ReceivedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(message => message.Id)
                .ToList();
        }

        Func<MailMessage, object?> selector = _mailTableSortColumn switch
        {
            "subject" => message => message.Subject ?? "",
            "from" => message => message.SenderDisplay,
            "recipient" => message => message.ToAddress ?? "",
            "read_status" => message => message.IsRead,
            "flagged" => message => message.IsFlagged,
            "size" => message => message.Size ?? 0,
            _ => message => message.ReceivedAt ?? DateTimeOffset.MinValue
        };
        return (_mailTableSortDescending
                ? source.OrderByDescending(selector)
                : source.OrderBy(selector))
            .ThenByDescending(message => message.ReceivedAt)
            .ToList();
    }

    private void ResortVisibleMessages()
    {
        if (Messages.Count == 0)
            return;

        var selectedId = SelectedMessage?.Id;
        var sorted = SortMessages(Messages);
        ReconcileByKey(Messages, sorted, message => message.Id);
        SelectedMessage = selectedId is null
            ? null
            : Messages.FirstOrDefault(message => message.Id == selectedId);
    }

    private Task PersistMailTableSettingsAsync()
    {
        if (_services is null)
            return Task.CompletedTask;
        var current = _services.Settings.Current;
        return _services.Settings.SaveAsync(current with
        {
            MailTableColumns = _mailTableColumns.ToArray(),
            MailTableSortColumn = _mailTableSortColumn,
            MailTableSortDescending = _mailTableSortDescending
        });
    }

    private async Task LoadConversationAsync(MailMessage selectedMessage)
    {
        if (_services is null)
            return;

        var messages = string.IsNullOrWhiteSpace(selectedMessage.ThreadKey)
            ? [selectedMessage]
            : await _services.BackgroundJobs.RunAsync(
                $"thread-read:{selectedMessage.AccountId}:{selectedMessage.ThreadKey}",
                token => _services.Database.GetThreadMessagesAsync(
                    selectedMessage.AccountId,
                    selectedMessage.ThreadKey,
                    token));
        if (SelectedMessage?.Id != selectedMessage.Id)
            return;

        ReconcileByKey(ConversationMessages, messages, message => message.Id);
        OnPropertyChanged(nameof(HasConversation));
        NotifyConversationNavigationChanged();
        SelectedConversationMessage =
            ConversationMessages.FirstOrDefault(message => message.Id == selectedMessage.Id) ??
            ConversationMessages.LastOrDefault() ??
            selectedMessage;
    }

    public void SelectAdjacentConversationMessage(int offset)
    {
        if (SelectedConversationMessage is null || offset == 0)
            return;
        var currentIndex = ConversationMessages.IndexOf(SelectedConversationMessage);
        if (currentIndex < 0)
            return;
        var nextIndex = Math.Clamp(
            currentIndex + Math.Sign(offset),
            0,
            ConversationMessages.Count - 1);
        if (nextIndex != currentIndex)
            SelectedConversationMessage = ConversationMessages[nextIndex];
    }

    private void NotifyConversationNavigationChanged()
    {
        OnPropertyChanged(nameof(ConversationPositionDisplay));
        OnPropertyChanged(nameof(CanSelectPreviousConversationMessage));
        OnPropertyChanged(nameof(CanSelectNextConversationMessage));
    }

    private async Task LoadMessageBodyAsync(
        MailMessage message,
        CancellationToken cancellationToken)
    {
        if (_services is null)
            return;

        try
        {
            var body = await _services.MailSync.GetMessageBodyAsync(
                message.Id,
                cancellationToken);
            if (SelectedConversationMessage?.Id != message.Id)
                return;
            MessageBodyText = body.TextContent ?? "(This message has no plain-text content.)";
            MessageBodyHtml = body.HtmlContent;
            ReconcileByKey(
                MessageAttachments,
                body.Attachments,
                attachment =>
                    $"{attachment.Id}:{attachment.PartIndex}:{attachment.FileName}");
            OnPropertyChanged(nameof(HasMessageAttachments));
            HasBlockedRemoteImages =
                !AllowRemoteImages &&
                !string.IsNullOrWhiteSpace(body.HtmlContent) &&
                (Regex.IsMatch(
                     body.HtmlContent,
                     """<(img|source)\b[^>]*\b(src|srcset)\s*=\s*["']?[^"']*https?://""",
                     RegexOptions.IgnoreCase) ||
                 Regex.IsMatch(
                     body.HtmlContent,
                     """url\(\s*["']?\s*https?://""",
                     RegexOptions.IgnoreCase));
            if (!message.IsRead)
                await SetMessageReadLocallyAsync(message, true);
        }
        catch (OperationCanceledException)
        {
            if (SelectedConversationMessage?.Id != message.Id)
                return;

            MessageBodyHtml = null;
            MessageAttachments.Clear();
            OnPropertyChanged(nameof(HasMessageAttachments));
            HasBlockedRemoteImages = false;
            MessageBodyText =
                "This message took too long to load. Select it again to retry.";
        }
        catch (Exception exception)
        {
            if (SelectedConversationMessage?.Id != message.Id)
                return;
            MessageBodyHtml = null;
            MessageAttachments.Clear();
            OnPropertyChanged(nameof(HasMessageAttachments));
            HasBlockedRemoteImages = false;
            MessageBodyText = $"Could not load this message.\n\n{exception.Message}";
        }
        finally
        {
            if (SelectedConversationMessage?.Id == message.Id)
                IsMessageBodyLoading = false;
        }
    }

    private async Task LoadContactsAsync(MailAccount? requestedAccount = null)
    {
        var account = requestedAccount ?? SelectedContactAccount;
        if (_services is null || account is null)
            return;

        var accountId = account.Id;
        var query = ContactSearchText;
        var requestedBookUrl = SelectedContactAccount?.Id == accountId
            ? SelectedContactAddressBook?.Url
            : null;
        var selectedContactId = SelectedContact?.AccountId == accountId
            ? SelectedContact.Id
            : (long?)null;
        IsContactLoading = true;
        ContactError = "";
        OnPropertyChanged(nameof(HasContactError));
        try
        {
            var addressBooksTask = _services.BackgroundJobs.RunAsync(
                $"contact-books-read:{accountId}",
                token => _services.Database.GetContactAddressBooksAsync(accountId, token));
            var contactsTask = _services.BackgroundJobs.RunAsync(
                $"contacts-read:{accountId}",
                token => _services.Database.GetContactsAsync(
                    accountId,
                    query,
                    requestedBookUrl,
                    token));
            await Task.WhenAll(addressBooksTask, contactsTask);

            if (SelectedContactAccount?.Id != accountId && IsContactsSection)
                return;

            _suppressContactContentReload = true;
            try
            {
                ReconcileByKey(
                    ContactAddressBooks,
                    addressBooksTask.Result.Prepend(
                        new ContactAddressBook(
                            accountId,
                            "",
                            "All address books")),
                    book => book.Url);
                SelectedContactAddressBook = requestedBookUrl is null
                    ? ContactAddressBooks.FirstOrDefault()
                    : ContactAddressBooks.FirstOrDefault(book =>
                        book.Url.Equals(
                            requestedBookUrl,
                            StringComparison.OrdinalIgnoreCase))
                      ?? ContactAddressBooks.FirstOrDefault();
                ReconcileByKey(Contacts, contactsTask.Result, contact => contact.Id);
                SelectedContact = Contacts.FirstOrDefault(contact => contact.Id == selectedContactId);
            }
            finally
            {
                _suppressContactContentReload = false;
            }

            OnPropertyChanged(nameof(HasContacts));
            OnPropertyChanged(nameof(HasNoContacts));
            StatusText = $"{Contacts.Count} contacts";
        }
        catch (Exception exception)
        {
            ContactError = exception.Message;
            OnPropertyChanged(nameof(HasContactError));
            StatusText = $"Could not load contacts: {exception.Message}";
        }
        finally
        {
            IsContactLoading = false;
        }
    }

    private async Task LoadCalendarEventsAsync(MailAccount? requestedAccount = null)
    {
        var account = requestedAccount ?? SelectedCalendarAccount;
        if (_services is null || account is null)
            return;

        var accountId = account.Id;
        var selectedEventId = SelectedCalendarEvent?.AccountId == accountId
            ? SelectedCalendarEvent.Id
            : (long?)null;
        var events = await _services.BackgroundJobs.RunAsync(
            $"calendar-read:{accountId}",
            token => _services.Database.GetCalendarEventsAsync(
                accountId,
                DateTimeOffset.UtcNow.AddYears(-1),
                DateTimeOffset.UtcNow.AddYears(2),
                token));
        if (SelectedCalendarAccount?.Id != accountId && IsCalendarSection)
            return;

        ReconcileByKey(CalendarEvents, events, calendarEvent => calendarEvent.Id);
        SelectedCalendarEvent =
            CalendarEvents.FirstOrDefault(calendarEvent => calendarEvent.Id == selectedEventId);
        RebuildCalendarDays();
        OnPropertyChanged(nameof(HasCalendarEvents));
        OnPropertyChanged(nameof(HasNoCalendarEvents));
        StatusText = $"{events.Count} calendar events";
    }

    [RelayCommand]
    private void ShowPreviousCalendarPeriod() =>
        CalendarDisplayDate = IsCalendarMonthView
            ? CalendarDisplayDate.AddMonths(-1)
            : CalendarDisplayDate.AddDays(-7);

    [RelayCommand]
    private void ShowNextCalendarPeriod() =>
        CalendarDisplayDate = IsCalendarMonthView
            ? CalendarDisplayDate.AddMonths(1)
            : CalendarDisplayDate.AddDays(7);

    [RelayCommand]
    private void ShowCurrentCalendarPeriod() =>
        CalendarDisplayDate = IsCalendarMonthView
            ? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)
            : DateTime.Today;

    [RelayCommand]
    private void SelectCalendarEvent(CalendarEvent calendarEvent) =>
        SelectedCalendarEvent = calendarEvent;

    [RelayCommand]
    private void CloseCalendarEventDetails() =>
        SelectedCalendarEvent = null;

    [RelayCommand]
    private void SelectCalendarView(string view)
    {
        var nextView =
            view.Equals("list", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (nextView == CalendarViewModeIndex)
            return;

        var displayedMonth = new DateTime(
            CalendarDisplayDate.Year,
            CalendarDisplayDate.Month,
            1);

        if (nextView == 1)
        {
            var currentMonth = new DateTime(
                DateTime.Today.Year,
                DateTime.Today.Month,
                1);
            // Keep the month as the stable destination. Current month opens on
            // today's week; every other month opens on its first week.
            CalendarDisplayDate = displayedMonth == currentMonth
                ? DateTime.Today
                : displayedMonth;
            CalendarViewModeIndex = nextView;
        }
        else
        {
            // Switch the visual first so the week view never flashes another
            // week while normalizing the month anchor.
            CalendarViewModeIndex = nextView;
            CalendarDisplayDate = displayedMonth;
        }
    }

    private void RebuildCalendarDays()
    {
        var monthStart = new DateTime(
            CalendarDisplayDate.Year,
            CalendarDisplayDate.Month,
            1);
        var offsetFromMonday =
            ((int)monthStart.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var gridStart = monthStart.AddDays(-offsetFromMonday);
        var days = Enumerable.Range(0, 42)
            .Select(index =>
            {
                var date = gridStart.AddDays(index);
                var events = CalendarEvents
                    .Where(calendarEvent =>
                    {
                        var start = calendarEvent.StartsAt.LocalDateTime.Date;
                        var end = calendarEvent.EndsAt > calendarEvent.StartsAt
                            ? calendarEvent.EndsAt.LocalDateTime.AddTicks(-1).Date
                            : calendarEvent.EndsAt.LocalDateTime.Date;
                        return date >= start && date <= end;
                    })
                    .OrderBy(calendarEvent => calendarEvent.StartsAt)
                    .ToList();
                return new CalendarDayViewModel(
                    date,
                    date.Month == monthStart.Month,
                    date == DateTime.Today,
                    events);
            })
            .ToList();
        ReconcileByKey(CalendarDays, days, day => day.Date);
        RebuildCalendarWeek();
    }

    private void RebuildCalendarWeek()
    {
        const double hourHeight = 56;
        var weekStart = StartOfWeek(CalendarDisplayDate);
        var weekDays = Enumerable.Range(0, 7)
            .Select(index =>
            {
                var date = weekStart.AddDays(index);
                var dayStart = new DateTimeOffset(
                    date,
                    TimeZoneInfo.Local.GetUtcOffset(date));
                var dayEnd = dayStart.AddDays(1);
                var events = CalendarEvents
                    .Where(calendarEvent =>
                        calendarEvent.StartsAt < dayEnd &&
                        calendarEvent.EndsAt > dayStart)
                    .OrderBy(calendarEvent => calendarEvent.StartsAt)
                    .Select(calendarEvent =>
                    {
                        var visibleStart = calendarEvent.StartsAt < dayStart
                            ? dayStart
                            : calendarEvent.StartsAt;
                        var visibleEnd = calendarEvent.EndsAt > dayEnd
                            ? dayEnd
                            : calendarEvent.EndsAt;
                        var top = visibleStart.LocalDateTime.TimeOfDay.TotalHours * hourHeight;
                        var height = Math.Max(
                            24,
                            (visibleEnd - visibleStart).TotalHours * hourHeight);
                        return new CalendarWeekEventViewModel(
                            calendarEvent,
                            top,
                            height);
                    })
                    .ToArray();
                return new CalendarWeekDayViewModel(
                    date,
                    date == DateTime.Today,
                    events);
            })
            .ToList();
        ReconcileByKey(CalendarWeekDays, weekDays, day => day.Date);
    }

    private static DateTime StartOfWeek(DateTime date)
    {
        var offset =
            ((int)date.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return date.Date.AddDays(-offset);
    }

    private async Task SetMessageReadLocallyAsync(MailMessage message, bool isRead)
    {
        if (_services is null)
            return;

        var current = Messages.FirstOrDefault(item => item.Id == message.Id) ?? message;
        if (current.IsRead == isRead)
            return;

        var previousIsRead = current.IsRead;
        ApplyOptimisticMessageReadState(current, isRead);
        StatusText = isRead
            ? "Marked as read locally; syncing…"
            : "Marked as unread locally; syncing…";

        try
        {
            await _services.MailSync.MarkReadAsync(message.Id, isRead);
        }
        catch (Exception exception)
        {
            var latest = Messages.FirstOrDefault(item => item.Id == message.Id);
            if (latest?.IsRead == isRead)
                ApplyOptimisticMessageReadState(latest, previousIsRead);
            StatusText = $"Could not update message: {exception.Message}";
        }
    }

    private void ApplyOptimisticMessageReadState(MailMessage message, bool isRead)
    {
        if (message.IsRead == isRead)
            return;

        foreach (var item in Messages
                     .Concat(ConversationMessages)
                     .Concat(SearchResults)
                     .Append(message)
                     .Where(item => item.Id == message.Id)
                     .Distinct())
            item.IsRead = isRead;

        var unreadDelta = isRead ? -1 : 1;
        MailFolder? updatedFolder = null;
        var folderIndex = Folders.ToList().FindIndex(folder => folder.Id == message.FolderId);
        if (folderIndex >= 0)
        {
            var folder = Folders[folderIndex];
            folder.UnreadCount =
                Math.Max(0, folder.UnreadCount + unreadDelta);
            updatedFolder = folder;
        }

        var mailbox = Mailboxes.FirstOrDefault(item =>
            item.Account.Id == message.AccountId);
        mailbox?.ApplyUnreadDelta(
            message.FolderId,
            unreadDelta,
            updatedFolder);
        UpdateWindowTitle();
    }

    private async Task RefreshLocalMailboxAsync()
    {
        await LoadFoldersAsync(preserveMessageSelection: true);
        await LoadMessagesAsync(preserveSelection: true);
        if (SelectedAccount is not null)
            UpdateMailboxFolders(SelectedAccount.Id, Folders);
        UpdateWindowTitle();
    }

    private void OnMailMutationCompleted(object? sender, MailMutationResult result)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (result.RequiresMailboxRefresh &&
                SelectedAccount?.Id == result.AccountId)
                await RefreshLocalMailboxAsync();
            StatusText = result.Succeeded
                ? $"{result.Action} confirmed by server"
                : $"{result.Action} is still local; server sync failed: {result.Error}";
        });
    }

    private void OnBackgroundContactSynchronized(ContactSyncResult result)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (IsContactsSection &&
                SelectedContactAccount?.Id == result.AccountId)
                await LoadContactsAsync(SelectedContactAccount);
            StatusText =
                $"Background contact sync: {result.ContactCount} contacts";
        });
    }

    private void OnLocalDraftChanged(long accountId)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await RefreshAccountMailboxAsync(accountId);
            if (SelectedFolder?.AccountId == accountId &&
                SelectedFolder.Type?.Equals(
                    "drafts",
                    StringComparison.OrdinalIgnoreCase) == true)
                await LoadMessagesAsync();
        });
    }

    private void OnBackgroundCalendarSynchronized(CalendarSyncResult result)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (IsCalendarSection &&
                SelectedCalendarAccount?.Id == result.AccountId)
                await LoadCalendarEventsAsync(SelectedCalendarAccount);
            StatusText =
                $"Background calendar sync: {result.EventCount} events";
        });
    }

    private void OnBackgroundDavFailed(
        string module,
        long accountId,
        Exception exception)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var selectedAccountId = module.Equals(
                "carddav",
                StringComparison.OrdinalIgnoreCase)
                ? SelectedContactAccount?.Id
                : SelectedCalendarAccount?.Id;
            if (selectedAccountId == accountId)
                StatusText =
                    $"{module.ToUpperInvariant()} background sync failed: " +
                    exception.Message;
        });
    }

    private void OnBackgroundMailSynchronized(
        object? sender,
        BackgroundMailSyncEvent result)
    {
        Dispatcher.UIThread.Post(() =>
            _ = ApplyBackgroundMailSyncAsync(result));
    }

    private async Task ApplyBackgroundMailSyncAsync(
        BackgroundMailSyncEvent result)
    {
        try
        {
            if (SelectedAccount?.Id == result.AccountId)
            {
                await LoadFoldersAsync(preserveMessageSelection: true);
                if (SelectedFolder?.AccountId == result.AccountId)
                    await LoadMessagesAsync(preserveSelection: true);
                if (SelectedAccount is not null)
                    UpdateMailboxFolders(result.AccountId, Folders);
            }
            else
            {
                await RefreshMailboxAsync(result.AccountId);
            }

            UpdateWindowTitle();
            if (result.NewMessages.Count > 0)
                ShowNewMailNotification(result.NewMessages);
            StatusText = result.NewMessages.Count switch
            {
                0 => $"Background mail sync complete ({result.Reason})",
                1 => "1 new message",
                _ => $"{result.NewMessages.Count} new messages"
            };
        }
        catch (Exception exception)
        {
            StatusText = $"Could not refresh background mail: {exception.Message}";
        }
    }

    private void ShowNewMailNotification(
        IReadOnlyList<MailMessage> newMessages)
    {
        if (newMessages.Count == 0)
            return;

        try
        {
            var newest = newMessages[^1];
#if WINDOWS
            var icon = CreateWindowsNotificationIcon();
            var clickHandled = 0;
            icon.BalloonTipClicked += (_, _) =>
            {
                if (Interlocked.Exchange(ref clickHandled, 1) != 0)
                    return;
                Dispatcher.UIThread.Post(() =>
                    RaiseNotificationMessageRequested(newest));
            };
            icon.ShowBalloonTip(
                10000,
                newMessages.Count == 1
                    ? newest.SenderDisplay
                    : $"{newMessages.Count} new messages",
                newMessages.Count == 1
                    ? newest.SubjectDisplay
                    : $"Latest: {newest.SubjectDisplay}",
                System.Windows.Forms.ToolTipIcon.None);
            _ = DisposeNotificationIconAsync(icon, 30000);
#else
            PlatformNotificationService.Show(
                newMessages.Count == 1
                    ? newest.SenderDisplay
                    : $"{newMessages.Count} new messages",
                newMessages.Count == 1
                    ? newest.SubjectDisplay
                    : $"Latest: {newest.SubjectDisplay}");
#endif
        }
        catch (Exception exception)
        {
            _services?.Logs.Write(
                "APP",
                "warn",
                "new-mail-notification",
                exception.Message);
        }
    }

    private void OnSyncProgressChanged(object? sender, MailSyncProgress progress)
    {
        var text = string.IsNullOrWhiteSpace(progress.Detail)
            ? progress.Stage
            : $"{progress.Stage}: {progress.Detail}";
        if (Dispatcher.UIThread.CheckAccess())
            StatusText = text;
        else
            Dispatcher.UIThread.Post(() => StatusText = text);
    }

    private sealed record AccountSettingsSnapshot(
        long AccountId,
        string DisplayName,
        string IncomingHost,
        int IncomingPort,
        string SmtpHost,
        int SmtpPort,
        string CardDavUrl,
        string CalDavUrl,
        bool SyncEmail,
        bool SyncContacts,
        bool SyncCalendar,
        int SyncIntervalMinutes,
        int SyncLookbackMonths,
        string ReplyTo,
        string Organization,
        string SignatureText,
        bool SignatureIsHtml,
        bool AttachVCard);

    private static void ReconcileByKey<TItem, TKey>(
        ObservableCollection<TItem> target,
        IEnumerable<TItem> source,
        Func<TItem, TKey> keySelector)
        where TKey : notnull
    {
        var desired = source.ToList();
        var desiredKeys = desired.Select(keySelector).ToHashSet();

        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!desiredKeys.Contains(keySelector(target[index])))
                target.RemoveAt(index);
        }

        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var desiredItem = desired[targetIndex];
            var desiredKey = keySelector(desiredItem);
            var currentIndex = -1;
            for (var index = targetIndex; index < target.Count; index++)
            {
                if (EqualityComparer<TKey>.Default.Equals(
                        keySelector(target[index]),
                        desiredKey))
                {
                    currentIndex = index;
                    break;
                }
            }

            if (currentIndex < 0)
            {
                target.Insert(targetIndex, desiredItem);
                continue;
            }
            if (currentIndex != targetIndex)
                target.Move(currentIndex, targetIndex);
            var currentItem = target[targetIndex];
            if (currentItem is IUiEntity<TItem> observableEntity)
                observableEntity.UpdateFrom(desiredItem);
            else if (!EqualityComparer<TItem>.Default.Equals(
                         currentItem,
                         desiredItem))
                target[targetIndex] = desiredItem;
        }
    }
}

public sealed class CalendarDayViewModel :
    ObservableObject, IUiEntity<CalendarDayViewModel>
{
    public CalendarDayViewModel(
        DateTime date,
        bool isCurrentMonth,
        bool isToday,
        IReadOnlyList<CalendarEvent> events)
    {
        Date = date;
        IsCurrentMonth = isCurrentMonth;
        IsToday = isToday;
        Events = events;
        foreach (var calendarEvent in events.Take(3))
            VisibleEvents.Add(calendarEvent);
    }

    public DateTime Date { get; }
    public bool IsCurrentMonth { get; private set; }
    public bool IsToday { get; private set; }
    public IReadOnlyList<CalendarEvent> Events { get; private set; }
    public ObservableCollection<CalendarEvent> VisibleEvents { get; } = [];
    public string DayNumber => Date.Day.ToString();
    public int HiddenEventCount => Math.Max(0, Events.Count - VisibleEvents.Count);
    public bool HasHiddenEvents => HiddenEventCount > 0;
    public string HiddenEventText => $"+{HiddenEventCount} more";

    public void UpdateFrom(CalendarDayViewModel source)
    {
        IsCurrentMonth = source.IsCurrentMonth;
        IsToday = source.IsToday;
        Events = source.Events;
        ReconcileCalendarEvents(VisibleEvents, source.VisibleEvents);
        OnPropertyChanged(nameof(IsCurrentMonth));
        OnPropertyChanged(nameof(IsToday));
        OnPropertyChanged(nameof(HiddenEventCount));
        OnPropertyChanged(nameof(HasHiddenEvents));
        OnPropertyChanged(nameof(HiddenEventText));
    }

    private static void ReconcileCalendarEvents(
        ObservableCollection<CalendarEvent> target,
        IEnumerable<CalendarEvent> source)
    {
        var desired = source.ToList();
        for (var index = target.Count - 1; index >= 0; index--)
            if (desired.All(item => item.Id != target[index].Id))
                target.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            var current = target.ToList().FindIndex(item =>
                item.Id == desired[index].Id);
            if (current < 0)
                target.Insert(index, desired[index]);
            else if (current != index)
                target.Move(current, index);
        }
    }
}

public sealed class CalendarWeekDayViewModel :
    ObservableObject, IUiEntity<CalendarWeekDayViewModel>
{
    public CalendarWeekDayViewModel(
        DateTime date,
        bool isToday,
        IReadOnlyList<CalendarWeekEventViewModel> events)
    {
        Date = date;
        IsToday = isToday;
        foreach (var calendarEvent in events)
            Events.Add(calendarEvent);
    }

    public DateTime Date { get; }
    public bool IsToday { get; private set; }
    public ObservableCollection<CalendarWeekEventViewModel> Events { get; } = [];
    public string DayName =>
        Date.ToString("ddd", CultureInfo.CurrentCulture)
            .ToUpper(CultureInfo.CurrentCulture);
    public string DayNumber => Date.Day.ToString();

    public void UpdateFrom(CalendarWeekDayViewModel source)
    {
        IsToday = source.IsToday;
        OnPropertyChanged(nameof(IsToday));
        var desired = source.Events.ToList();
        for (var index = Events.Count - 1; index >= 0; index--)
            if (desired.All(item => item.Event.Id != Events[index].Event.Id))
                Events.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            var current = Events.ToList().FindIndex(item =>
                item.Event.Id == desired[index].Event.Id);
            if (current < 0)
                Events.Insert(index, desired[index]);
            else
            {
                if (current != index)
                    Events.Move(current, index);
                Events[index].UpdateFrom(desired[index]);
            }
        }
    }
}

public sealed partial class CalendarWeekEventViewModel :
    ObservableObject, IUiEntity<CalendarWeekEventViewModel>
{
    public CalendarWeekEventViewModel(
        CalendarEvent calendarEvent,
        double top,
        double height)
    {
        Event = calendarEvent;
        _top = top;
        _height = height;
    }
    public CalendarEvent Event { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Margin))]
    private double _top;
    [ObservableProperty] private double _height;
    public Thickness Margin => new(3, Top, 3, 0);
    public string Summary => Event.Summary;
    public string TimeDisplay => Event.TimeDisplay;
    public string CalendarName => Event.CalendarName;
    public void UpdateFrom(CalendarWeekEventViewModel source)
    {
        if (!ReferenceEquals(Event, source.Event))
            Event.UpdateFrom(source.Event);
        Top = source.Top;
        Height = source.Height;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(TimeDisplay));
        OnPropertyChanged(nameof(CalendarName));
    }
}

public sealed record StatusHistoryItem(
    string Message,
    DateTimeOffset Timestamp)
{
    public string TimeDisplay =>
        LocalDateTimeFormatter.LongTime(Timestamp.LocalDateTime);
}

public partial class AccountSettingsNavItem :
    ObservableObject, IUiEntity<AccountSettingsNavItem>
{
    public AccountSettingsNavItem(MailAccount account) => Account = account;
    public MailAccount Account { get; }

    [ObservableProperty]
    private bool _isActive;

    public void UpdateFrom(AccountSettingsNavItem source) =>
        Account.UpdateFrom(source.Account);
}

public partial class AccountMailboxViewModel : ObservableObject
{
    public AccountMailboxViewModel(
        MailAccount account,
        IEnumerable<MailFolder> folders,
        bool isCollapsed = false)
    {
        Account = account;
        Update(account, folders);
        IsCollapsed = isCollapsed;
    }

    public MailAccount Account { get; private set; }
    public ObservableCollection<MailFolder> Folders { get; } = [];
    public ObservableCollection<FolderSidebarEntry> FolderEntries { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronKind))]
    private bool _isSyncing;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronKind))]
    [NotifyPropertyChangedFor(nameof(AreFoldersVisible))]
    private bool _isCollapsed;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronKind))]
    [NotifyPropertyChangedFor(nameof(AreFoldersVisible))]
    private bool _isSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreFoldersVisible))]
    private bool _forceFoldersHidden;
    [ObservableProperty]
    private bool _isContextMenuOpen;
    public bool AreFoldersVisible =>
        !ForceFoldersHidden && (IsSelected || !IsCollapsed);
    public LucideIconKind ChevronKind => AreFoldersVisible
        ? LucideIconKind.ChevronDown
        : LucideIconKind.ChevronRight;
    public int UnreadCount => Folders.Sum(folder => folder.UnreadCount);
    public bool HasUnread => UnreadCount > 0;
    public string UnreadDisplay => UnreadCount > 999 ? "999+" : UnreadCount.ToString();

    public void Update(MailAccount account, IEnumerable<MailFolder> folders)
    {
        if (!ReferenceEquals(Account, account))
            Account.UpdateFrom(account);

        var desiredFolders = folders.ToList();
        ReconcileFolders(desiredFolders);

        var protectedFolders = desiredFolders.Where(folder => folder.IsProtected).ToList();
        var customFolders = desiredFolders.Where(folder => !folder.IsProtected).ToList();
        var desiredEntries = new List<FolderSidebarEntry>();
        foreach (var folder in protectedFolders)
            desiredEntries.Add(GetOrCreateEntry(folder));
        if (protectedFolders.Count > 0 && customFolders.Count > 0)
            desiredEntries.Add(FolderSidebarEntry.Separator);
        foreach (var folder in customFolders)
            desiredEntries.Add(GetOrCreateEntry(folder));

        for (var index = FolderEntries.Count - 1; index >= 0; index--)
        {
            var entry = FolderEntries[index];
            if (!desiredEntries.Contains(entry))
                FolderEntries.RemoveAt(index);
        }
        for (var targetIndex = 0; targetIndex < desiredEntries.Count; targetIndex++)
        {
            var entry = desiredEntries[targetIndex];
            var currentIndex = FolderEntries.IndexOf(entry);
            if (currentIndex < 0)
                FolderEntries.Insert(targetIndex, entry);
            else if (currentIndex != targetIndex)
                FolderEntries.Move(currentIndex, targetIndex);
        }

        UpdateTreeEndpoint();
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadDisplay));
    }

    public void ApplyUnreadDelta(
        long folderId,
        int unreadDelta,
        MailFolder? authoritativeFolder = null)
    {
        var folderIndex = Folders.ToList().FindIndex(folder =>
            folder.Id == folderId);
        if (folderIndex < 0)
            return;

        var current = Folders[folderIndex];
        if (authoritativeFolder is not null &&
            !ReferenceEquals(authoritativeFolder, current))
        {
            current.UpdateFrom(authoritativeFolder);
        }
        else if (authoritativeFolder is null)
        {
            current.UnreadCount =
                Math.Max(0, current.UnreadCount + unreadDelta);
        }
        FolderEntries.FirstOrDefault(entry =>
            entry.Folder?.Id == folderId)?.Update(
            current,
            Account.DisplayLabel);
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadDisplay));
    }

    private FolderSidebarEntry GetOrCreateEntry(MailFolder folder)
    {
        folder = Folders.FirstOrDefault(item => item.Id == folder.Id) ?? folder;
        var entry = FolderEntries.FirstOrDefault(item => item.Folder?.Id == folder.Id);
        if (entry is null)
            return new FolderSidebarEntry(folder, Account.DisplayLabel);
        entry.Update(folder, Account.DisplayLabel);
        return entry;
    }

    private void ReconcileFolders(IReadOnlyList<MailFolder> desired)
    {
        var desiredIds = desired.Select(folder => folder.Id).ToHashSet();
        for (var index = Folders.Count - 1; index >= 0; index--)
        {
            if (!desiredIds.Contains(Folders[index].Id))
                Folders.RemoveAt(index);
        }
        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var folder = desired[targetIndex];
            var currentIndex = Folders.ToList().FindIndex(item => item.Id == folder.Id);
            if (currentIndex < 0)
                Folders.Insert(targetIndex, folder);
            else
            {
                if (currentIndex != targetIndex)
                    Folders.Move(currentIndex, targetIndex);
                Folders[targetIndex].UpdateFrom(folder);
            }
        }
    }

    public void UpdateTreeEndpoint()
    {
        foreach (var entry in FolderEntries.Where(entry => entry.IsFolder))
            entry.IsLastFolder = false;
        var lastFolder = FolderEntries.LastOrDefault(entry => entry.IsFolder);
        if (lastFolder is not null)
            lastFolder.IsLastFolder = true;
    }
}

public partial class FolderSidebarEntry : ObservableObject
{
    public FolderSidebarEntry(MailFolder folder, string accountDisplayLabel)
    {
        Folder = folder;
        AccountDisplayLabel = accountDisplayLabel;
    }
    private FolderSidebarEntry() => IsSeparator = true;

    public static FolderSidebarEntry Separator { get; } = new();
    [ObservableProperty]
    private MailFolder? _folder;
    [ObservableProperty]
    private string _accountDisplayLabel = "";
    public bool IsSeparator { get; }
    public bool IsFolder => !IsSeparator;
    [ObservableProperty]
    private bool _isSelected;
    [ObservableProperty]
    private bool _isLastFolder;
    [ObservableProperty]
    private bool _isContextMenuOpen;

    public void Update(MailFolder folder, string accountDisplayLabel)
    {
        Folder = folder;
        AccountDisplayLabel = accountDisplayLabel;
    }
}
