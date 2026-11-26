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
/// Android implementation of <see cref="ILocalFolderPicker"/>: ACTION_OPEN_DOCUMENT_TREE with a
/// persisted read grant. The tree URI is what the collection stores, so the permission survives a
/// restart and no filesystem path has to be resolved (which scoped storage cannot guarantee).
/// </summary>
public sealed class AndroidLocalFolderPicker : ILocalFolderPicker
{
    /// <summary>Request code MainActivity uses to route the picker result back here.</summary>
    internal const int RequestCode = 0x5A07;

    // One pick at a time: the picker is a foreground activity, so a second pick cannot be started
    // before the first result arrives.
    private static TaskCompletionSource<LocalFolderPickResult>? _pending;

    public Task<LocalFolderPickResult> PickFolderAsync(CancellationToken ct = default)
        => MainThread.InvokeOnMainThreadAsync(() => LaunchAsync(ct));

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
    /// Called from <c>MainActivity.OnActivityResult</c>. Android delivers the tree URI and the grant
    /// flags here; this is the only place that can turn them into a persisted permission.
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

            // Only persist the flag the picker actually granted. Asking for a flag the provider did
            // not return makes TakePersistableUriPermission throw SecurityException.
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

    /// <summary>The folder's own display name, falling back to the last segment of its document id.</summary>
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
