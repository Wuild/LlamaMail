using CommunityToolkit.Mvvm.ComponentModel;
using LlamaMail.Infrastructure;

namespace LlamaMail.Models;

public sealed partial class MailMessage : ObservableObject, IUiEntity<MailMessage>
{
    public MailMessage(
        long id, long accountId, long folderId, uint uid,
        string? internetMessageId, string? subject, string? fromName,
        string? fromAddress, string? toAddress, DateTimeOffset? receivedAt,
        bool isRead, bool isFlagged, long? size, string? tag = null,
        string? InReplyTo = null, string? References = null,
        string? ThreadKey = null, int ThreadCount = 1)
    {
        Id = id;
        _accountId = accountId;
        _folderId = folderId;
        _uid = uid;
        _internetMessageId = internetMessageId;
        _subject = subject;
        _fromName = fromName;
        _fromAddress = fromAddress;
        _toAddress = toAddress;
        _receivedAt = receivedAt;
        _isRead = isRead;
        _isFlagged = isFlagged;
        _size = size;
        _tag = tag;
        _inReplyTo = InReplyTo;
        _references = References;
        _threadKey = ThreadKey;
        _threadCount = ThreadCount;
    }

    public long Id { get; }
    [ObservableProperty] private long _accountId;
    [ObservableProperty] private long _folderId;
    [ObservableProperty] private uint _uid;
    [ObservableProperty] private string? _internetMessageId;
    [ObservableProperty] private string? _toAddress;
    [ObservableProperty] private string? _inReplyTo;
    [ObservableProperty] private string? _references;
    [ObservableProperty] private string? _threadKey;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubjectDisplay))]
    private string? _subject;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SenderDisplay))]
    private string? _fromName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SenderDisplay))]
    private string? _fromAddress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReceivedDisplay))]
    private DateTimeOffset? _receivedAt;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnread))]
    [NotifyPropertyChangedFor(nameof(ReadStatusDisplay))]
    [NotifyPropertyChangedFor(nameof(UnreadMarker))]
    [NotifyPropertyChangedFor(nameof(UnreadBadgeText))]
    private bool _isRead;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlaggedDisplay))]
    private bool _isFlagged;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeDisplay))]
    private long? _size;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagDisplay))]
    [NotifyPropertyChangedFor(nameof(HasTag))]
    [NotifyPropertyChangedFor(nameof(TagColor))]
    [NotifyPropertyChangedFor(nameof(IsImportantTag))]
    [NotifyPropertyChangedFor(nameof(IsWorkTag))]
    [NotifyPropertyChangedFor(nameof(IsPersonalTag))]
    [NotifyPropertyChangedFor(nameof(IsTodoTag))]
    [NotifyPropertyChangedFor(nameof(IsLaterTag))]
    private string? _tag;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThread))]
    [NotifyPropertyChangedFor(nameof(ThreadCountDisplay))]
    private int _threadCount = 1;

    public bool IsUnread => !IsRead;
    public string SenderDisplay => string.IsNullOrWhiteSpace(FromName)
        ? FromAddress ?? "Unknown sender" : FromName;
    public string SubjectDisplay => string.IsNullOrWhiteSpace(Subject)
        ? "(No subject)" : Subject;
    public string ReceivedDisplay => ReceivedAt is { } received
        ? LocalDateTimeFormatter.ShortDateTime(received)
        : "";
    public string ReadStatusDisplay => IsRead ? "Read" : "Unread";
    public string FlaggedDisplay => IsFlagged ? "★" : "";
    public string TagDisplay => Tag?.Trim().ToLowerInvariant() switch
    {
        "important" => "Important", "work" => "Work", "personal" => "Personal",
        "todo" => "To Do", "later" => "Later",
        { Length: > 0 } value => value, _ => ""
    };
    public bool HasTag => !string.IsNullOrWhiteSpace(Tag);
    public string TagColor => Tag?.Trim().ToLowerInvariant() switch
    {
        "important" => "#EF5350",
        "work" => "#4A91D3",
        "personal" => "#9B6BE8",
        "todo" => "#E6AD42",
        "later" => "#45B88A",
        _ => "#94A3B8"
    };
    public bool IsImportantTag => HasTagValue("important");
    public bool IsWorkTag => HasTagValue("work");
    public bool IsPersonalTag => HasTagValue("personal");
    public bool IsTodoTag => HasTagValue("todo");
    public bool IsLaterTag => HasTagValue("later");
    public string SizeDisplay => Size switch
    {
        null => "", < 1024 => $"{Size} B",
        < 1024 * 1024 => $"{Size / 1024d:0.#} KB",
        _ => $"{Size / 1024d / 1024d:0.#} MB"
    };
    public string UnreadMarker => IsRead ? "" : "●";
    public string UnreadBadgeText => IsUnread ? "Unread" : "";
    public bool HasThread => ThreadCount > 1;
    public string ThreadCountDisplay => HasThread ? ThreadCount.ToString() : "";
    public string NotificationIdentity => CreateNotificationIdentity(
        InternetMessageId,
        Subject,
        FromAddress,
        ReceivedAt,
        Size);

    public static string CreateNotificationIdentity(
        string? internetMessageId,
        string? subject,
        string? fromAddress,
        DateTimeOffset? receivedAt,
        long? size)
    {
        var normalizedMessageId = internetMessageId?
            .Trim()
            .Trim('<', '>')
            .ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedMessageId))
            return $"message-id:{normalizedMessageId}";

        static string Normalize(string? value) =>
            value?.Trim().ToLowerInvariant() ?? "";

        return string.Join(
            '\u001f',
            "fallback",
            Normalize(fromAddress),
            Normalize(subject),
            receivedAt?.ToUniversalTime().ToString("O") ?? "",
            size?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
    }

    public void UpdateFrom(MailMessage source)
    {
        AccountId = source.AccountId;
        FolderId = source.FolderId;
        Uid = source.Uid;
        InternetMessageId = source.InternetMessageId;
        Subject = source.Subject;
        FromName = source.FromName;
        FromAddress = source.FromAddress;
        ToAddress = source.ToAddress;
        ReceivedAt = source.ReceivedAt;
        IsRead = source.IsRead;
        IsFlagged = source.IsFlagged;
        Size = source.Size;
        Tag = source.Tag;
        InReplyTo = source.InReplyTo;
        References = source.References;
        ThreadKey = source.ThreadKey;
        ThreadCount = source.ThreadCount;
    }

    private bool HasTagValue(string value) =>
        string.Equals(
            Tag?.Trim(),
            value,
            StringComparison.OrdinalIgnoreCase);

    public static string CreateThreadKey(
        string? messageId, string? inReplyTo,
        IEnumerable<string>? references, string? subject)
    {
        var firstReference = references?.Select(NormalizeMessageId)
            .FirstOrDefault(value => value.Length > 0);
        var replyTo = NormalizeMessageId(inReplyTo);
        var ownId = NormalizeMessageId(messageId);
        if (!string.IsNullOrWhiteSpace(firstReference)) return firstReference;
        if (replyTo.Length > 0) return replyTo;
        if (ownId.Length > 0) return ownId;
        var normalizedSubject = NormalizeThreadSubject(subject);
        return normalizedSubject.Length > 0
            ? $"subject:{normalizedSubject}" : $"orphan:{Guid.NewGuid():N}";
    }

    public static string SerializeReferences(IEnumerable<string>? references) =>
        string.Join(" ", references?.Select(NormalizeMessageId)
            .Where(value => value.Length > 0) ?? []);

    private static string NormalizeMessageId(string? value) =>
        (value ?? "").Trim().Trim('<', '>').ToLowerInvariant();

    private static string NormalizeThreadSubject(string? value)
    {
        var subject = (value ?? "").Trim();
        while (true)
        {
            var colon = subject.IndexOf(':');
            if (colon is < 1 or > 8) break;
            var prefix = subject[..colon].Trim();
            if (!prefix.Equals("re", StringComparison.OrdinalIgnoreCase) &&
                !prefix.Equals("fw", StringComparison.OrdinalIgnoreCase) &&
                !prefix.Equals("fwd", StringComparison.OrdinalIgnoreCase)) break;
            subject = subject[(colon + 1)..].Trim();
        }
        return string.Join(' ', subject.ToLowerInvariant().Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

public sealed record MessageBody(
    long MessageId, string? TextContent, string? HtmlContent,
    IReadOnlyList<MessageAttachment> Attachments);

public sealed partial class MessageAttachment :
    ObservableObject, IUiEntity<MessageAttachment>
{
    public MessageAttachment(
        long id, long messageId, string? fileName,
        string? contentType, long? size, int partIndex = -1)
    {
        Id = id;
        MessageId = messageId;
        _fileName = fileName;
        _contentType = contentType;
        _size = size;
        PartIndex = partIndex;
    }

    public long Id { get; }
    public long MessageId { get; private set; }
    public int PartIndex { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileNameDisplay))]
    private string? _fileName;
    [ObservableProperty] private string? _contentType;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeDisplay))]
    private long? _size;
    public string FileNameDisplay => string.IsNullOrWhiteSpace(FileName)
        ? "Attachment" : FileName;
    public string SizeDisplay => Size switch
    {
        null => "", < 1024 => $"{Size} B",
        < 1024 * 1024 => $"{Size / 1024d:0.#} KB",
        _ => $"{Size / 1024d / 1024d:0.#} MB"
    };
    public void UpdateFrom(MessageAttachment source)
    {
        MessageId = source.MessageId;
        FileName = source.FileName;
        ContentType = source.ContentType;
        Size = source.Size;
        PartIndex = source.PartIndex;
    }
}
