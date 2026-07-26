using LlamaMail.Infrastructure.Data;
using LlamaMail.Models;
using LlamaMail.Services;
using Microsoft.Data.Sqlite;

namespace LlamaMail.Tests;

[TestClass]
public sealed class ContactAndDatabaseTests
{
    [TestMethod]
    public void VCardParserAcceptsParameterizedAndMailtoAddresses()
    {
        const string vcard =
            """
            BEGIN:VCARD
            VERSION:4.0
            UID:contact-1
            FN:Alex Rivera
            EMAIL;TYPE=work:mailto:Alex@Example.com
            item1.EMAIL;TYPE=home:alex.home@example.com
            TEL;TYPE=cell:+46 70 123 45 67
            item2.TEL;TYPE=work:+46 8 555 12 34
            ADR;TYPE=work:;;Main Street 1;Stockholm;;111 22;Sweden
            URL:https://example.com/alex
            ORG:Example AB
            END:VCARD
            """;

        var contacts = ContactSyncService.ParseVCard(
            vcard,
            "fallback",
            "\"etag\"");

        Assert.HasCount(1, contacts);
        Assert.AreEqual("contact-1", contacts[0].SourceUid);
        Assert.AreEqual("Alex Rivera", contacts[0].FullName);
        Assert.AreEqual("Alex@Example.com", contacts[0].Email);
        Assert.AreEqual("+46 70 123 45 67", contacts[0].Phone);
        CollectionAssert.AreEqual(
            new[] { "Alex@Example.com", "alex.home@example.com" },
            (contacts[0].Emails ?? []).ToArray());
        CollectionAssert.AreEqual(
            new[] { "+46 70 123 45 67", "+46 8 555 12 34" },
            (contacts[0].Phones ?? []).ToArray());
        CollectionAssert.AreEqual(
            new[] { "Main Street 1, Stockholm, 111 22, Sweden" },
            (contacts[0].Addresses ?? []).ToArray());
        CollectionAssert.AreEqual(
            new[] { "https://example.com/alex" },
            (contacts[0].Websites ?? []).ToArray());
    }

    [TestMethod]
    public async Task AddressBookFilterReturnsOnlySelectedBook()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-db-{Guid.NewGuid():N}.sqlite");
        try
        {
            var database = new LlamaMailDatabase(path);
            await database.InitializeAsync();
            var accountId = await database.AddAccountAsync(
                CreateAccountRequest());
            var books = new[]
            {
                new ContactAddressBook(accountId, "https://dav.test/personal/", "Personal"),
                new ContactAddressBook(accountId, "https://dav.test/work/", "Work")
            };
            var contacts = new[]
            {
                new RemoteContact(
                    "one", "Personal Contact", "one@example.com", null,
                    null, null, null, "\"etag-one\"", books[0].Url,
                    "https://dav.test/personal/one.vcf"),
                new RemoteContact(
                    "two", "Work Contact", "two@example.com", null,
                    null, null, null, "\"etag-two\"", books[1].Url,
                    "https://dav.test/work/two.vcf",
                    ["two@example.com", "two.personal@example.net"],
                    ["+46 70 555 12 34", "+46 8 555 98 76"],
                    ["Work Street 2, Stockholm"],
                    ["https://example.com/two"])
            };
            await database.ReplaceCardDavContactsAsync(
                accountId,
                books,
                contacts);

            var selected = await database.GetContactsAsync(
                accountId,
                addressBookUrl: books[1].Url);
            var storedBooks = await database.GetContactAddressBooksAsync(accountId);

            Assert.HasCount(1, selected);
            Assert.AreEqual("two@example.com", selected[0].Email);
            Assert.AreEqual("\"etag-two\"", selected[0].ETag);
            Assert.AreEqual(
                "https://dav.test/work/two.vcf",
                selected[0].ResourceUrl);
            CollectionAssert.AreEqual(
                new[] { "two@example.com", "two.personal@example.net" },
                selected[0].Emails.ToArray());
            CollectionAssert.AreEqual(
                new[] { "+46 70 555 12 34", "+46 8 555 98 76" },
                selected[0].Phones.ToArray());
            CollectionAssert.AreEqual(
                new[] { "Work Street 2, Stockholm" },
                selected[0].Addresses.ToArray());
            CollectionAssert.AreEqual(
                new[] { "https://example.com/two" },
                selected[0].Websites.ToArray());
            Assert.HasCount(2, storedBooks);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
        }
    }

    [TestMethod]
    public async Task LocalContactRoundTripPreservesAllContactDetails()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-contacts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var database = new LlamaMailDatabase(path);
            await database.InitializeAsync();
            var accountId = await database.AddAccountAsync(CreateAccountRequest());
            var contactId = await database.AddLocalContactAsync(
                accountId,
                "Alex Rivera",
                "alex@example.com",
                "+46 70 123 45 67",
                "Example AB",
                "Developer",
                "Met at the conference",
                ["alex@example.com", "alex.home@example.net"],
                ["+46 70 123 45 67", "+46 8 555 12 34"],
                ["Main Street 1, Stockholm", "Summer Road 2, Visby"],
                ["https://example.com/alex"]);

            var contact = (await database.GetContactsAsync(accountId))
                .Single(item => item.Id == contactId);

            Assert.AreEqual("Developer", contact.Title);
            Assert.AreEqual("Met at the conference", contact.Note);
            Assert.HasCount(2, contact.Emails);
            Assert.HasCount(2, contact.Phones);
            Assert.HasCount(2, contact.Addresses);
            Assert.HasCount(1, contact.Websites);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
        }
    }

    [TestMethod]
    public void VCardBuilderEscapesValuesAndPreservesUidForUpdates()
    {
        var card = ContactSyncService.BuildVCard(
            new ContactMutation(
                "Alex, Rivera",
                "alex@example.com",
                "+46 70 123",
                "Example; AB",
                "Developer",
                "First line\nSecond line",
                "existing-contact-uid"));

        StringAssert.Contains(card, "UID:existing-contact-uid");
        StringAssert.Contains(card, "FN:Alex\\, Rivera");
        StringAssert.Contains(card, "ORG:Example\\; AB");
        StringAssert.Contains(card, "NOTE:First line\\nSecond line");
        StringAssert.EndsWith(card, "END:VCARD\r\n");
    }

    [TestMethod]
    public async Task LocalDraftRoundTripPreservesComposeState()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-drafts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var database = new LlamaMailDatabase(path);
            await database.InitializeAsync();
            var accountId = await database.AddAccountAsync(CreateAccountRequest());
            var expected = new LocalDraft(
                "draft-test",
                accountId,
                "to@example.com",
                "cc@example.com",
                null,
                "Draft subject",
                "Plain text",
                "<p>Plain text</p>",
                "parent@example.com",
                ["reference@example.com"],
                [new ComposeAttachment(
                    "C:\\temp\\document.txt",
                    "document.txt",
                    "text/plain",
                    42)],
                DateTimeOffset.Parse("2026-07-26T12:00:00Z"));

            await database.SaveLocalDraftAsync(expected);
            var actual = await database.GetLocalDraftAsync(expected.SessionId);

            Assert.IsNotNull(actual);
            Assert.AreEqual(expected.Subject, actual.Subject);
            Assert.AreEqual(expected.HtmlBody, actual.HtmlBody);
            CollectionAssert.AreEqual(
                expected.References.ToArray(),
                actual.References.ToArray());
            Assert.HasCount(1, actual.Attachments);
            Assert.AreEqual("document.txt", actual.Attachments[0].FileName);
            Assert.IsNotNull(actual.MessageId);

            var folder = (await database.GetFoldersAsync(accountId))
                .Single(item => item.Type == "drafts");
            Assert.AreEqual(1, folder.TotalCount);
            var draftRows = await database.GetMessagesAsync(folder.Id);
            Assert.HasCount(1, draftRows);
            Assert.AreEqual(expected.Subject, draftRows[0].Subject);
            Assert.AreEqual(
                expected.SessionId,
                (await database.GetLocalDraftByMessageIdAsync(draftRows[0].Id))
                    ?.SessionId);

            await database.DeleteLocalDraftAsync(expected.SessionId);
            Assert.IsNull(await database.GetLocalDraftAsync(expected.SessionId));
            Assert.HasCount(0, await database.GetMessagesAsync(folder.Id));
            Assert.AreEqual(
                0,
                (await database.GetFoldersAsync(accountId))
                    .Single(item => item.Type == "drafts")
                    .TotalCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
        }
    }

    [TestMethod]
    public async Task BulkMoveCleanupRemovesRowsReimportedDuringOptimisticSync()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-bulk-move-{Guid.NewGuid():N}.sqlite");
        try
        {
            var database = new LlamaMailDatabase(path);
            await database.InitializeAsync();
            var accountId =
                await database.AddAccountAsync(CreateAccountRequest());
            await database.UpsertFolderAsync(
                accountId,
                "Inbox",
                "INBOX",
                "inbox",
                2,
                2);
            await database.UpsertFolderAsync(
                accountId,
                "Trash",
                "Trash",
                "trash",
                0,
                0);
            var folders = await database.GetFoldersAsync(accountId);
            var inbox = folders.Single(folder => folder.Type == "inbox");
            var trash = folders.Single(folder => folder.Type == "trash");
            var firstId = await database.UpsertMessageAsync(
                CreateMessage(accountId, inbox.Id, 41, "First"));
            var secondId = await database.UpsertMessageAsync(
                CreateMessage(accountId, inbox.Id, 42, "Second"));

            var locations = await database.MoveCachedMessagesAsync(
                [firstId, secondId],
                trash.Id);

            // Simulate a pull that started before the server-side move. The
            // original source UIDs are imported again while temporary rows
            // already exist in Trash.
            await database.UpsertMessageAsync(
                CreateMessage(accountId, inbox.Id, 41, "First"));
            await database.UpsertMessageAsync(
                CreateMessage(accountId, inbox.Id, 42, "Second"));
            Assert.HasCount(2, await database.GetMessagesAsync(inbox.Id));

            await database.DeleteCachedMessagesAtLocationsAsync(
                locations
                    .Select(location => (
                        location.FolderPath,
                        location.Uid))
                    .ToArray(),
                accountId);

            Assert.HasCount(0, await database.GetMessagesAsync(inbox.Id));
            Assert.HasCount(2, await database.GetMessagesAsync(trash.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var candidate in new[]
                     {
                         path,
                         path + "-wal",
                         path + "-shm"
                     })
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
        }
    }

    private static MailMessage CreateMessage(
        long accountId,
        long folderId,
        uint uid,
        string subject) =>
        new(
            0,
            accountId,
            folderId,
            uid,
            $"<{uid}@example.com>",
            subject,
            "Sender",
            "sender@example.com",
            "alex@example.com",
            DateTimeOffset.UtcNow,
            false,
            false,
            100);

    private static AddMailAccountRequest CreateAccountRequest() =>
        new(
            "alex@example.com",
            "Alex",
            "custom",
            "imap",
            "imap.example.com",
            993,
            true,
            "alex@example.com",
            "secret",
            "smtp.example.com",
            465,
            true,
            "alex@example.com",
            "secret");
}
