using LlamaMail.Services;

namespace LlamaMail.Tests;

[TestClass]
public sealed class DavUriTests
{
    [TestMethod]
    [DataRow("https://mail.example.test/dav")]
    [DataRow("http://localhost:8080/carddav/")]
    public void TryCreateHttpAcceptsHttpEndpoints(string value)
    {
        Assert.IsTrue(DavUri.TryCreateHttp(value, out var uri));
        Assert.AreEqual(value, uri.AbsoluteUri);
    }

    [TestMethod]
    [DataRow("/dav/addressbooks/user/")]
    [DataRow("file:///tmp/calendar")]
    [DataRow("ftp://example.test/calendar")]
    [DataRow("")]
    public void TryCreateHttpRejectsNonHttpValues(string value) =>
        Assert.IsFalse(DavUri.TryCreateHttp(value, out _));

    [TestMethod]
    public void ResolveTreatsRootedDavHrefAsServerRelative()
    {
        var result = DavUri.Resolve(
            new Uri("https://mail.example.test/.well-known/carddav"),
            "/dav/addressbooks/user/");

        Assert.AreEqual(
            "https://mail.example.test/dav/addressbooks/user/",
            result.AbsoluteUri);
    }

    [TestMethod]
    public void ResolvePreservesAbsoluteHttpsHref()
    {
        var result = DavUri.Resolve(
            new Uri("https://mail.example.test/dav/"),
            "https://dav.example.test/calendars/user/");

        Assert.AreEqual(
            "https://dav.example.test/calendars/user/",
            result.AbsoluteUri);
    }

    [TestMethod]
    public void CreateHttpPreservesLiteralAtSignInRadicalePath()
    {
        var result = DavUri.CreateHttp(
            "https://mail.example.test/radicale/user@example.test/");

        Assert.AreEqual(
            "https://mail.example.test/radicale/user@example.test/",
            result.OriginalString);
    }
}
