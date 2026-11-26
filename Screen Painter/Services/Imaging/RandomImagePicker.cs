using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Uniform random selection over an already-materialised list. Both Apply paths draw one picture
/// from a list they just built; keeping the draw here means the two paths cannot drift into
/// different selection rules (for example a modulo over ticks, which biases low indexes).
/// </summary>
public static class RandomImagePicker
{
    /// <summary>Returns one element uniformly at random. The list must not be empty.</summary>
    public static T Pick<T>(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            throw new ArgumentException("Cannot pick from an empty list.", nameof(items));

        return items[Random.Shared.Next(items.Count)];
    }
}
