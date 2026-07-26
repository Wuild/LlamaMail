using LlamaMail.Infrastructure.Background;
using LlamaMail.Models;
using LlamaMail.Services;

namespace LlamaMail.Tests;

[TestClass]
public sealed class SettingsAndModelTests
{
    [TestMethod]
    public async Task SettingsRoundTripPreservesUserConfiguration()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"llamamail-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        using var jobs = new BackgroundJobRunner();
        try
        {
            var service = new AppSettingsService(path, jobs);
            var expected = new AppSettings(
                Theme: "light",
                Language: "sv-SE",
                MailView: "side-list",
                SplitMailView: false,
                PlayNotificationSound: false,
                DeveloperMode: true,
                MailTableColumns: ["subject", "date"],
                MailTableSortColumn: "date",
                CollapsedAccountIds: [4, 9],
                OnboardingCompleted: true,
                CalendarView: "list",
                StartOnLogin: true);

            await service.SaveAsync(expected);
            var reloaded = new AppSettingsService(path, jobs);
            var actual = await reloaded.LoadAsync();

            Assert.AreEqual(expected.Theme, actual.Theme);
            Assert.AreEqual(expected.Language, actual.Language);
            Assert.AreEqual(expected.MailView, actual.MailView);
            Assert.AreEqual(expected.SplitMailView, actual.SplitMailView);
            Assert.AreEqual(expected.PlayNotificationSound, actual.PlayNotificationSound);
            CollectionAssert.AreEqual(
                expected.MailTableColumns!.ToArray(),
                actual.MailTableColumns!.ToArray());
            CollectionAssert.AreEqual(
                expected.CollapsedAccountIds!.ToArray(),
                actual.CollapsedAccountIds!.ToArray());
            Assert.AreEqual(expected.CalendarView, actual.CalendarView);
            Assert.AreEqual(expected.StartOnLogin, actual.StartOnLogin);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void AccountAvatarColorIsStableForSameIdentity()
    {
        var first = CreateAccount(displayName: "Alex Rivera");
        var second = CreateAccount(displayName: "Alex Rivera");

        Assert.AreEqual(first.AvatarColor, second.AvatarColor);
    }

    [TestMethod]
    public void MailWorkerConfigurationIgnoresNewObjectIdentity()
    {
        var first = CreateAccount(displayName: "Alex Rivera");
        var second = CreateAccount(displayName: "Alex Rivera");

        Assert.IsTrue(
            MailBackgroundMonitorService.HasSameMailConfiguration(
                first,
                second));

        second.SyncIntervalMinutes = 30;
        Assert.IsFalse(
            MailBackgroundMonitorService.HasSameMailConfiguration(
                first,
                second));
    }

    private static MailAccount CreateAccount(string displayName) =>
        new(
            7,
            "alex@example.com",
            displayName,
            "custom",
            "imap",
            "imap.example.com",
            993,
            true,
            "alex@example.com",
            "smtp.example.com",
            465,
            true,
            "alex@example.com",
            "https://dav.example.com/addressbooks/alex/",
            "alex@example.com",
            "https://dav.example.com/calendars/alex/",
            "alex@example.com",
            true,
            true,
            true,
            15,
            3,
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
}
