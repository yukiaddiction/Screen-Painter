using System;
using System.IO;
using System.Threading.Tasks;
using Screen_Painter.Models;
using Screen_Painter.Services.Storage;

namespace ScreenPainter.Tests;

public class CloudFolderIndexCacheTests : IDisposable
{
    private readonly string _tempDir;

    public CloudFolderIndexCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "sp_folder_index_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task PersistsAcrossInstancesAndRespectsTtl()
    {
        var now = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var folder = new FolderSource { Id = "f1", Name = "Photos", Type = StorageType.WebDav, PathOrUrl = "https://nas/photos/" };
        var expected = new[] { "https://nas/photos/1.jpg", "https://nas/photos/2.jpg" };

        var writer = new CloudFolderIndexCache(_tempDir, TimeSpan.FromHours(6), utcNow: () => now);
        await writer.StoreAsync(StorageType.WebDav, folder, "https://nas/photos/", expected);

        // New instance simulates an Android process restart (empty RAM cache, reads from disk).
        var readerAfterRestart = new CloudFolderIndexCache(_tempDir, TimeSpan.FromHours(6), utcNow: () => now.AddHours(2));
        var loaded = await readerAfterRestart.TryGetAsync(StorageType.WebDav, folder, "https://nas/photos/");

        Assert.NotNull(loaded);
        Assert.Equal(expected, loaded);

        // Expired past 6h TTL returns null.
        var expiredReader = new CloudFolderIndexCache(_tempDir, TimeSpan.FromHours(6), utcNow: () => now.AddHours(7));
        Assert.Null(await expiredReader.TryGetAsync(StorageType.WebDav, folder, "https://nas/photos/"));
    }

    [Fact]
    public async Task Invalidate_RemovesBothMemoryAndDiskEntries()
    {
        var now = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var folder = new FolderSource { Id = "f2", Name = "OAuth", Type = StorageType.OAuthCloud, PathOrUrl = "https://api.example.com/files" };

        var cache = new CloudFolderIndexCache(_tempDir, TimeSpan.FromHours(6), utcNow: () => now);
        await cache.StoreAsync(StorageType.OAuthCloud, folder, folder.PathOrUrl, new[] { "https://api.example.com/1.jpg" });

        cache.Invalidate(StorageType.OAuthCloud, folder, folder.PathOrUrl);

        Assert.Null(await cache.TryGetAsync(StorageType.OAuthCloud, folder, folder.PathOrUrl));

        var coldReader = new CloudFolderIndexCache(_tempDir, TimeSpan.FromHours(6), utcNow: () => now);
        Assert.Null(await coldReader.TryGetAsync(StorageType.OAuthCloud, folder, folder.PathOrUrl));
    }
}
