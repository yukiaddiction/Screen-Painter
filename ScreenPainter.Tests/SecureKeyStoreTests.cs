using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Security;

namespace ScreenPainter.Tests;

/// <summary>
/// The master-key policy. The defect these tests pin: any failure while reading the key generated
/// and stored a replacement, which made every credential already encrypted under the real key
/// permanently unreadable.
/// </summary>
public class SecureKeyStoreTests
{
    private sealed class FakeStorage : ISecureStorageFacade
    {
        public string? StoredValue { get; set; }

        public Exception? GetFailure { get; set; }

        public Exception? SetFailure { get; set; }

        public int Sets { get; private set; }

        public Task<string?> GetAsync(string key)
            => GetFailure is null ? Task.FromResult(StoredValue) : Task.FromException<string?>(GetFailure);

        public Task SetAsync(string key, string value)
        {
            if (SetFailure is not null)
                return Task.FromException(SetFailure);

            Sets++;
            StoredValue = value;
            return Task.CompletedTask;
        }

        public void Remove(string key) => StoredValue = null;
    }

    private static SecureKeyStore Store(FakeStorage storage)
        => new(storage, NullLogger.Instance);

    [Fact]
    public async Task AReadFailure_ThrowsAndNeverWritesAReplacementKey()
    {
        var storage = new FakeStorage { GetFailure = new InvalidOperationException("keystore unavailable") };
        var store = Store(storage);

        await Assert.ThrowsAsync<SecureStorageUnavailableException>(() => store.GetEncryptionKeyAsync());

        Assert.Equal(0, storage.Sets);
        Assert.Null(storage.StoredValue);
    }

    [Fact]
    public async Task AMissingKey_IsCreatedOnceAndThenCached()
    {
        var storage = new FakeStorage();
        var store = Store(storage);

        var first = await store.GetEncryptionKeyAsync();
        var second = await store.GetEncryptionKeyAsync();

        Assert.Equal(32, first.Length);
        Assert.Same(first, second);
        Assert.Equal(1, storage.Sets);
        Assert.False(string.IsNullOrEmpty(storage.StoredValue));
    }

    [Fact]
    public async Task AStoredKey_IsReusedAndNotReplaced()
    {
        var expected = RandomNumberGenerator.GetBytes(32);
        var storage = new FakeStorage { StoredValue = Convert.ToBase64String(expected) };
        var store = Store(storage);

        var key = await store.GetEncryptionKeyAsync();

        Assert.Equal(expected, key);
        Assert.Equal(0, storage.Sets);
    }

    [Fact]
    public async Task AKeyThatCannotBeParsed_IsReportedAndNotReplaced()
    {
        var storage = new FakeStorage { StoredValue = "%%% not base64 %%%" };
        var store = Store(storage);

        await Assert.ThrowsAsync<SecureStorageUnavailableException>(() => store.GetEncryptionKeyAsync());

        Assert.Equal(0, storage.Sets);
        Assert.Equal("%%% not base64 %%%", storage.StoredValue);
    }

    [Fact]
    public async Task AKeyOfTheWrongLength_IsReportedAndNotReplaced()
    {
        var storage = new FakeStorage { StoredValue = Convert.ToBase64String(new byte[16]) };
        var store = Store(storage);

        await Assert.ThrowsAsync<SecureStorageUnavailableException>(() => store.GetEncryptionKeyAsync());

        Assert.Equal(0, storage.Sets);
    }

    [Fact]
    public async Task ANewKeyThatCannotBePersisted_IsNotCached()
    {
        var storage = new FakeStorage { SetFailure = new InvalidOperationException("keystore unavailable") };
        var store = Store(storage);

        await Assert.ThrowsAsync<SecureStorageUnavailableException>(() => store.GetEncryptionKeyAsync());

        // A second attempt must try storage again rather than reuse a key that was never saved.
        await Assert.ThrowsAsync<SecureStorageUnavailableException>(() => store.GetEncryptionKeyAsync());
        Assert.Null(storage.StoredValue);
    }
}
