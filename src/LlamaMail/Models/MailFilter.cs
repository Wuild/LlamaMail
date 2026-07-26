namespace LlamaMail.Models;

public sealed record MailFilterCondition(
    long Id,
    string Field,
    string Operator,
    string Value);

public sealed record MailFilterAction(
    long Id,
    string Type,
    string Value);

public sealed record MailFilter(
    long Id,
    long AccountId,
    string Name,
    bool Enabled,
    bool RunOnIncoming,
    string MatchMode,
    bool StopProcessing,
    IReadOnlyList<MailFilterCondition> Conditions,
    IReadOnlyList<MailFilterAction> Actions);

public sealed record SaveMailFilterRequest(
    long? Id,
    string Name,
    bool Enabled,
    bool RunOnIncoming,
    string MatchMode,
    bool StopProcessing,
    IReadOnlyList<MailFilterCondition> Conditions,
    IReadOnlyList<MailFilterAction> Actions);
