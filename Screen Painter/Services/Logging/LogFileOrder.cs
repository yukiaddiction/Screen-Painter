using System;
using System.IO;

namespace Screen_Painter.Services.Logging;

/// <summary>
/// Orders log files oldest first.
///
/// <para>
/// FileLogger rotates by moving <c>app.log</c> to <c>app.1.log</c> and shifting the rest along, so
/// <c>app.log</c> always holds the newest lines and the highest suffix the oldest. Sorting by
/// suffix ascending therefore ran newest to oldest, and "the last 500 lines" after a rotation
/// showed the oldest lines in the set instead of the newest.
/// </para>
///
/// <para>
/// Pure, so it compile-links into the unit-test assembly.
/// </para>
/// </summary>
public static class LogFileOrder
{
    /// <summary>Sorts a set of log paths in place, oldest file first.</summary>
    public static void SortOldestFirst(string[] files)
    {
        if (files is null || files.Length < 2)
            return;

        Array.Sort(files, Compare);
    }

    /// <summary>Comparison for <see cref="Array.Sort(Array, Comparison{string})"/>: oldest first.</summary>
    public static int Compare(string? left, string? right)
    {
        int leftIndex = RotationIndexOf(left);
        int rightIndex = RotationIndexOf(right);

        // The higher the rotation suffix, the older the file.
        return rightIndex.CompareTo(leftIndex);
    }

    /// <summary>
    /// Rotation number of a log file: 0 for <c>app.log</c>, N for <c>app.N.log</c>. Anything that
    /// does not follow the pattern sorts as the oldest possible file so it can never hide real logs.
    /// </summary>
    public static int RotationIndexOf(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return 999;

        var name = Path.GetFileNameWithoutExtension(path);
        if (name == "app")
            return 0;

        if (name.StartsWith("app.", StringComparison.Ordinal))
            name = name.Substring(4);

        return int.TryParse(name, out var number) ? number : 999;
    }
}
