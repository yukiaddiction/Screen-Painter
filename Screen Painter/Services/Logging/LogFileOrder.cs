using System;
using System.IO;

namespace Screen_Painter.Services.Logging;

/// <summary>
/// Orders log files oldest first. Rotation shifts <c>app.log</c> to <c>app.1.log</c> and onward, so the
/// highest suffix is the oldest; an ascending-suffix sort once made the "last 500 lines" the oldest.
/// </summary>
public static class LogFileOrder
{
    public static void SortOldestFirst(string[] files)
    {
        if (files is null || files.Length < 2)
            return;

        Array.Sort(files, Compare);
    }

    public static int Compare(string? left, string? right)
    {
        int leftIndex = RotationIndexOf(left);
        int rightIndex = RotationIndexOf(right);

        // Reversed on purpose: a higher rotation suffix means an older file.
        return rightIndex.CompareTo(leftIndex);
    }

    /// <summary>
    /// 0 for <c>app.log</c>, N for <c>app.N.log</c>. Unrecognized names get 999 (oldest) so they
    /// can never hide real logs from the tail.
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
