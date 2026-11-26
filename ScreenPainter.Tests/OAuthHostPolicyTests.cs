using Screen_Painter.Services.Storage;

namespace ScreenPainter.Tests;

/// <summary>
/// Which hosts may receive the OAuth bearer token: only the account's own origin, never a host that a
/// remote listing happens to name.
/// </summary>
public class OAuthHostPolicyTests
{
    private const string ApiBase = "https://api.example.com/v1/files";

    private static Uri Allowed => OAuthHostPolicy.GetAllowedOrigin(ApiBase)!;

    [Fact]
    public void AllowedOrigin_IsSchemeHostAndPort()
    {
        Assert.Equal("https://api.example.com", Allowed.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public void ImageOnTheAccountOrigin_IsAllowed()
    {
        Assert.True(OAuthHostPolicy.IsAllowed(Allowed, "https://api.example.com/v1/img/1.jpg"));
    }

    [Fact]
    public void ImageOnAForeignHost_IsRefused()
    {
        // Regression: a listing-supplied URL like this used to receive the bearer token.
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "https://attacker.example/collect.jpg"));
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "http://attacker.example/collect.jpg"));
    }

    [Fact]
    public void ImageOnTheSameHostOnAnotherPort_IsRefused()
    {
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "https://api.example.com:8443/x.jpg"));
    }

    [Fact]
    public void HttpsAccount_CannotBeDowngradedToHttp()
    {
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "http://api.example.com/x.jpg"));
    }

    [Fact]
    public void PlainHttpOnANonLoopbackHost_IsNotAnAllowedOrigin()
    {
        Assert.Null(OAuthHostPolicy.GetAllowedOrigin("http://api.example.com/v1/files"));
    }

    [Fact]
    public void PlainHttpLoopback_IsAllowedForLocalTesting()
    {
        var allowed = OAuthHostPolicy.GetAllowedOrigin("http://localhost:5099/api/");

        Assert.NotNull(allowed);
        Assert.True(OAuthHostPolicy.IsAllowed(allowed, "http://localhost:5099/api/img/1.jpg"));
        Assert.False(OAuthHostPolicy.IsAllowed(allowed, "http://localhost:6000/api/img/1.jpg"));
    }

    [Fact]
    public void UnusableOrHostileCandidates_AreRefused()
    {
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, null));
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, ""));
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "relative/img.jpg"));
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "file:///data/local/tmp/x.jpg"));
        Assert.False(OAuthHostPolicy.IsAllowed(Allowed, "javascript:alert(1)"));
    }

    [Fact]
    public void UnknownOrigin_AllowsNothing()
    {
        Assert.False(OAuthHostPolicy.IsAllowed(null, "https://api.example.com/x.jpg"));
        Assert.Null(OAuthHostPolicy.GetAllowedOrigin(null));
        Assert.Null(OAuthHostPolicy.GetAllowedOrigin("not a url"));
    }
}
