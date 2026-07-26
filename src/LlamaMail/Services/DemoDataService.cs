using LlamaMail.Infrastructure.Data;
using LlamaMail.Models;

namespace LlamaMail.Services;

public sealed class DemoDataService(LlamaMailDatabase database)
{
    private static readonly (string Email, string Name)[] DemoAccounts =
    [
        ("alex.rivera@demo.llamamail", "Alex Rivera"),
        ("sam.chen@demo.llamamail", "Sam Chen")
    ];

    public async Task ReconcileAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var existing = await database.GetAccountsAsync(cancellationToken);
        foreach (var account in existing.Where(account => account.Provider == "demo"))
            await database.DeleteAccountAsync(account.Id, cancellationToken);

        if (!enabled)
            return;

        foreach (var seed in DemoAccounts)
        {
            var accountId = await database.AddAccountAsync(
                new AddMailAccountRequest(
                    Email: seed.Email,
                    DisplayName: seed.Name,
                    Provider: "demo",
                    IncomingProtocol: "imap",
                    ImapHost: "demo.invalid",
                    ImapPort: 993,
                    ImapSecure: true,
                    ImapUsername: seed.Email,
                    ImapPassword: "demo",
                    SmtpHost: "demo.invalid",
                    SmtpPort: 465,
                    SmtpSecure: true,
                    SmtpUsername: seed.Email,
                    SmtpPassword: "demo",
                    SyncContacts: false,
                    SyncCalendar: false),
                cancellationToken);

            var folders = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in new[]
                     {
                         ("Inbox", "INBOX", "inbox", 2, 4),
                         ("Sent", "Sent", "sent", 0, 1),
                         ("Drafts", "Drafts", "drafts", 0, 0),
                         ("Archive", "Archive", "archive", 0, 1),
                         ("Trash", "Trash", "trash", 0, 0)
                     })
            {
                folders[folder.Item2] = await database.UpsertFolderAsync(
                    accountId,
                    folder.Item1,
                    folder.Item2,
                    folder.Item3,
                    folder.Item4,
                    folder.Item5,
                    cancellationToken);
            }

            var messages = new[]
            {
                (2002u, "Design review moved to 14:30", "Nora Patel", "nora@studio.demo", false, 0,
                    "Quick update: design review starts at 14:30 in the Atlas room."),
                (2001u, "Welcome to LlamaMail demo mode", "LlamaMail Team", "hello@llama.demo", false, 0,
                    $"Hi {seed.Name}, this workspace was generated for native port comparison."),
                (2003u, "Q2 launch checklist", "Project Ops", "ops@launch.demo", true, 1,
                    "Attached is the latest launch checklist. Please review by Friday."),
                (2004u, "Lunch tomorrow?", "Jamie Wong", "jamie@friends.demo", true, 2,
                    "Do you want to try the new ramen place at 12:00?")
            };

            foreach (var item in messages)
            {
                var messageId = await database.UpsertMessageAsync(
                    new MailMessage(
                        0,
                        accountId,
                        folders["INBOX"],
                        item.Item1,
                        $"<demo-{accountId}-{item.Item1}@llamamail.local>",
                        item.Item2,
                        item.Item3,
                        item.Item4,
                        seed.Email,
                        DateTimeOffset.Now.AddDays(-item.Item6),
                        item.Item5,
                        false,
                        item.Item7.Length),
                    cancellationToken);
                await database.UpsertMessageBodyAsync(
                    messageId,
                    item.Item7,
                    $"<p>{item.Item7}</p>",
                    [],
                    cancellationToken);
            }
        }
    }
}
