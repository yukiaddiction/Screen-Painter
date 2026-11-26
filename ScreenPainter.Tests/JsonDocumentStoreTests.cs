using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;
using Screen_Painter.Services.Storage;

namespace ScreenPainter.Tests;

/// <summary>
/// The document-level persistence policy. Unlike the list repositories, a document store is
/// configured per file: a cache may treat every bad read as "nothing stored", while a file holding
/// user data must latch saves after a read that failed for a reason other than corruption.
/// </summary>
public class JsonDocumentStoreTests
{
    private sealed class Document
    {
        public string? Name { get; set; }
        public List<string> Items { get; set; } = new();
    }

    private static JsonDocumentStoreOptions Options(
        bool quarantineOnCorruptJson = true,
        bool blockSaveAfterFailedLoad = true,
        bool indented = false,
        int quarantineRetention = 3)
        => new()
        {
            QuarantineOnCorruptJson = quarantineOnCorruptJson,
            BlockSaveAfterFailedLoad = blockSaveAfterFailedLoad,
            Indented = indented,
            QuarantineRetention = quarantineRetention,
        };

    private static JsonDocumentStore<Document> NewStore(string path, JsonDocumentStoreOptions options)
        => new(path, options, SystemFileStore.Instance, NullLogger.Instance);

    /// <summary>
    /// A filesystem whose reads fail the way a transient IO error does. Writes and moves are counted
    /// rather than performed, so a refused save is observable as zero side effects.
    /// </summary>
    private sealed class FlakyReadStore : IFileStore
    {
        public bool FailReads { get; set; } = true;

        public int Writes { get; private set; }

        public int Moves { get; private set; }

        public bool Exists(string path) => true;

        public Task<string> ReadAllTextAsync(string path)
            => FailReads
                ? throw new IOException("disk went away")
                : Task.FromResult("{}");

        public Task WriteAllTextAsync(string path, string contents)
        {
            Writes++;
            return Task.CompletedTask;
        }

        public void Move(string source, string destination, bool overwrite) => Moves++;

        public void Replace(string source, string destination, string? backup) => Moves++;

        public IEnumerable<string> ListFiles(string directory, string searchPattern) => Array.Empty<string>();

        public void Delete(string path)
        {
        }
    }

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sp-jsondocumentstoretests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task AHealthyDocument_RoundTripsThroughSaveAndLoad()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            var store = NewStore(path, Options());

            await store.SaveAsync(new Document { Name = "gallery", Items = { "a", "b" } });
            var loaded = await store.LoadAsync();

            Assert.NotNull(loaded);
            Assert.Equal("gallery", loaded!.Name);
            Assert.Equal(new[] { "a", "b" }, loaded.Items);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AMissingFile_LoadsAsNoDocumentAndStaysMissing()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "missing.json");
            var store = NewStore(path, Options());

            Assert.Null(await store.LoadAsync());
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ACorruptFile_IsQuarantinedUnderATimestampedName()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            await File.WriteAllTextAsync(path, "{ this is not json");

            var store = NewStore(path, Options());
            Assert.Null(await store.LoadAsync());

            Assert.False(File.Exists(path));
            var quarantined = Directory.GetFiles(dir, "manifest.json.corrupt-*");
            Assert.Single(quarantined);
            Assert.Matches(@"manifest\.json\.corrupt-\d{14}$", quarantined[0]);
            Assert.Contains("not json", await File.ReadAllTextAsync(quarantined[0]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ACorruptFile_WithQuarantineDisabled_IsLeftForTheNextSave()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            await File.WriteAllTextAsync(path, "not json");

            var store = NewStore(path, Options(quarantineOnCorruptJson: false));
            Assert.Null(await store.LoadAsync());

            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(dir, "manifest.json.corrupt-*"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task QuarantinedCopies_ArePrunedToTheConfiguredRetention()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            for (int i = 1; i <= 3; i++)
                await File.WriteAllTextAsync(Path.Combine(dir, $"manifest.json.corrupt-2020010100000{i}"), "old");
            await File.WriteAllTextAsync(path, "not json either");

            var store = NewStore(path, Options(quarantineRetention: 2));
            await store.LoadAsync();

            var quarantined = Directory.GetFiles(dir, "manifest.json.corrupt-*");
            Assert.Equal(2, quarantined.Length);
            Assert.Contains(quarantined, q => q.EndsWith("manifest.json.corrupt-20200101000003", StringComparison.Ordinal));
            Assert.DoesNotContain(quarantined, q => q.EndsWith("manifest.json.corrupt-20200101000001", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ATransientReadFailure_IsNotReportedAsAnEmptyDocument()
    {
        var files = new FlakyReadStore();
        var store = new JsonDocumentStore<Document>(
            "manifest.json", Options(), files, NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => store.LoadAsync());

        // A transient IO error is not corruption: nothing may be quarantined or overwritten.
        Assert.Equal(0, files.Moves);
        Assert.Equal(0, files.Writes);
    }

    [Fact]
    public async Task WhenBlockingIsEnabled_ASaveAfterAFailedRead_LeavesTheFileAlone()
    {
        var files = new FlakyReadStore();
        var store = new JsonDocumentStore<Document>(
            "manifest.json", Options(blockSaveAfterFailedLoad: true), files, NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => store.LoadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(new Document { Name = "new" }));

        Assert.Equal(0, files.Writes);
        Assert.Equal(0, files.Moves);
    }

    [Fact]
    public async Task WhenBlockingIsDisabled_ASaveAfterAFailedRead_StillWrites()
    {
        var files = new FlakyReadStore();
        var store = new JsonDocumentStore<Document>(
            "manifest.json", Options(blockSaveAfterFailedLoad: false), files, NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => store.LoadAsync());
        await store.SaveAsync(new Document { Name = "new" });

        Assert.Equal(1, files.Writes);
        Assert.Equal(1, files.Moves);
    }

    [Fact]
    public async Task ASuccessfulLoad_ReleasesTheSaveBlock()
    {
        var files = new FlakyReadStore();
        var store = new JsonDocumentStore<Document>(
            "manifest.json", Options(blockSaveAfterFailedLoad: true), files, NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => store.LoadAsync());
        files.FailReads = false;

        Assert.NotNull(await store.LoadAsync());
        await store.SaveAsync(new Document { Name = "recovered" });

        Assert.Equal(1, files.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Indentation_MatchesTheConfiguredOption(bool indented)
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            var store = NewStore(path, Options(indented: indented));

            await store.SaveAsync(new Document { Name = "gallery", Items = { "one", "two" } });
            string json = await File.ReadAllTextAsync(path);

            Assert.StartsWith("{", json);
            Assert.Equal(indented, json.Contains('\n'));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
