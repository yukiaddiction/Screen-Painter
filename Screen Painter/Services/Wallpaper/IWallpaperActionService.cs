using System.Threading.Tasks;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Wallpaper;

public enum WallpaperApplyOutcome
{
    Applied,

    Failed,

    NoImage
}

/// <summary>
/// The shared apply-then-record sequence for user-initiated applies. Copies of it in view models
/// once showed "applied" even when the device refused; report success only on
/// <see cref="WallpaperApplyOutcome.Applied"/>.
/// </summary>
public interface IWallpaperActionService
{
    /// <summary>Records the picture in the repeat history only when the device accepted it.</summary>
    Task<WallpaperApplyOutcome> ApplyCollectionImageAsync(WallpaperCollection collection, string? imageIdentifier);
}
