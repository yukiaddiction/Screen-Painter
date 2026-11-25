using System.Threading.Tasks;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Wallpaper;

/// <summary>What actually happened when a picture was sent to the wallpaper service.</summary>
public enum WallpaperApplyOutcome
{
    /// <summary>The device accepted the wallpaper.</summary>
    Applied,

    /// <summary>The device refused it. The caller must not report success.</summary>
    Failed,

    /// <summary>Nothing was available to apply.</summary>
    NoImage
}

/// <summary>
/// The one way a screen applies a picture from a collection and tells the user about it.
///
/// <para>
/// Three view models had the same apply → record → "applied" alert block copied into them, and in
/// two of the copies the alert sat outside the result check, so a refused apply still told the user
/// the wallpaper had been set. Sharing the sequence makes the alert follow the outcome by
/// construction: success is only reported when <see cref="WallpaperApplyOutcome.Applied"/> comes
/// back, and the repeat history only records pictures the device really took.
/// </para>
/// </summary>
public interface IWallpaperActionService
{
    /// <summary>
    /// Applies <paramref name="imageIdentifier"/> from <paramref name="collection"/> to the
    /// collection's target screen, recording it as recently applied only on success.
    /// </summary>
    Task<WallpaperApplyOutcome> ApplyCollectionImageAsync(WallpaperCollection collection, string? imageIdentifier);
}
