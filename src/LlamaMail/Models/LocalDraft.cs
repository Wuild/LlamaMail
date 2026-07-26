namespace LlamaMail.Models;

public sealed record LocalDraft(
    string SessionId,
    long AccountId,
    string? Recipients,
    string? Cc,
    string? Bcc,
    string? Subject,
    string? Body,
    string? HtmlBody,
    string? InReplyTo,
    IReadOnlyList<string> References,
    IReadOnlyList<ComposeAttachment> Attachments,
    DateTimeOffset UpdatedAt,
    long? MessageId = null);
