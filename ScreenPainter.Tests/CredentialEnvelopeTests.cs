using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Screen_Painter.Services.Security;

namespace ScreenPainter.Tests;

/// <summary>
/// The credential envelope. The defect: SP1 used the master key directly for both AES and HMAC and
/// did not authenticate the IV.
/// </summary>
public class CredentialEnvelopeTests
{
    private static byte[] Master() => SHA256.HashData(Encoding.UTF8.GetBytes("unit-test-master-key"));

    [Fact]
    public void ARoundTrip_ReturnsTheOriginalText()
    {
        var master = Master();
        var envelope = CredentialEnvelope.Encrypt(master, "correct horse battery staple");

        Assert.StartsWith(CredentialEnvelope.PrefixV2, envelope);
        Assert.Equal("correct horse battery staple", CredentialEnvelope.Decrypt(master, envelope));
    }

    [Fact]
    public void AnEmptySecret_RoundTrips()
    {
        var master = Master();
        Assert.Equal(string.Empty, CredentialEnvelope.Decrypt(master, CredentialEnvelope.Encrypt(master, string.Empty)));
    }

    [Fact]
    public void AnotherMasterKey_CannotOpenIt()
    {
        var envelope = CredentialEnvelope.Encrypt(Master(), "secret");
        var other = SHA256.HashData(Encoding.UTF8.GetBytes("a different master"));

        Assert.Null(CredentialEnvelope.Decrypt(other, envelope));
    }

    [Fact]
    public void ATamperedCiphertext_IsRejected()
    {
        var master = Master();
        var envelope = CredentialEnvelope.Encrypt(master, "secret");
        var bytes = Convert.FromBase64String(envelope.Substring(CredentialEnvelope.PrefixV2.Length));
        bytes[^1] ^= 0xFF;

        Assert.Null(CredentialEnvelope.Decrypt(master, CredentialEnvelope.PrefixV2 + Convert.ToBase64String(bytes)));
    }

    [Fact]
    public void ATamperedIv_IsRejected()
    {
        // SP1 authenticated only the ciphertext, so flipping the IV still verified and changed the
        // first plaintext block. SP2 authenticates the IV with the ciphertext.
        var master = Master();
        var envelope = CredentialEnvelope.Encrypt(master, "secret");
        var bytes = Convert.FromBase64String(envelope.Substring(CredentialEnvelope.PrefixV2.Length));
        bytes[0] ^= 0xFF;

        Assert.Null(CredentialEnvelope.Decrypt(master, CredentialEnvelope.PrefixV2 + Convert.ToBase64String(bytes)));
    }

    [Fact]
    public void GarbageIsRejectedWithoutThrowing()
    {
        var master = Master();

        Assert.Null(CredentialEnvelope.Decrypt(master, null));
        Assert.Null(CredentialEnvelope.Decrypt(master, string.Empty));
        Assert.Null(CredentialEnvelope.Decrypt(master, "not-an-envelope"));
        Assert.Null(CredentialEnvelope.Decrypt(master, CredentialEnvelope.PrefixV2 + "%%%not base64%%%"));
        Assert.Null(CredentialEnvelope.Decrypt(master, CredentialEnvelope.PrefixV2 + "AAAA"));
    }

    [Fact]
    public void TheSubkeysAreIndependentOfTheMasterAndOfEachOther()
    {
        var master = Master();
        var enc = CredentialEnvelope.DeriveEncryptionKey(master);
        var mac = CredentialEnvelope.DeriveMacKey(master);

        Assert.Equal(32, enc.Length);
        Assert.Equal(32, mac.Length);
        Assert.NotEqual(Convert.ToBase64String(master), Convert.ToBase64String(enc));
        Assert.NotEqual(Convert.ToBase64String(enc), Convert.ToBase64String(mac));
    }

    [Fact]
    public void EnvelopeDetection_RecognisesBothVersions()
    {
        Assert.True(CredentialEnvelope.IsEnvelope("SP1:abc"));
        Assert.True(CredentialEnvelope.IsEnvelope("SP2:abc"));
        Assert.False(CredentialEnvelope.IsEnvelope("a legacy GUID key"));
        Assert.False(CredentialEnvelope.IsEnvelope(string.Empty));
        Assert.False(CredentialEnvelope.IsEnvelope(null));
    }

    /// <summary>An envelope written by the previous version, reproduced exactly.</summary>
    private static string LegacyEncrypt(byte[] masterKey, string plainText)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var iv = new byte[16];
        RandomNumberGenerator.Fill(iv);

        byte[] cipherBytes;
        using (var aes = Aes.Create())
        {
            aes.Key = masterKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var encryptor = aes.CreateEncryptor();
            using var ms = new MemoryStream();
            using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
            {
                cs.Write(plainBytes, 0, plainBytes.Length);
            }
            cipherBytes = ms.ToArray();
        }

        using var hmac = new HMACSHA256(masterKey);
        var mac = hmac.ComputeHash(cipherBytes);

        using var combined = new MemoryStream();
        combined.Write(iv, 0, iv.Length);
        combined.Write(mac, 0, mac.Length);
        combined.Write(cipherBytes, 0, cipherBytes.Length);
        return CredentialEnvelope.PrefixV1 + Convert.ToBase64String(combined.ToArray());
    }

    [Fact]
    public void ALegacyEnvelope_IsStillReadable()
    {
        // Accounts saved before the key split must keep working; dropping SP1 would make every
        // stored credential unreadable.
        var master = Master();
        var legacy = LegacyEncrypt(master, "old-password");

        Assert.Equal("old-password", CredentialEnvelope.Decrypt(master, legacy));
    }
}
