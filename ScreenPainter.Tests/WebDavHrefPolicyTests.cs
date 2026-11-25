using Screen_Painter.Services.Storage;

namespace ScreenPainter.Tests;

/// <summary>
/// The one rule in the WebDAV provider that must never be wrong: which URLs may receive the
/// account's Basic credentials. A listing is attacker-influenced in the sense that it comes from
/// a server, so an absolute href pointing somewhere else must never become a request.
/// </summary>
public class WebDavHrefPolicyTests
{
    private const string AccountUrl = "https://dav.example.com/remote.php/dav/files/me/pictures/";

    private static Uri Origin => WebDavHrefPolicy.GetOrigin(AccountUrl)!;

    [Fact]
    public void Origin_IsSchemeHostAndPort()
    {
        Assert.Equal("https://dav.example.com", Origin.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public void Origin_OfANonHttpUrl_IsUnknown()
    {
        Assert.Null(WebDavHrefPolicy.GetOrigin("ftp://dav.example.com/x"));
        Assert.Null(WebDavHrefPolicy.GetOrigin("not a url"));
        Assert.Null(WebDavHrefPolicy.GetOrigin(null));
    }

    [Fact]
    public void RelativeHref_ResolvesAgainstTheRequestedDirectory()
    {
        var resolved = WebDavHrefPolicy.Resolve(Origin, AccountUrl, "sunset.jpg");

        Assert.NotNull(resolved);
        Assert.Equal("https://dav.example.com/remote.php/dav/files/me/pictures/sunset.jpg", resolved!.ToString());
    }

    [Fact]
    public void RelativeHref_ResolvesAgainstADirectoryWithoutATrailingSlash()
    {
        var resolved = WebDavHrefPolicy.Resolve(
            Origin, "https://dav.example.com/remote.php/dav/files/me/pictures", "sunset.jpg");

        Assert.NotNull(resolved);
        Assert.Equal("https://dav.example.com/remote.php/dav/files/me/pictures/sunset.jpg", resolved!.ToString());
    }

    [Fact]
    public void AbsoluteHrefOnTheAccountOrigin_IsAccepted()
    {
        var resolved = WebDavHrefPolicy.Resolve(
            Origin, AccountUrl, "https://dav.example.com/remote.php/dav/files/me/pictures/sunset.jpg");

        Assert.NotNull(resolved);
    }

    [Fact]
    public void AbsoluteHrefOnAForeignHost_IsIgnored()
    {
        // The regression: this href used to be fetched with the account's credentials attached.
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "http://attacker.example/collect.jpg"));
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "https://attacker.example/collect.jpg"));
    }

    [Fact]
    public void AbsoluteHrefOnAForeignPort_IsIgnored()
    {
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "https://dav.example.com:8443/x.jpg"));
    }

    [Fact]
    public void HttpsAccount_CannotBeDowngradedToHttpOnTheSameHost()
    {
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "http://dav.example.com/x.jpg"));
    }

    [Fact]
    public void NonHttpHref_IsIgnored()
    {
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "file:///etc/passwd"));
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "ftp://dav.example.com/x.jpg"));
    }

    [Fact]
    public void EmptyOrMalformedHref_IsIgnored()
    {
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, null));
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "  "));
        Assert.Null(WebDavHrefPolicy.Resolve(Origin, AccountUrl, "http://[::1"));
    }

    [Fact]
    public void UnknownOrigin_MatchesNothing()
    {
        Assert.False(WebDavHrefPolicy.IsSameOrigin(null, AccountUrl));
        Assert.Null(WebDavHrefPolicy.Resolve(null, AccountUrl, "sunset.jpg"));
    }

    [Fact]
    public void PlainHttpLoopbackAccount_StaysUsable()
    {
        // A local test server has no TLS to offer; requiring https here would make it unusable.
        var origin = WebDavHrefPolicy.GetOrigin("http://localhost:8080/dav/");

        Assert.NotNull(origin);
        Assert.Equal("http://localhost:8080", origin!.GetLeftPart(UriPartial.Authority));
        Assert.NotNull(WebDavHrefPolicy.Resolve(origin, "http://localhost:8080/dav/", "sunset.jpg"));
    }
}
