using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;

namespace LlamaMail.Models;

public sealed partial class MailFolder : ObservableObject, IUiEntity<MailFolder>
{
    public MailFolder(
        long id, long accountId, string name, string path, string? type,
        int unreadCount, int totalCount, string? customName = null,
        string? color = null)
    {
        Id = id;
        AccountId = accountId;
        _name = name;
        _path = path;
        _type = type;
        _unreadCount = unreadCount;
        _totalCount = totalCount;
        _customName = customName;
        _color = color;
    }

    public long Id { get; }
    public long AccountId { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _name;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(IsProtected))]
    [NotifyPropertyChangedFor(nameof(IconKind))]
    private string _path;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProtected))]
    [NotifyPropertyChangedFor(nameof(IconKind))]
    private string? _type;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    [NotifyPropertyChangedFor(nameof(UnreadDisplay))]
    private int _unreadCount;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _customName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconColor))]
    private string? _color;

    public bool HasUnread => UnreadCount > 0;
    public string UnreadDisplay => UnreadCount > 999 ? "999+" : UnreadCount.ToString();
    public string DisplayName => !string.IsNullOrWhiteSpace(CustomName)
        ? CustomName : string.IsNullOrWhiteSpace(Name) ? Path : Name;
    public string IconColor => (Color ?? "").ToLowerInvariant() switch
    {
        "sky" => "#58A6E7", "emerald" => "#45C58A", "amber" => "#E6AD42",
        "rose" => "#E96A7A", "violet" => "#A87BE8", "cyan" => "#48C6D3",
        "lime" => "#92C94D", "indigo" => "#7587E8", "slate" => "#94A3B8",
        _ => "#CAD2DE"
    };
    public bool IsProtected
    {
        get
        {
            var type = Type?.ToLowerInvariant() ?? "";
            var path = Path.ToLowerInvariant();
            return type is "inbox" or "sent" or "drafts" or "archive" or
                       "junk" or "spam" or "trash" or "deleted" ||
                   path == "inbox" || path.Contains("sent") ||
                   path.Contains("draft") || path.Contains("archive") ||
                   path.Contains("spam") || path.Contains("junk") ||
                   path.Contains("trash") || path.Contains("deleted");
        }
    }
    public LucideIconKind IconKind
    {
        get
        {
            var folderType = Type?.ToLowerInvariant() ?? "";
            var folderPath = Path.ToLowerInvariant();
            return folderType switch
            {
                "inbox" => LucideIconKind.Inbox,
                "sent" => LucideIconKind.Send,
                "drafts" => LucideIconKind.FileText,
                "archive" => LucideIconKind.Archive,
                "trash" or "deleted" => LucideIconKind.Trash2,
                "junk" or "spam" => LucideIconKind.ShieldAlert,
                _ when folderPath.Contains("inbox") => LucideIconKind.Inbox,
                _ when folderPath.Contains("sent") => LucideIconKind.Send,
                _ when folderPath.Contains("draft") => LucideIconKind.FileText,
                _ when folderPath.Contains("archive") => LucideIconKind.Archive,
                _ when folderPath.Contains("trash") ||
                       folderPath.Contains("deleted") => LucideIconKind.Trash2,
                _ when folderPath.Contains("junk") ||
                       folderPath.Contains("spam") => LucideIconKind.ShieldAlert,
                _ => LucideIconKind.Folder
            };
        }
    }

    public void UpdateFrom(MailFolder source)
    {
        AccountId = source.AccountId;
        Name = source.Name;
        Path = source.Path;
        Type = source.Type;
        UnreadCount = source.UnreadCount;
        TotalCount = source.TotalCount;
        CustomName = source.CustomName;
        Color = source.Color;
    }
}
