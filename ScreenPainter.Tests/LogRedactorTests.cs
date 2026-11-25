using Screen_Painter.Services.Logging;

namespace ScreenPainter.Tests;

/// <summary>
/// Credential redaction for logs. The defect: WebDAV URLs (which can embed user:pass) and signed
/// query strings went to a plain-text log file and the in-app log viewer verbatim.
/// </summary>
public class LogRedactorTests
{
    [Fact]
    public void CredentialsInTheUrl_AreRemovedFromFreeText()
    {
        var line = "GET https://bob:hunter2@dav.example.com/photos/a.jpg failed";

        var redacted = LogRedactor.Text(line);

        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("bob:", redacted);
        Assert.Contains("https://<redacted>@dav.example.com/photos/a.jpg", redacted);
    }

    [Fact]
    public void AUsernameWithoutPassword_IsRemovedToo()
    {
        Assert.DoesNotContain("bob@", LogRedactor.Text("url: https://bob@dav.example.com/x"));
    }

    [Fact]
    public void SignedQueryStrings_AreReplaced()
    {
        var line = "download https://bucket.s3.example.com/p.jpg?X-Amz-Signature=deadbeef&X-Amz-Credential=abc";

        var redacted = LogRedactor.Text(line);

        Assert.DoesNotContain("deadbeef", redacted);
        Assert.DoesNotContain("X-Amz-Credential", redacted);
        Assert.Contains("https://bucket.s3.example.com/p.jpg?<redacted>", redacted);
    }

    [Fact]
    public void ProseWithoutUrls_IsUnchanged()
    {
        Assert.Equal("Cache refill finished — downloaded: 3", LogRedactor.Text("Cache refill finished — downloaded: 3"));
        Assert.Equal(string.Empty, LogRedactor.Text(null));
    }

    [Fact]
    public void Url_KeepsSchemeHostAndPath()
    {
        Assert.Equal(
            "https://dav.example.com/photos/a.jpg",
            LogRedactor.Url("https://dav.example.com/photos/a.jpg"));
    }

    [Fact]
    public void Url_DropsUserInfo()
    {
        Assert.Equal(
            "https://dav.example.com/photos/",
            LogRedactor.Url("https://bob:hunter2@dav.example.com/photos/"));
    }

    [Fact]
    public void Url_MarksAQueryStringWithoutShowingIt()
    {
        var safe = LogRedactor.Url("https://bucket.example.com/p.jpg?sig=deadbeef");

        Assert.Equal("https://bucket.example.com/p.jpg?<redacted>", safe);
        Assert.DoesNotContain("deadbeef", safe);
    }

    [Fact]
    public void Url_KeepsANonDefaultPort()
    {
        Assert.Equal("http://localhost:8080/dav/x", LogRedactor.Url("http://bob:pw@localhost:8080/dav/x"));
    }

    [Fact]
    public void Url_OfSomethingThatIsNotAUrl_FallsBackToTextRedaction()
    {
        Assert.Equal("not a url", LogRedactor.Url("not a url"));
        Assert.Equal(string.Empty, LogRedactor.Url(null));
    }
}
