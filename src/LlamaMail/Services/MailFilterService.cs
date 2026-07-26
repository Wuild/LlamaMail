using LlamaMail.Infrastructure.Data;
using LlamaMail.Models;

namespace LlamaMail.Services;

public sealed record MailFilterRunResult(
    int EvaluatedMessages,
    int MatchedMessages,
    int AppliedActions);

public sealed class MailFilterService(
    LlamaMailDatabase database,
    MailSyncService mailSync,
    DebugLogService logs)
{
    public async Task<MailFilterRunResult> RunAsync(
        long accountId,
        IReadOnlyCollection<long>? messageIds = null,
        bool incomingOnly = false,
        long? onlyFilterId = null,
        CancellationToken cancellationToken = default)
    {
        var filters = (await database.GetMailFiltersAsync(
                accountId, cancellationToken))
            .Where(filter => filter.Enabled &&
                             (!incomingOnly || filter.RunOnIncoming) &&
                             (onlyFilterId is null ||
                              filter.Id == onlyFilterId))
            .ToArray();
        if (filters.Length == 0)
            return new MailFilterRunResult(0, 0, 0);

        var ids = messageIds is { Count: > 0 }
            ? messageIds.Distinct().ToArray()
            : await database.GetRecentAccountMessageIdsAsync(
                accountId, cancellationToken: cancellationToken);
        var evaluated = 0;
        var matched = 0;
        var actions = 0;
        foreach (var messageId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = await database.GetMessageAsync(
                messageId, cancellationToken);
            if (message is null || message.AccountId != accountId)
                continue;
            evaluated++;
            MessageBody? body = null;
            foreach (var filter in filters)
            {
                if (filter.Conditions.Any(condition =>
                        condition.Field.Equals(
                            "body",
                            StringComparison.OrdinalIgnoreCase)))
                {
                    body ??= await database.GetMessageBodyAsync(
                        message.Id, cancellationToken);
                }
                if (!Matches(filter, message, body))
                    continue;

                matched++;
                foreach (var action in filter.Actions)
                {
                    if (await ApplyActionAsync(
                            message, action, cancellationToken))
                        actions++;
                }
                if (filter.StopProcessing)
                    break;
            }
        }

        logs.Write(
            "SYNC",
            "info",
            $"mail-filters:{accountId}",
            $"Evaluated {evaluated} messages; matched {matched}; applied {actions} actions");
        return new MailFilterRunResult(evaluated, matched, actions);
    }

    private async Task<bool> ApplyActionAsync(
        MailMessage message,
        MailFilterAction action,
        CancellationToken cancellationToken)
    {
        switch (action.Type.Trim().ToLowerInvariant())
        {
            case "mark_read":
                await mailSync.MarkReadAsync(
                    message.Id, true, cancellationToken);
                message.IsRead = true;
                return true;
            case "mark_unread":
                await mailSync.MarkReadAsync(
                    message.Id, false, cancellationToken);
                message.IsRead = false;
                return true;
            case "move_to_folder":
            {
                var destination = (await database.GetFoldersAsync(
                        message.AccountId, cancellationToken))
                    .FirstOrDefault(folder =>
                        folder.Path.Equals(
                            action.Value,
                            StringComparison.OrdinalIgnoreCase));
                if (destination is null || destination.Id == message.FolderId)
                    return false;
                await mailSync.MoveAsync(
                    message.Id, destination, cancellationToken);
                message.FolderId = destination.Id;
                return true;
            }
            default:
                return false;
        }
    }

    private static bool Matches(
        MailFilter filter,
        MailMessage message,
        MessageBody? body)
    {
        if (filter.MatchMode.Equals(
                "all_messages",
                StringComparison.OrdinalIgnoreCase))
            return true;
        if (filter.Conditions.Count == 0)
            return false;

        var matches = filter.Conditions.Select(condition =>
            MatchesCondition(condition, message, body));
        return filter.MatchMode.Equals(
            "any",
            StringComparison.OrdinalIgnoreCase)
            ? matches.Any(value => value)
            : matches.All(value => value);
    }

    private static bool MatchesCondition(
        MailFilterCondition condition,
        MailMessage message,
        MessageBody? body)
    {
        var source = condition.Field.Trim().ToLowerInvariant() switch
        {
            "subject" => message.Subject ?? "",
            "from" => $"{message.FromName} {message.FromAddress}",
            "to" => message.ToAddress ?? "",
            "body" => $"{body?.TextContent} {body?.HtmlContent}",
            _ => ""
        };
        var value = condition.Value ?? "";
        return condition.Operator.Trim().ToLowerInvariant() switch
        {
            "not_contains" => !source.Contains(
                value, StringComparison.OrdinalIgnoreCase),
            "equals" => source.Equals(
                value, StringComparison.OrdinalIgnoreCase),
            "starts_with" => source.StartsWith(
                value, StringComparison.OrdinalIgnoreCase),
            "ends_with" => source.EndsWith(
                value, StringComparison.OrdinalIgnoreCase),
            _ => source.Contains(
                value, StringComparison.OrdinalIgnoreCase)
        };
    }
}
