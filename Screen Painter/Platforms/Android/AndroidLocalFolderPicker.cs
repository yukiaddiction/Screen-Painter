#if ANDROID
using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Provider;
using Microsoft.Maui.ApplicationModel;
using Screen_Painter.Services.Storage;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// SAF tree picker with a persisted read grant. The collection stores the tree URI rather than a
/// filesystem path, which scoped storage can't guarantee, and the grant survives restarts.
/// </summary>
public sealed class AndroidLocalFolderPicker : ILocalFolderPicker
{
    internal const int RequestCode = 0x5A07;

    private static TaskCompletionSource<LocalFolderPickResult>? _pending;

    public Task<LocalFolderPickResult> PickFolderAsync(CancellationToken ct = default)
        => MainThread.InvokeOnMainThreadAsync(() => LaunchAsync(ct));

    /// <summary>Only one pick can be outstanding; a stale pending pick is resolved as canceled.</summary>
    private static Task<LocalFolderPickResult> LaunchAsync(CancellationToken ct)
    {
        var activity = Platform.CurrentActivity;
        if (activity == null)
            return Task.FromResult(LocalFolderPickResult.Failed("The folder picker needs the app to be on screen."));

        var pending = new TaskCompletionSource<LocalFolderPickResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _pending, pending);
        previous?.TrySetResult(LocalFolderPickResult.Canceled);

        var intent = new Intent(Intent.ActionOpenDocumentTree);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission
                        | ActivityFlags.GrantPersistableUriPermission
                        | ActivityFlags.GrantPrefixUriPermission);

        try
        {
            activity.StartActivityForResult(intent, RequestCode);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
            return Task.FromResult(LocalFolderPickResult.Failed($"The system folder picker could not be opened: {ex.Message}"));
        }

        return WaitForResultAsync(pending, ct);
    }

    private static async Task<LocalFolderPickResult> WaitForResultAsync(
        TaskCompletionSource<LocalFolderPickResult> pending,
        CancellationToken ct)
    {
        try
        {
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
            throw;
        }
    }

    /// <summary>
    /// Called from MainActivity.OnActivityResult, the only place the result intent's grant flags can be
    /// turned into a persisted permission.
    /// </summary>
    internal static void HandleActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestCode)
            return;

        var pending = Interlocked.Exchange(ref _pending, null);
        if (pending == null)
            return;

        if (resultCode != Result.Ok || data?.Data is not { } treeUri)
        {
            pending.TrySetResult(LocalFolderPickResult.Canceled);
            return;
        }

        try
        {
            if (!DocumentsContract.IsTreeUri(treeUri))
            {
                pending.TrySetResult(LocalFolderPickResult.Failed("The system folder picker did not return a folder."));
                return;
            }

            // Persist only flags actually granted: requesting one the provider didn't return makes
            // TakePersistableUriPermission throw SecurityException.
            var readGrant = data.Flags & ActivityFlags.GrantReadUriPermission;
            if (readGrant != ActivityFlags.GrantReadUriPermission)
            {
                pending.TrySetResult(LocalFolderPickResult.Failed(
                    "The system folder picker did not grant read access to that folder."));
                return;
            }

            if ((data.Flags & ActivityFlags.GrantPersistableUriPermission) != ActivityFlags.GrantPersistableUriPermission)
            {
                pending.TrySetResult(LocalFolderPickResult.Failed(
                    "Android did not grant lasting access to that folder. Choose a folder from the device or a cloud provider that supports persisted access."));
                return;
            }

            var resolver = global::Android.App.Application.Context.ContentResolver;
            if (resolver == null)
            {
                pending.TrySetResult(LocalFolderPickResult.Failed("The app could not keep access to that folder."));
                return;
            }

            resolver.TakePersistableUriPermission(treeUri, readGrant);

            pending.TrySetResult(new LocalFolderPickResult(
                true,
                treeUri.ToString(),
                ResolveDisplayName(resolver, treeUri)));
        }
        catch (Exception ex)
        {
            pending.TrySetResult(LocalFolderPickResult.Failed(
                $"The app could not keep access to that folder: {ex.Message}"));
        }
    }

    /// <summary>Falls back to the last segment of the document id when the provider has no display name.</summary>
    private static string ResolveDisplayName(ContentResolver resolver, global::Android.Net.Uri treeUri)
    {
        try
        {
            var documentId = DocumentsContract.GetTreeDocumentId(treeUri);
            if (string.IsNullOrEmpty(documentId))
                return "Local Folder";

            var documentUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, documentId);
            if (documentUri != null)
            {
                using var cursor = resolver.Query(
                    documentUri,
                    new[] { DocumentsContract.Document.ColumnDisplayName },
                    null,
                    null,
                    null);

                if (cursor != null && cursor.MoveToFirst())
                {
                    var name = cursor.GetString(0);
                    if (!string.IsNullOrWhiteSpace(name))
                        return name!;
                }
            }

            // "primary:Pictures/Walls" -> "Walls"; a volume root has no trailing segment.
            var separator = Math.Max(documentId.LastIndexOf(':'), documentId.LastIndexOf('/'));
            return separator >= 0 && separator + 1 < documentId.Length
                ? documentId.Substring(separator + 1)
                : "Local Folder";
        }
        catch
        {
            return "Local Folder";
        }
    }
}
#endif
