using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;

namespace ScreenPainter.Tests;

/// <summary>
/// The read-failure policy of the JSON repositories. The defect these tests pin: every failure —
/// including a transient filesystem error — was treated as "the file is corrupt", the file was
/// moved aside, and the next save wrote a fresh list over the user's real data.
/// </summary>
public class JsonFileRepositoryTests
{
    private sealed class Item
    {
        public string? Id { get; set; }
    }

    private sealed class Repo : JsonFileRepository
    {
        public Repo(string path, IFileStore files) : base(path, NullLoggerFactory.Instance, files)
        {
        }

        public Task<List<Item>> LoadAsync() => ReadAsync<Item>();

        public Task SaveAsync() => ReadModifyWriteAsync<Item>(items =>
        {
            items.Add(new Item { Id = "new" });
            return items;
        });
    }

    /// <summary>A store whose reads fail the way a transient filesystem error does.</summary>
    private sealed class FailingReadStore : IFileStore
    {
        public int Writes { get; private set; }

        public int Moves { get; private set; }

        public bool Exists(string path) => true;

        public Task<string> ReadAllTextAsync(string path) => throw new IOException("disk went away");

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
        string dir = Path.Combine(Path.GetTempPath(), "sp-jsonrepostests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task ATransientReadFailure_IsNotReportedAsAnEmptyList()
    {
        var repo = new Repo("accounts.json", new FailingReadStore());

        await Assert.ThrowsAsync<IOException>(() => repo.LoadAsync());
    }

    [Fact]
    public async Task ASaveAfterAFailedRead_LeavesTheFileAlone()
    {
        var store = new FailingReadStore();
        var repo = new Repo("accounts.json", store);

        await Assert.ThrowsAsync<IOException>(() => repo.LoadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveAsync());

        Assert.Equal(0, store.Writes);
        Assert.Equal(0, store.Moves);
    }

    [Fact]
    public async Task ACorruptFile_IsQuarantinedUnderATimestampedName()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "collections.json");
            await File.WriteAllTextAsync(path, "{ this is not json");

            var repo = new Repo(path, SystemFileStore.Instance);
            var items = await repo.LoadAsync();

            Assert.Empty(items);
            Assert.False(File.Exists(path));

            var quarantined = Directory.GetFiles(dir, "collections.json.corrupt-*");
            Assert.Single(quarantined);
            Assert.Matches(@"collections\.json\.corrupt-\d{14}$", quarantined[0]);
            Assert.Contains("not json", await File.ReadAllTextAsync(quarantined[0]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task QuarantinedCopies_ArePrunedToTheMostRecentThree()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "collections.json");
            for (int i = 1; i <= 4; i++)
                await File.WriteAllTextAsync(Path.Combine(dir, $"collections.json.corrupt-2020010100000{i}"), "old");
            await File.WriteAllTextAsync(path, "not json either");

            var repo = new Repo(path, SystemFileStore.Instance);
            await repo.LoadAsync();

            var quarantined = Directory.GetFiles(dir, "collections.json.corrupt-*");
            Assert.Equal(3, quarantined.Length);
            Assert.Contains(quarantined, q => q.EndsWith("collections.json.corrupt-20200101000004", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AHealthyFile_RoundTripsThroughSaveAndLoad()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "framing_overrides.json");
            var repo = new Repo(path, SystemFileStore.Instance);

            await repo.SaveAsync();
            var items = await repo.LoadAsync();

            Assert.Single(items);
            Assert.Equal("new", items[0].Id);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
