using LlamaMail.Infrastructure.Background;

namespace LlamaMail.Tests;

[TestClass]
public sealed class SynchronizationIsolationTests
{
    [TestMethod]
    public async Task FailureInOneAccountModuleDoesNotCancelOtherModules()
    {
        var runner = new BackgroundJobRunner(maximumConcurrency: 3);
        var mailCompleted = false;
        var calendarCompleted = false;

        var failingCardDav = runner.RunAsync(
            "carddav:account-1",
            _ => Task.FromException(
                new HttpRequestException("403 Forbidden")));
        var successfulMail = runner.RunAsync(
            "imap:account-2",
            async token =>
            {
                await Task.Delay(10, token);
                mailCompleted = true;
            });
        var successfulCalendar = runner.RunAsync(
            "caldav:account-3",
            async token =>
            {
                await Task.Delay(10, token);
                calendarCompleted = true;
            });

        try
        {
            await failingCardDav;
            Assert.Fail("The simulated CardDAV operation should fail.");
        }
        catch (HttpRequestException)
        {
            // Expected: this failure belongs only to account 1/CardDAV.
        }

        await Task.WhenAll(successfulMail, successfulCalendar);

        Assert.IsTrue(mailCompleted);
        Assert.IsTrue(calendarCompleted);
        await runner.ShutdownAsync();
    }
}
