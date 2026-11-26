using Screen_Painter.Services.Storage;

namespace ScreenPainter.Tests;

/// <summary>
/// The local folder identifier is the whole migration contract: a tree URI means SAF listing, an
/// absolute path means the legacy fallback and a one-time re-pick prompt. Getting this wrong would
/// either drop existing folders or try to read a SAF grant as a file path.
/// </summary>
public class LocalFolderAccessTests
{
    [Theory]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3APictures", true)]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3APictures%2FWalls", true)]
    [InlineData("content://com.android.providers.downloads.documents/tree/downloads", true)]
    [InlineData("content://media/external/images/media/1234", false)]
    [InlineData("/storage/emulated/0/Pictures", false)]
    [InlineData("Pictures", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSafTreeUri_RecognisesOnlyTreeUris(string? value, bool expected)
    {
        Assert.Equal(expected, LocalFolderAccess.IsSafTreeUri(value));
    }

    [Theory]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3APictures", true)]
    [InlineData("content://media/external/images/media/1234", true)]
    [InlineData("/storage/emulated/0/Pictures", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsContentUri_RecognisesContentResolverUris(string? value, bool expected)
    {
        Assert.Equal(expected, LocalFolderAccess.IsContentUri(value));
    }

    [Theory]
    [InlineData("/storage/emulated/0/Pictures", true)]
    [InlineData("/sdcard/Pictures/Walls", true)]
    // The old typed-path fallback could persist a relative path too; it is just as unreadable
    // through the document provider and needs the same one-time re-pick.
    [InlineData("Pictures/Walls", true)]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3APictures", false)]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3APictures%2FWalls", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void NeedsFolderAccessRepick_FlagsEveryNonTreeIdentifier(string? value, bool expected)
    {
        Assert.Equal(expected, LocalFolderAccess.NeedsFolderAccessRepick(value));
    }

    [Fact]
    public void NormalizeIdentifier_RemovesTrailingSeparatorAndWhitespace()
    {
        const string treeUri = "content://com.android.externalstorage.documents/tree/primary%3APictures";

        Assert.Equal(treeUri, LocalFolderAccess.NormalizeIdentifier($"  {treeUri}/  "));
        Assert.Equal(string.Empty, LocalFolderAccess.NormalizeIdentifier(null));
        Assert.Equal(string.Empty, LocalFolderAccess.NormalizeIdentifier("   "));
    }
}
