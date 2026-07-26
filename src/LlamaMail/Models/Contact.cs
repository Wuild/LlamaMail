using CommunityToolkit.Mvvm.ComponentModel;

namespace LlamaMail.Models;

public sealed partial class Contact : ObservableObject, IUiEntity<Contact>
{
    private static readonly string[] AvatarColors =
    [
        "#3F6FA6", "#7650B4", "#278064", "#A84F52", "#A65F25",
        "#28758E", "#95466F", "#657236", "#4E659E", "#8A4E9C"
    ];

    public Contact(
        long id, long accountId, string source, string sourceUid,
        string? fullName, string email, string? phone,
        string? organization, string? title, string? note,
        string? etag = null, string? addressBookUrl = null,
        string? resourceUrl = null,
        IReadOnlyList<string>? emails = null,
        IReadOnlyList<string>? phones = null,
        IReadOnlyList<string>? addresses = null,
        IReadOnlyList<string>? websites = null)
    {
        Id = id;
        AccountId = accountId;
        Source = source;
        SourceUid = sourceUid;
        _fullName = fullName;
        _email = email;
        _phone = phone;
        _organization = organization;
        _title = title;
        _note = note;
        ETag = etag;
        AddressBookUrl = addressBookUrl;
        ResourceUrl = resourceUrl;
        Emails = NormalizeDetails(emails, email);
        Phones = NormalizeDetails(phones, phone);
        Addresses = NormalizeDetails(addresses);
        Websites = NormalizeDetails(websites);
    }

    public long Id { get; }
    public long AccountId { get; private set; }
    public string Source { get; private set; }
    public string SourceUid { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Initials))]
    private string? _fullName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Initials))]
    [NotifyPropertyChangedFor(nameof(AvatarColor))]
    private string _email;
    [ObservableProperty] private string? _phone;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrganizationDisplay))]
    private string? _organization;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrganizationDisplay))]
    private string? _title;
    [ObservableProperty] private string? _note;
    public string? ETag { get; private set; }
    public string? AddressBookUrl { get; private set; }
    public string? ResourceUrl { get; private set; }
    public IReadOnlyList<string> Emails { get; private set; }
    public IReadOnlyList<string> Phones { get; private set; }
    public IReadOnlyList<string> Addresses { get; private set; }
    public IReadOnlyList<string> Websites { get; private set; }
    public string EmailsDisplay => string.Join(", ", Emails);
    public string PhonesDisplay => string.Join(", ", Phones);
    public string AddressesDisplay => string.Join(" · ", Addresses);
    public string WebsitesDisplay => string.Join(", ", Websites);
    public string OrganizationDisplay => string.Join(
        " · ",
        new[] { Organization, Title }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    public string DisplayName => !string.IsNullOrWhiteSpace(FullName)
        ? FullName
        : !string.IsNullOrWhiteSpace(Email)
            ? Email
            : Phone ?? "Unnamed contact";
    public string AvatarColor
    {
        get
        {
            const ulong offset = 14695981039346656037;
            const ulong prime = 1099511628211;
            var hash = offset;
            foreach (var character in Email.Trim().ToLowerInvariant())
            {
                hash ^= character;
                hash *= prime;
            }
            return AvatarColors[(int)(hash % (ulong)AvatarColors.Length)];
        }
    }
    public string Initials
    {
        get
        {
            var parts = DisplayName.Split(
                [' ', '.', '-', '_', '@'],
                StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(parts.Take(2)
                .Select(part => char.ToUpperInvariant(part[0])));
        }
    }
    public void UpdateFrom(Contact source)
    {
        AccountId = source.AccountId;
        Source = source.Source;
        SourceUid = source.SourceUid;
        FullName = source.FullName;
        Email = source.Email;
        Phone = source.Phone;
        Organization = source.Organization;
        Title = source.Title;
        Note = source.Note;
        Emails = source.Emails;
        Phones = source.Phones;
        Addresses = source.Addresses;
        Websites = source.Websites;
        OnPropertyChanged(nameof(EmailsDisplay));
        OnPropertyChanged(nameof(PhonesDisplay));
        OnPropertyChanged(nameof(AddressesDisplay));
        OnPropertyChanged(nameof(WebsitesDisplay));
        OnPropertyChanged(nameof(OrganizationDisplay));
        ETag = source.ETag;
        AddressBookUrl = source.AddressBookUrl;
        ResourceUrl = source.ResourceUrl;
    }

    public void UpdateDetails(
        IReadOnlyList<string>? emails,
        IReadOnlyList<string>? phones,
        IReadOnlyList<string>? addresses,
        IReadOnlyList<string>? websites)
    {
        Emails = NormalizeDetails(emails, Email);
        Phones = NormalizeDetails(phones, Phone);
        Addresses = NormalizeDetails(addresses);
        Websites = NormalizeDetails(websites);
        OnPropertyChanged(nameof(EmailsDisplay));
        OnPropertyChanged(nameof(PhonesDisplay));
        OnPropertyChanged(nameof(AddressesDisplay));
        OnPropertyChanged(nameof(WebsitesDisplay));
    }

    private static IReadOnlyList<string> NormalizeDetails(
        IReadOnlyList<string>? values,
        string? primary = null) =>
        new[] { primary }
            .Concat(values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

public sealed record RemoteContact(
    string SourceUid, string? FullName, string Email, string? Phone,
    string? Organization, string? Title, string? Note, string? ETag,
    string? AddressBookUrl = null, string? ResourceUrl = null,
    IReadOnlyList<string>? Emails = null,
    IReadOnlyList<string>? Phones = null,
    IReadOnlyList<string>? Addresses = null,
    IReadOnlyList<string>? Websites = null);

public sealed record ContactAddressBook(
    long AccountId,
    string Url,
    string Name)
{
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? "Address book" : Name;
}
