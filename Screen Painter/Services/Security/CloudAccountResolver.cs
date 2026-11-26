using System;
using System.Collections.Generic;
using System.Linq;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Security;

/// <summary>
/// Resolves a cloud folder browser's credentials from its navigation route. With an account id the
/// account record wins on every navigation, so Settings edits apply immediately; routes without
/// one fall back to the legacy encrypted envelopes carried on the route itself.
/// </summary>
public static class CloudAccountResolver
{
    /// <summary>
    /// Returns null with <paramref name="errorMessage"/> set when the caller must show an error
    /// instead of listing (unknown account id or missing credentials).
    /// </summary>
    public static FolderSource? Resolve(
        IDictionary<string, object> query,
        IEnumerable<CloudAccount>? accounts,
        out string statusMessage,
        out string? errorMessage)
    {
        statusMessage = string.Empty;
        errorMessage = null;

        var folder = new FolderSource();

        if (query == null)
            return folder;

        if (TryGetString(query, "serverUrl", out var url))
        {
            folder.PathOrUrl = Uri.UnescapeDataString(url);
        }

        if (TryGetString(query, "type", out var typeStr) && Enum.TryParse<StorageType>(typeStr, out var parsedType))
        {
            folder.Type = parsedType;
        }

        // Legacy routes carried the credential envelopes directly; an account id overrides them below.
        if (TryGetString(query, "userKey", out var userKey))
        {
            folder.EncryptedUsername = userKey;
        }

        if (TryGetString(query, "passKey", out var passKey))
        {
            folder.EncryptedPasswordOrToken = passKey;
        }

        var accountId = TryGetString(query, "accountId", out var id) ? id : string.Empty;

        if (!string.IsNullOrEmpty(accountId))
        {
            var account = accounts?.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));

            if (account == null)
            {
                errorMessage = "⚠ The selected cloud account no longer exists. Please pick it again.";
                return null;
            }

            folder.EncryptedUsername = account.EncryptedUsername;
            folder.EncryptedPasswordOrToken = account.EncryptedPasswordOrToken;
            folder.Type = account.Type;

            if (!string.IsNullOrEmpty(account.ServerUrl))
                folder.PathOrUrl = account.ServerUrl;
        }

        if (string.IsNullOrEmpty(folder.EncryptedUsername) || string.IsNullOrEmpty(folder.EncryptedPasswordOrToken))
        {
            errorMessage = "⚠ Credentials not provided. Please select a cloud account again.";
            return null;
        }

        if (string.IsNullOrEmpty(folder.Name))
            folder.Name = string.IsNullOrEmpty(folder.PathOrUrl) ? "Cloud Root" : folder.PathOrUrl;

        statusMessage = "Connecting to cloud server...";
        return folder;
    }

    /// <summary>
    /// Includes the short id because accounts are picked by label: same-named accounts once let a
    /// stale record win the lookup and send outdated credentials.
    /// </summary>
    public static string DescribeForSelection(CloudAccount account)
    {
        if (account == null)
            return string.Empty;

        return $"{account.Name} ({account.Type}) [{ShortId(account.Id)}]";
    }

    /// <summary>
    /// Keeps the account's id so saving replaces the record instead of appending a duplicate.
    /// An empty secret keeps the existing one.
    /// </summary>
    public static CloudAccount ApplyEdit(
        CloudAccount account,
        string name,
        string serverUrl,
        string? encryptedPasswordOrToken)
    {
        if (account == null)
            throw new ArgumentNullException(nameof(account));

        return new CloudAccount
        {
            Id = account.Id,
            Name = name,
            Type = account.Type,
            ServerUrl = serverUrl,
            EncryptedUsername = account.EncryptedUsername,
            EncryptedPasswordOrToken = string.IsNullOrEmpty(encryptedPasswordOrToken)
                ? account.EncryptedPasswordOrToken
                : encryptedPasswordOrToken
        };
    }

    public static string ShortId(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return "unknown";

        return id.Length <= 8 ? id : id.Substring(0, 8);
    }

    private static bool TryGetString(IDictionary<string, object> query, string key, out string value)
    {
        value = string.Empty;

        if (query.TryGetValue(key, out var raw) && raw is string text)
        {
            value = text;
            return true;
        }

        return false;
    }
}
