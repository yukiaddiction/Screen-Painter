using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Storage;

public class LocalStorageProvider : IStorageProvider
{

    public StorageType SupportedType => StorageType.Local;

    public async Task<List<string>> ListImageIdentifiersAsync(FolderSource folderSource, CancellationToken ct = default)
    {
        var identifier = folderSource.PathOrUrl;
        if (string.IsNullOrEmpty(identifier))
            return new List<string>();

        // A folder added through the system picker is a SAF tree URI; the grant it carries is the
        // only thing that makes its documents readable. Enumerating it as a filesystem path would
        // find nothing, so it takes the document-provider path instead.
        if (LocalFolderAccess.IsSafTreeUri(identifier))
        {
#if ANDROID
            return await Task.Run(() => ListSafTreeImages(identifier, ct), ct);
#else
            return new List<string>();
#endif
        }

        return await Task.Run(() =>
        {
            var result = new List<string>();

            // Legacy absolute path from a collection saved before the SAF migration.
            if (Directory.Exists(identifier))
            {
                try
                {
                    result.AddRange(SafeEnumerateFilesRecursive(identifier, ct));
                }
                catch
                {
                    // Ignore access errors
                }
            }

            // MediaStore fallback for the same legacy path: scoped storage may hide it from the
            // file system while the media row is still queryable (and an already-granted media
            // permission from an older install keeps that working until the user re-picks).
#if ANDROID
            if (!result.Any() && !ct.IsCancellationRequested)
            {
                try
                {
                    QueryAndroidMediaStore(identifier, result);
                }
                catch
                {
                    // Suppress
                }
            }
#endif

            return result;
        }, ct);
    }

#if ANDROID
    /// <summary>
    /// Recursive listing through the document provider that granted the tree URI. Every document is
    /// returned as its own content URI, which is the identity the rest of the pipeline opens through
    /// the content resolver. The traversal is iterative and cycle-guarded so a deep folder cannot
    /// overflow the stack.
    /// </summary>
    private static List<string> ListSafTreeImages(string treeUriString, CancellationToken ct)
    {
        var result = new List<string>();
        try
        {
            var resolver = global::Android.App.Application.Context.ContentResolver;
            var treeUri = global::Android.Net.Uri.Parse(treeUriString);
            if (resolver == null || treeUri == null)
                return result;

            var rootDocumentId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(treeUri);
            if (string.IsNullOrEmpty(rootDocumentId))
                return result;

            var pending = new Stack<string>();
            pending.Push(rootDocumentId);
            var visited = new HashSet<string>(StringComparer.Ordinal);

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                var documentId = pending.Pop();
                if (!visited.Add(documentId))
                    continue;

                foreach (var child in QuerySafChildren(resolver, treeUri, documentId))
                {
                    if (child.MimeType == SafDirectoryMimeType)
                    {
                        pending.Push(child.DocumentId);
                        continue;
                    }

                    if (!IsSupportedImageName(child.DisplayName))
                        continue;

                    var documentUri = global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(treeUri, child.DocumentId);
                    var identifier = documentUri?.ToString();
                    if (!string.IsNullOrEmpty(identifier))
                        result.Add(identifier);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // A revoked grant or a provider that disappeared reads as an empty folder. The editor's
            // one-time re-pick prompt is what tells the user how to restore access.
        }

        return result;
    }

    private const string SafDirectoryMimeType = "vnd.android.document/directory";

    /// <summary>One child row of a SAF directory, in the shape the traversal needs.</summary>
    private readonly record struct SafChild(string DocumentId, string? DisplayName, string? MimeType);

    /// <summary>
    /// Lists one directory through DocumentsContract. Querying the child-documents URI avoids
    /// materialising a DocumentFile tree just to walk it and keeps a failure contained to the
    /// directory being read.
    /// </summary>
    private static List<SafChild> QuerySafChildren(
        global::Android.Content.ContentResolver resolver,
        global::Android.Net.Uri treeUri,
        string parentDocumentId)
    {
        var children = new List<SafChild>();
        var childrenUri = global::Android.Provider.DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocumentId);
        if (childrenUri == null)
            return children;

        using var cursor = resolver.Query(
            childrenUri,
            new[]
            {
                global::Android.Provider.DocumentsContract.Document.ColumnDocumentId,
                global::Android.Provider.DocumentsContract.Document.ColumnDisplayName,
                global::Android.Provider.DocumentsContract.Document.ColumnMimeType
            },
            null,
            null,
            null);

        if (cursor == null)
            return children;

        int documentIdColumn = cursor.GetColumnIndex(global::Android.Provider.DocumentsContract.Document.ColumnDocumentId);
        int displayNameColumn = cursor.GetColumnIndex(global::Android.Provider.DocumentsContract.Document.ColumnDisplayName);
        int mimeTypeColumn = cursor.GetColumnIndex(global::Android.Provider.DocumentsContract.Document.ColumnMimeType);
        if (documentIdColumn < 0)
            return children;

        while (cursor.MoveToNext())
        {
            var documentId = cursor.GetString(documentIdColumn);
            if (string.IsNullOrEmpty(documentId))
                continue;

            children.Add(new SafChild(
                documentId!,
                displayNameColumn >= 0 ? cursor.GetString(displayNameColumn) : null,
                mimeTypeColumn >= 0 ? cursor.GetString(mimeTypeColumn) : null));
        }

        return children;
    }
#endif

#if ANDROID
    /// <summary>
    /// Fallback listing for a legacy absolute-path folder that the file system could not enumerate
    /// directly. The folder filter runs inside MediaStore instead of over every image row on the
    /// device, and each row comes back as its content URI — the identity the rest of the pipeline
    /// already opens through the content resolver — so no row needs the per-file existence check
    /// that scoped storage would answer with "missing".
    /// </summary>
    private static void QueryAndroidMediaStore(string targetPath, List<string> resultList)
    {
        try
        {
            var context = Android.App.Application.Context;
            var externalUri = Android.Provider.MediaStore.Images.Media.ExternalContentUri;
            if (externalUri == null || context.ContentResolver == null)
                return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // RELATIVE_PATH replaced the deprecated DATA column in API 29. Older devices only have
            // DATA, so their folder filter has to be expressed against absolute paths there.
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                QueryByRelativePath(context, externalUri, targetPath, resultList, seen);
            else
                QueryByAbsolutePath(context, externalUri, targetPath, resultList, seen);
        }
        catch
        {
            // Ignore query errors
        }
    }

    /// <summary>
    /// Lists the selected folder (and its descendants) on API 29+, where RELATIVE_PATH is the
    /// volume-relative path the storage layer can filter on without touching unrelated rows.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static void QueryByRelativePath(
        Android.Content.Context context,
        Android.Net.Uri externalUri,
        string targetPath,
        List<string> resultList,
        HashSet<string> seen)
    {
        var relativeFolder = GetRelativeFolderPath(targetPath);
        var resolver = context.ContentResolver;
        if (resolver == null)
            return;

        var projection = new[]
        {
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.Id,
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.DisplayName,
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.RelativePath
        };

        string? selection = null;
        string[]? selectionArgs = null;
        if (!string.IsNullOrEmpty(relativeFolder))
        {
            // The separator prefix matches the folder itself and everything below it; a bare
            // StartsWith in the old code made "/Pictures" also match "/Pictures2".
            var prefix = EscapeLike(relativeFolder.TrimEnd('/') + "/");
            selection = $"{Android.Provider.MediaStore.Images.Media.InterfaceConsts.RelativePath} LIKE ? ESCAPE '\\'";
            selectionArgs = new[] { prefix + "%" };
        }

        using var cursor = resolver.Query(externalUri, projection, selection, selectionArgs, null);
        if (cursor == null)
            return;

        int idColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.Id);
        int nameColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.DisplayName);
        int pathColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.RelativePath);
        if (idColumn < 0)
            return;

        while (cursor.MoveToNext())
        {
            if (!IsSupportedImageName(nameColumn >= 0 ? cursor.GetString(nameColumn) : null))
                continue;

            // The LIKE is only a pre-filter (a folder name may itself contain % or _), so the
            // separator boundary is verified here before a row is offered.
            if (pathColumn >= 0 && !string.IsNullOrEmpty(relativeFolder) &&
                !IsUnderFolder(cursor.GetString(pathColumn), relativeFolder))
            {
                continue;
            }

            AddContentUri(externalUri, cursor.GetLong(idColumn), resultList, seen);
        }
    }

    /// <summary>
    /// Lists the selected folder on pre-API-29 devices. DATA is the only path column available
    /// there; it is used for the folder filter but never returned, so the listing stays a content
    /// URI like every other row.
    /// </summary>
    private static void QueryByAbsolutePath(
        Android.Content.Context context,
        Android.Net.Uri externalUri,
        string targetPath,
        List<string> resultList,
        HashSet<string> seen)
    {
        var resolver = context.ContentResolver;
        if (resolver == null)
            return;

        var projection = new[]
        {
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.Id,
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.DisplayName,
            Android.Provider.MediaStore.Images.Media.InterfaceConsts.Data
        };

        var folderPrefix = string.IsNullOrEmpty(targetPath) ? string.Empty : targetPath.TrimEnd('/') + "/";

        string? selection = null;
        string[]? selectionArgs = null;
        if (folderPrefix.Length > 0)
        {
            selection = $"{Android.Provider.MediaStore.Images.Media.InterfaceConsts.Data} LIKE ? ESCAPE '\\'";
            selectionArgs = new[] { EscapeLike(folderPrefix) + "%" };
        }

        using var cursor = resolver.Query(externalUri, projection, selection, selectionArgs, null);
        if (cursor == null)
            return;

        int idColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.Id);
        int nameColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.DisplayName);
        int dataColumn = cursor.GetColumnIndex(Android.Provider.MediaStore.Images.Media.InterfaceConsts.Data);
        if (idColumn < 0)
            return;

        while (cursor.MoveToNext())
        {
            if (folderPrefix.Length > 0)
            {
                var filePath = dataColumn >= 0 ? cursor.GetString(dataColumn) : null;
                if (string.IsNullOrEmpty(filePath) ||
                    !filePath.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (!IsSupportedImageName(nameColumn >= 0 ? cursor.GetString(nameColumn) : null))
                continue;

            AddContentUri(externalUri, cursor.GetLong(idColumn), resultList, seen);
        }
    }

    /// <summary>
    /// Offers one row as its content URI. A row without a usable id cannot be addressed by URI, so
    /// it is skipped rather than returned as a path that scoped storage may not open.
    /// </summary>
    private static void AddContentUri(
        Android.Net.Uri externalUri,
        long rowId,
        List<string> resultList,
        HashSet<string> seen)
    {
        if (rowId <= 0)
            return;

        var identifier = Android.Content.ContentUris.WithAppendedId(externalUri, rowId)?.ToString();
        if (!string.IsNullOrEmpty(identifier) && seen.Add(identifier))
            resultList.Add(identifier);
    }

    /// <summary>
    /// The volume-relative form of a folder ("Pictures/Walls/") that MediaStore's RELATIVE_PATH
    /// stores, derived from the absolute path the storage layer works with
    /// ("/storage/emulated/0/Pictures/Walls"). Returns <c>null</c> when the folder is a volume root
    /// or outside a known volume: no filter is then applied, which matches the old "list everything"
    /// behaviour.
    /// </summary>
    private static string? GetRelativeFolderPath(string targetPath)
    {
        if (string.IsNullOrEmpty(targetPath))
            return null;

        var path = targetPath.Replace('\\', '/').TrimEnd('/');

        const string primaryPrefix = "/storage/emulated/0/";
        if (path.StartsWith(primaryPrefix, StringComparison.OrdinalIgnoreCase))
            return path.Substring(primaryPrefix.Length);

        const string storagePrefix = "/storage/";
        if (path.StartsWith(storagePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = path.Substring(storagePrefix.Length);
            var slash = rest.IndexOf('/');
            if (slash <= 0 || slash + 1 >= rest.Length)
                return null;

            var volumeId = rest.Substring(0, slash);
            var remainder = rest.Substring(slash + 1);

            // "/storage/emulated/<user>" is the root of an emulated volume, not a folder on it.
            if (volumeId.Equals("emulated", StringComparison.OrdinalIgnoreCase) &&
                remainder.IndexOf('/') < 0)
            {
                return null;
            }

            return remainder;
        }

        return null;
    }

    /// <summary>
    /// True when a row's RELATIVE_PATH sits inside the selected folder. The separator boundary is
    /// part of the test so a folder can never pull in a neighbouring folder with the same prefix.
    /// </summary>
    private static bool IsUnderFolder(string? rowRelativePath, string folderRelativePath)
    {
        if (string.IsNullOrEmpty(rowRelativePath))
            return false;

        var prefix = folderRelativePath.TrimEnd('/') + "/";
        return rowRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A row without a display name is still a MediaStore image row; one with an extension the app
    /// cannot decode is skipped, which is the purpose the old per-file extension test served.
    /// </summary>
    private static bool IsSupportedImageName(string? displayName)
    {
        if (string.IsNullOrEmpty(displayName))
            return true;

        var ext = Path.GetExtension(displayName).ToLowerInvariant();
        return ImageExtensions.Valid.Contains(ext);
    }

    /// <summary>Escapes the LIKE wildcards so a folder literally named "a_b" cannot widen the query.</summary>
    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
#endif

    private static List<string> SafeEnumerateFilesRecursive(string rootDir, CancellationToken ct = default)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested)
                break;

            var currentDir = stack.Pop();
            try
            {
                var files = Directory.EnumerateFiles(currentDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => ImageExtensions.Valid.Contains(Path.GetExtension(f).ToLowerInvariant()));
                result.AddRange(files);

                foreach (var subDir in Directory.EnumerateDirectories(currentDir))
                {
                    stack.Push(subDir);
                }
            }
            catch
            {
                // Skip restricted directories gracefully
            }
        }

        return result;
    }

    public Task<List<string>> ListSubfoldersAsync(FolderSource folderSource, string currentPath)
    {
        var target = string.IsNullOrEmpty(currentPath) ? folderSource.PathOrUrl : currentPath;
        if (string.IsNullOrEmpty(target))
            return Task.FromResult(new List<string>());

#if ANDROID
        if (LocalFolderAccess.IsSafTreeUri(folderSource.PathOrUrl) && LocalFolderAccess.IsContentUri(target))
            return Task.FromResult(ListSafSubfolders(folderSource.PathOrUrl, target));
#endif

        var result = new List<string>();
        if (!Directory.Exists(target))
            return Task.FromResult(result);

        try
        {
            result.AddRange(Directory.GetDirectories(target));
        }
        catch
        {
            // Ignore
        }

        return Task.FromResult(result);
    }

#if ANDROID
    /// <summary>Child directories of a SAF folder, as document URIs under the same persisted tree.</summary>
    private static List<string> ListSafSubfolders(string treeUriString, string currentUriString)
    {
        var result = new List<string>();
        try
        {
            var resolver = global::Android.App.Application.Context.ContentResolver;
            var treeUri = global::Android.Net.Uri.Parse(treeUriString);
            var currentUri = global::Android.Net.Uri.Parse(currentUriString);
            if (resolver == null || treeUri == null || currentUri == null)
                return result;

            // The tree root has a tree document id; a subfolder is addressed by its document id.
            string? parentDocumentId = null;
            try
            {
                parentDocumentId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(currentUri);
            }
            catch
            {
                // Not a tree URI; fall through to the document id.
            }

            if (string.IsNullOrEmpty(parentDocumentId))
            {
                try
                {
                    parentDocumentId = global::Android.Provider.DocumentsContract.GetDocumentId(currentUri);
                }
                catch
                {
                    return result;
                }
            }

            if (string.IsNullOrEmpty(parentDocumentId))
                return result;

            foreach (var child in QuerySafChildren(resolver, treeUri, parentDocumentId))
            {
                if (child.MimeType != SafDirectoryMimeType)
                    continue;

                var documentUri = global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(treeUri, child.DocumentId);
                var identifier = documentUri?.ToString();
                if (!string.IsNullOrEmpty(identifier))
                    result.Add(identifier);
            }
        }
        catch
        {
            // Ignore provider errors; an unreadable folder simply has no subfolders to show.
        }

        return result;
    }
#endif

    public Task<Stream?> DownloadImageStreamAsync(FolderSource folderSource, string imageIdentifier, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

#if ANDROID
        if (LocalFolderAccess.IsContentUri(imageIdentifier))
        {
            try
            {
                var context = global::Android.App.Application.Context;
                var uri = global::Android.Net.Uri.Parse(imageIdentifier);
                if (uri != null && context.ContentResolver != null)
                {
                    var stream = context.ContentResolver.OpenInputStream(uri);
                    return Task.FromResult<Stream?>(stream);
                }
            }
            catch
            {
                // Fail gracefully
            }
        }
#endif

        if (!string.IsNullOrEmpty(imageIdentifier) && File.Exists(imageIdentifier))
        {
            return Task.FromResult<Stream?>(File.OpenRead(imageIdentifier));
        }

        return Task.FromResult<Stream?>(null);
    }
}
