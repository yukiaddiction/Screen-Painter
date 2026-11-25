using Screen_Painter.Services.Logging;

namespace ScreenPainter.Tests;

/// <summary>
/// The defect: files were sorted by rotation suffix ascending, so the concatenation ran newest to
/// oldest and the "tail" of the log viewer was the oldest lines on disk after any rotation.
/// </summary>
public class LogFileOrderTests
{
    [Fact]
    public void RotationFiles_SortOldestFirst()
    {
        var files = new[]
        {
            Path.Combine("logs", "app.log"),
            Path.Combine("logs", "app.2.log"),
            Path.Combine("logs", "app.1.log"),
            Path.Combine("logs", "app.3.log")
        };

        LogFileOrder.SortOldestFirst(files);

        Assert.Equal(
            new[] { "app.3.log", "app.2.log", "app.1.log", "app.log" },
            files.Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void RotationIndex_ReadsTheSuffix()
    {
        Assert.Equal(0, LogFileOrder.RotationIndexOf("app.log"));
        Assert.Equal(1, LogFileOrder.RotationIndexOf("app.1.log"));
        Assert.Equal(7, LogFileOrder.RotationIndexOf("app.7.log"));
    }

    [Fact]
    public void UnknownNames_SortAsOldest()
    {
        Assert.Equal(999, LogFileOrder.RotationIndexOf("app.notes.log"));
        Assert.Equal(999, LogFileOrder.RotationIndexOf(null));

        // 999 means "oldest", so an unrecognised name is ordered before every numbered rotation.
        Assert.True(LogFileOrder.Compare("app.3.log", "app.notes.log") > 0);
    }

    [Fact]
    public void ASingleFile_IsUntouched()
    {
        var files = new[] { "app.log" };

        LogFileOrder.SortOldestFirst(files);

        Assert.Equal(new[] { "app.log" }, files);
    }
}
