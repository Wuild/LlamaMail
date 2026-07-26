using LlamaMail.Models;
using LlamaMail.Services;
using MimeKit;

namespace LlamaMail.Tests;

[TestClass]
public sealed class MessageConstructionTests
{
    [TestMethod]
    public void NotificationIdentityUsesStableInternetMessageIdAcrossFolderMoves()
    {
        var first = MailMessage.CreateNotificationIdentity(
            "<Moved-Message@Example.com>",
            "Original subject",
            "sender@example.com",
            DateTimeOffset.Parse("2026-07-26T10:00:00Z"),
            1024);
        var reconciled = MailMessage.CreateNotificationIdentity(
            "moved-message@example.com",
            "Changed subject is irrelevant when Message-ID exists",
            "different@example.com",
            DateTimeOffset.Parse("2026-07-27T10:00:00Z"),
            2048);

        Assert.AreEqual(first, reconciled);
    }

    [TestMethod]
    public void MessageBuilderPreservesRecipientsHtmlInlineImagesAndAttachments()
    {
        var attachmentPath = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-attachment-{Guid.NewGuid():N}.txt");
        File.WriteAllText(attachmentPath, "attachment body");
        try
        {
            var account = CreateAccount();
            var attachment = new ComposeAttachment(
                attachmentPath,
                "notes.txt",
                "text/plain",
                new FileInfo(attachmentPath).Length);

            var message = MailSendService.BuildMessage(
                account,
                "to@example.com",
                "cc@example.com",
                "bcc@example.com",
                "Subject",
                "Plain body",
                [attachment],
                "<p>Hello</p><img src=\"data:image/png;base64,iVBORw0KGgo=\" />",
                "parent@example.com",
                ["reference@example.com"]);

            Assert.AreEqual("to@example.com", ((MailboxAddress)message.To[0]).Address);
            Assert.AreEqual("cc@example.com", ((MailboxAddress)message.Cc[0]).Address);
            Assert.AreEqual("bcc@example.com", ((MailboxAddress)message.Bcc[0]).Address);
            Assert.AreEqual("parent@example.com", message.InReplyTo);
            Assert.Contains("reference@example.com", message.References);

            Assert.IsInstanceOfType<Multipart>(message.Body);
            var body = (Multipart)message.Body!;
            Assert.IsTrue(body.OfType<MimePart>().Any(part =>
                part.FileName == "notes.txt"));
            Assert.IsTrue(message.BodyParts.OfType<MimePart>().Any(part =>
                part.ContentDisposition?.Disposition ==
                ContentDisposition.Inline));
        }
        finally
        {
            if (File.Exists(attachmentPath))
                File.Delete(attachmentPath);
        }
    }

    private static MailAccount CreateAccount() =>
        new(
            9,
            "sender@example.com",
            "Sender",
            "custom",
            "imap",
            "imap.example.com",
            993,
            true,
            "sender@example.com",
            "smtp.example.com",
            465,
            true,
            "sender@example.com",
            null,
            "sender@example.com",
            null,
            "sender@example.com",
            true,
            false,
            false,
            15,
            3,
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
}
