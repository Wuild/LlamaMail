namespace LlamaMail.Models;

public sealed record MailSearchCriteria(
    string Query,
    long? AccountId,
    long? FolderId,
    string From,
    string To,
    string Subject,
    int ReadFilter,
    int StarFilter,
    int DateRangeDays,
    long? MinimumSizeBytes,
    long? MaximumSizeBytes);
