using CommunityToolkit.Mvvm.ComponentModel;

namespace LlamaMail.Models;

public sealed partial class MailAccount :
    ObservableObject, IUiEntity<MailAccount>
{
    private static readonly string[] AvatarColors =
    [
        "#3F6FA6", "#7650B4", "#278064", "#A84F52", "#A65F25",
        "#28758E", "#95466F", "#657236", "#4E659E", "#8A4E9C"
    ];

    public MailAccount(
        long id, string email, string displayName, string provider,
        string incomingProtocol, string imapHost, int imapPort,
        bool imapSecure, string imapUsername, string smtpHost, int smtpPort,
        bool smtpSecure, string smtpUsername, string? cardDavUrl,
        string cardDavUsername, string? calDavUrl, string calDavUsername,
        bool syncEmail, bool syncContacts, bool syncCalendar,
        int syncIntervalMinutes, int syncLookbackMonths,
        DateTimeOffset createdAt, string? replyTo = null,
        string? organization = null, string? signatureText = null,
        bool signatureIsHtml = false, bool attachVCard = false)
    {
        Id = id;
        _email = email;
        _displayName = displayName;
        _provider = provider;
        _incomingProtocol = incomingProtocol;
        _imapHost = imapHost;
        _imapPort = imapPort;
        _imapSecure = imapSecure;
        _imapUsername = imapUsername;
        _smtpHost = smtpHost;
        _smtpPort = smtpPort;
        _smtpSecure = smtpSecure;
        _smtpUsername = smtpUsername;
        _cardDavUrl = cardDavUrl;
        _cardDavUsername = cardDavUsername;
        _calDavUrl = calDavUrl;
        _calDavUsername = calDavUsername;
        _syncEmail = syncEmail;
        _syncContacts = syncContacts;
        _syncCalendar = syncCalendar;
        _syncIntervalMinutes = syncIntervalMinutes;
        _syncLookbackMonths = syncLookbackMonths;
        _createdAt = createdAt;
        _replyTo = replyTo;
        _organization = organization;
        _signatureText = signatureText;
        _signatureIsHtml = signatureIsHtml;
        _attachVCard = attachVCard;
    }

    public long Id { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initials))]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(AvatarColor))]
    private string _email;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initials))]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(AvatarColor))]
    private string _displayName;
    [ObservableProperty] private string _provider;
    [ObservableProperty] private string _incomingProtocol;
    [ObservableProperty] private string _imapHost;
    [ObservableProperty] private int _imapPort;
    [ObservableProperty] private bool _imapSecure;
    [ObservableProperty] private string _imapUsername;
    [ObservableProperty] private string _smtpHost;
    [ObservableProperty] private int _smtpPort;
    [ObservableProperty] private bool _smtpSecure;
    [ObservableProperty] private string _smtpUsername;
    [ObservableProperty] private string? _cardDavUrl;
    [ObservableProperty] private string _cardDavUsername;
    [ObservableProperty] private string? _calDavUrl;
    [ObservableProperty] private string _calDavUsername;
    [ObservableProperty] private bool _syncEmail;
    [ObservableProperty] private bool _syncContacts;
    [ObservableProperty] private bool _syncCalendar;
    [ObservableProperty] private int _syncIntervalMinutes;
    [ObservableProperty] private int _syncLookbackMonths;
    [ObservableProperty] private DateTimeOffset _createdAt;
    [ObservableProperty] private string? _replyTo;
    [ObservableProperty] private string? _organization;
    [ObservableProperty] private string? _signatureText;
    [ObservableProperty] private bool _signatureIsHtml;
    [ObservableProperty] private bool _attachVCard;

    public string Initials
    {
        get
        {
            var source = string.IsNullOrWhiteSpace(DisplayName) ? Email : DisplayName;
            var parts = source.Split(
                [' ', '.', '-', '_'],
                StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(parts.Take(2)
                .Select(part => char.ToUpperInvariant(part[0])));
        }
    }
    public string DisplayLabel => string.IsNullOrWhiteSpace(DisplayName)
        ? Email : DisplayName;
    public string AvatarColor
    {
        get
        {
            var identity = StableIdentityHash(DisplayName, Email);
            return AvatarColors[(int)(identity % (ulong)AvatarColors.Length)];
        }
    }
    public string AvatarForeground => "#FFFFFF";

    public void UpdateFrom(MailAccount source)
    {
        Email = source.Email;
        DisplayName = source.DisplayName;
        Provider = source.Provider;
        IncomingProtocol = source.IncomingProtocol;
        ImapHost = source.ImapHost;
        ImapPort = source.ImapPort;
        ImapSecure = source.ImapSecure;
        ImapUsername = source.ImapUsername;
        SmtpHost = source.SmtpHost;
        SmtpPort = source.SmtpPort;
        SmtpSecure = source.SmtpSecure;
        SmtpUsername = source.SmtpUsername;
        CardDavUrl = source.CardDavUrl;
        CardDavUsername = source.CardDavUsername;
        CalDavUrl = source.CalDavUrl;
        CalDavUsername = source.CalDavUsername;
        SyncEmail = source.SyncEmail;
        SyncContacts = source.SyncContacts;
        SyncCalendar = source.SyncCalendar;
        SyncIntervalMinutes = source.SyncIntervalMinutes;
        SyncLookbackMonths = source.SyncLookbackMonths;
        CreatedAt = source.CreatedAt;
        ReplyTo = source.ReplyTo;
        Organization = source.Organization;
        SignatureText = source.SignatureText;
        SignatureIsHtml = source.SignatureIsHtml;
        AttachVCard = source.AttachVCard;
    }

    private static ulong StableIdentityHash(
        string displayName,
        string email)
    {
        const ulong offset = 14695981039346656037;
        const ulong prime = 1099511628211;
        var hash = offset;
        var identity =
            $"{displayName.Trim().ToLowerInvariant()}\u001f" +
            email.Trim().ToLowerInvariant();
        foreach (var character in identity)
        {
            hash ^= character;
            hash *= prime;
        }
        return hash;
    }
}

public sealed record AddMailAccountRequest(
    string Email, string DisplayName, string Provider,
    string IncomingProtocol, string ImapHost, int ImapPort,
    bool ImapSecure, string ImapUsername, string ImapPassword,
    string SmtpHost, int SmtpPort, bool SmtpSecure,
    string SmtpUsername, string SmtpPassword,
    string? CardDavUrl = null, string? CardDavUsername = null,
    string? CardDavPassword = null, string? CalDavUrl = null,
    string? CalDavUsername = null, string? CalDavPassword = null,
    bool SyncEmail = true, bool SyncContacts = true,
    bool SyncCalendar = true, int SyncIntervalMinutes = 15,
    int SyncLookbackMonths = 3);
