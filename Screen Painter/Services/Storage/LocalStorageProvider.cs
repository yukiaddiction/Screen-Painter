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

        // Picker folders are only readable through their SAF grant, never as filesystem paths.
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

            // Legacy absolute path saved before the SAF migration.
            if (Directory.Exists(identifier))
            {
                try
                {
                    result.AddRange(SafeEnumerateFilesRecursive(identifier, ct));
                }
                catch
                {
                }
            }

            // Scoped storage may hide the legacy path from the filesystem while MediaStore can still see it.
#if ANDROID
            if (!result.Any() && !ct.IsCancellationRequested)
            {
                try
                {
                    QueryAndroidMediaStore(identifier, result);
                }
                catch
                {
                }
            }
#endif

            return result;
        }, ct);
    }

#if ANDROID
    /// <summary>
    /// Returns each image as its own content URI (the identity the pipeline opens later). Iterative and
    /// cycle-guarded so deep trees can't overflow the stack.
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
            // A revoked grant reads as an empty folder; the editor's re-pick prompt tells the user how to fix it.
        }

        return result;
    }

    private const string SafDirectoryMimeType = "vnd.android.document/directory";

    private readonly record struct SafChild(string DocumentId, string? DisplayName, string? MimeType);

    /// <summary>Queries child documents directly rather than building a DocumentFile tree, keeping failures per directory.</summary>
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
    /// Fallback for legacy paths the filesystem can't enumerate. Filters inside MediaStore and returns
    /// content URIs, avoiding per-file existence checks that scoped storage would answer "missing".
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

            // RELATIVE_PATH exists only from API 29; older devices must filter on the absolute DATA path.
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                QueryByRelativePath(context, externalUri, targetPath, resultList, seen);
            else
                QueryByAbsolutePath(context, externalUri, targetPath, resultList, seen);
        }
        catch
        {
        }
    }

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
            // Trailing "/" keeps "Pictures" from also matching "Pictures2".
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

            // LIKE is only a pre-filter, so re-check the folder boundary exactly.
            if (pathColumn >= 0 && !string.IsNullOrEmpty(relativeFolder) &&
                !IsUnderFolder(cursor.GetString(pathColumn), relativeFolder))
            {
                continue;
            }

            AddContentUri(externalUri, cursor.GetLong(idColumn), resultList, seen);
        }
    }

    /// <summary>DATA is used only to filter; results stay content URIs like every other row.</summary>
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
    /// Maps "/storage/emulated/0/Pictures/Walls" to MediaStore's RELATIVE_PATH form. Null for a volume root
    /// or unknown volume, meaning no filter (list everything).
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

    private static bool IsUnderFolder(string? rowRelativePath, string folderRelativePath)
    {
        if (string.IsNullOrEmpty(rowRelativePath))
            return false;

        var prefix = folderRelativePath.TrimEnd('/') + "/";
        return rowRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A nameless MediaStore row is still an image, so only a known-bad extension excludes it.</summary>
    private static bool IsSupportedImageName(string? displayName)
    {
        if (string.IsNullOrEmpty(displayName))
            return true;

        var ext = Path.GetExtension(displayName).ToLowerInvariant();
        return ImageExtensions.Valid.Contains(ext);
    }

    /// <summary>Escapes LIKE wildcards (with <c>\</c> as escape char) so a folder named "a_b" can't widen the query.</summary>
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
        }

        return Task.FromResult(result);
    }

#if ANDROID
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

            // The tree root is addressed by its tree document id, a subfolder by its plain document id.
            string? parentDocumentId = null;
            try
            {
                parentDocumentId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(currentUri);
            }
            catch
            {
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
