using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// The persistent start of the repeat rule: what has been applied, in what order, and whether it is
/// still remembered after the service restarts.
/// </summary>
public class RecentImageHistoryTests : IDisposable
{
    private readonly string _dir;
    private readonly string _filePath;

    public RecentImageHistoryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "screenpainter-history-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_dir);
        _filePath = Path.Combine(_dir, "recent_images.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must never fail the suite.
        }

        GC.SuppressFinalize(this);
    }

    private RecentImageHistory CreateStore(TimeSpan? maxAge = null, int maxEntries = 50)
        => new(_filePath, NullLogger<RecentImageHistory>.Instance, maxAge ?? TimeSpan.FromHours(24), maxEntries);

    [Fact]
    public async Task GetRecentShown_EmptyCollection_ReturnsNothing()
    {
        var store = CreateStore();

        Assert.Empty(await store.GetRecentShownAsync("collection-1", 10));
    }

    [Fact]
    public async Task GetRecentShown_ReturnsNewestFirst()
    {
        var store = CreateStore();

        await store.RecordAppliedAsync("c1", "/pics/first.jpg");
        await store.RecordAppliedAsync("c1", "/pics/second.jpg");
        await store.RecordAppliedAsync("c1", "/pics/third.jpg");

        var history = await store.GetRecentShownAsync("c1", 10);

        Assert.Equal(3, history.Count);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/third.jpg"), history[0].Key);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/first.jpg"), history[2].Key);
    }

    [Fact]
    public async Task RecordApplied_SamePictureTwice_KeepsOneEntryAndMovesItToFront()
    {
        var store = CreateStore();

        await store.RecordAppliedAsync("c1", "/pics/a.jpg");
        await store.RecordAppliedAsync("c1", "/pics/b.jpg");
        await store.RecordAppliedAsync("c1", "/pics/a.jpg");

        var history = await store.GetRecentShownAsync("c1", 10);

        Assert.Equal(2, history.Count);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/a.jpg"), history[0].Key);
    }

    [Fact]
    public async Task HistorySurvivesARestart()
    {
        var first = CreateStore();
        await first.RecordAppliedAsync("c1", "/pics/a.jpg");
        await first.RecordAppliedAsync("c1", "/pics/b.jpg");

        // A brand-new instance is what the foreground service gets after Android restarts it.
        var afterRestart = CreateStore();
        var history = await afterRestart.GetRecentShownAsync("c1", 10);

        Assert.Equal(2, history.Count);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/b.jpg"), history[0].Key);
    }

    [Fact]
    public async Task HistoriesAreKeptPerCollection()
    {
        var store = CreateStore();

        await store.RecordAppliedAsync("c1", "/pics/a.jpg");
        await store.RecordAppliedAsync("c2", "/pics/b.jpg");

        var first = await store.GetRecentShownAsync("c1", 10);
        var second = await store.GetRecentShownAsync("c2", 10);

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/a.jpg"), first[0].Key);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/b.jpg"), second[0].Key);
    }

    [Fact]
    public async Task GetRecentShown_HonoursTheEntryLimit()
    {
        var store = CreateStore();

        for (int i = 0; i < 10; i++)
        {
            await store.RecordAppliedAsync("c1", $"/pics/{i}.jpg");
        }

        Assert.Equal(3, (await store.GetRecentShownAsync("c1", 3)).Count);
    }

    [Fact]
    public async Task RecordApplied_KeepsOnlyTheNewestEntries()
    {
        var store = CreateStore(maxEntries: 2);

        await store.RecordAppliedAsync("c1", "/pics/a.jpg");
        await store.RecordAppliedAsync("c1", "/pics/b.jpg");
        await store.RecordAppliedAsync("c1", "/pics/c.jpg");

        var history = await store.GetRecentShownAsync("c1", 10);

        Assert.Equal(2, history.Count);
        Assert.Equal(ImageIdentity.FromFilePath("/pics/c.jpg"), history[0].Key);
    }

    [Fact]
    public async Task GetRecentShown_DropsEntriesOlderThanTheMaxAge()
    {
        var store = CreateStore(maxAge: TimeSpan.FromHours(1));

        await store.RecordAppliedAsync("c1", "/pics/a.jpg");
        await store.RecordAppliedAsync("c1", "/pics/b.jpg");

        BackdateStoredEntries(TimeSpan.FromHours(5));

        // A fresh instance re-reads the file, the way the service does after a restart.
        var afterRestart = CreateStore(maxAge: TimeSpan.FromHours(1));

        Assert.Empty(await afterRestart.GetRecentShownAsync("c1", 10));
    }

    /// <summary>Rewrites the stored file as if the entries had been recorded hours earlier.</summary>
    private void BackdateStoredEntries(TimeSpan age)
    {
        var state = JsonSerializer.Deserialize<Dictionary<string, List<RecentImageEntry>>>(
            File.ReadAllText(_filePath));

        Assert.NotNull(state);

        foreach (var entries in state!.Values)
        {
            foreach (var entry in entries)
            {
                entry.AppliedAtUtc = entry.AppliedAtUtc.Subtract(age);
            }
        }

        File.WriteAllText(_filePath, JsonSerializer.Serialize(state));
    }

    [Fact]
    public async Task RecordApplied_CloudCacheFile_KeysOffTheEmbeddedHash()
    {
        var store = CreateStore();
        var remoteId = "/photos/holiday/pic 1.jpg";
        var cacheDir = Path.Combine(_dir, "collection_cache", "c1");
        Directory.CreateDirectory(cacheDir);
        var cachedPath = Path.Combine(cacheDir, $"{ImageKey.Compute(remoteId)}.jpg");

        await store.RecordAppliedAsync("c1", cachedPath);

        var history = await store.GetRecentShownAsync("c1", 10);

        // The same picture downloaded again lands under the same name, so the memory still matches.
        Assert.Equal(ImageKey.Compute(remoteId), history[0].Key);
    }

    [Fact]
    public async Task RecordApplied_IgnoresEmptyInput()
    {
        var store = CreateStore();

        await store.RecordAppliedAsync(string.Empty, "/pics/a.jpg");
        await store.RecordAppliedAsync("c1", null);
        await store.RecordAppliedAsync("c1", string.Empty);

        Assert.Empty(await store.GetRecentShownAsync("c1", 10));
    }

    [Fact]
    public async Task CorruptFile_StartsFreshInsteadOfThrowing()
    {
        File.WriteAllText(_filePath, "{ not json at all");
        var store = CreateStore();

        await store.RecordAppliedAsync("c1", "/pics/a.jpg");

        Assert.Single(await store.GetRecentShownAsync("c1", 10));
    }

    [Fact]
    public async Task PruneToValidIds_DropsDeletedCollectionsOnly()
    {
        var store = CreateStore();
        await store.RecordAppliedAsync("kept", "/pics/a.jpg");
        await store.RecordAppliedAsync("deleted", "/pics/b.jpg");

        await store.PruneToValidIdsAsync(new List<string> { "kept" });

        Assert.Single(await store.GetRecentShownAsync("kept", 10));
        Assert.Empty(await store.GetRecentShownAsync("deleted", 10));
    }

    [Fact]
    public async Task RecordApplied_ConcurrentCalls_KeepEveryEntry()
    {
        var store = CreateStore();

        var writes = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            var path = $"/pics/{i}.jpg";
            writes.Add(store.RecordAppliedAsync("c1", path));
        }

        await Task.WhenAll(writes);

        Assert.Equal(20, (await store.GetRecentShownAsync("c1", 50)).Count);
    }
}
