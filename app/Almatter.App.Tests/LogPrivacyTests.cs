using Almatter.App.Diagnostics;

namespace Almatter.App.Tests;

/// <summary>
/// The log is the file a user may be asked to send: a web address goes into
/// it without its query, which often carries an access token.
/// </summary>
public class LogPrivacyTests
{
    [Theory]
    [InlineData("https://example.com/live/latest.jpg?token=secret", "https://example.com/live/latest.jpg")]
    [InlineData("https://example.com/a.png#part", "https://example.com/a.png")]
    [InlineData("https://example.com/a.png", "https://example.com/a.png")]
    [InlineData("http://example.com:8080/x?y=1", "http://example.com:8080/x")]
    public void A_web_address_loses_its_query(string url, string expected) =>
        Assert.Equal(expected, CrashLogger.UrlForLog(url));

    [Theory]
    [InlineData("")]
    [InlineData("not an address ?token=secret")]
    public void Anything_else_is_not_written_at_all(string url) =>
        Assert.DoesNotContain("secret", CrashLogger.UrlForLog(url));
}
