using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Shared uniform draw so both Apply paths use the same selection rule (no biased modulo-over-ticks picks).
/// </summary>
public static class RandomImagePicker
{
    public static T Pick<T>(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            throw new ArgumentException("Cannot pick from an empty list.", nameof(items));

        return items[Random.Shared.Next(items.Count)];
    }
}
