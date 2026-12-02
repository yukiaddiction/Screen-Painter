using System;
using Screen_Painter.Models;
using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// Pure-C# tests for <see cref="VisualAttentionAnalyzer"/> and its end-to-end integration with
/// <see cref="AutoFramingCalculator"/> on synthetic ARGB images.
/// </summary>
public class VisualAttentionAnalyzerTests
{
    private static int PackArgb(int r, int g, int b)
        => unchecked((int)0xFF000000) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);

    private static int[] CreateSolidCanvas(int width, int height, int r, int g, int b)
    {
        var pixels = new int[width * height];
        Array.Fill(pixels, PackArgb(r, g, b));
        return pixels;
    }

    private static void DrawCharacter(
        int[] pixels, int width, int height,
        int cx, int headY, int headRadius, int bodyHeight,
        int hairR, int hairG, int hairB)
    {
        // Hair / head silhouette
        for (int y = Math.Max(0, headY - headRadius); y < Math.Min(height, headY + headRadius); y++)
        {
            for (int x = Math.Max(0, cx - headRadius); x < Math.Min(width, cx + headRadius); x++)
            {
                int dx = x - cx;
                int dy = y - headY;
                if ((dx * dx) + (dy * dy) <= headRadius * headRadius)
                {
                    bool isSkinFace = dy > -headRadius / 3 && Math.Abs(dx) < (headRadius * 2) / 3;
                    pixels[(y * width) + x] = isSkinFace
                        ? PackArgb(248, 214, 194) // pale anime skin
                        : PackArgb(hairR, hairG, hairB);
                }
            }
        }

        // Eyes (high local detail inside skin face)
        int eyeY = headY;
        int eyeOffset = Math.Max(2, headRadius / 3);
        foreach (int ex in new[] { cx - eyeOffset, cx + eyeOffset })
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = ex + dx;
                    int y = eyeY + dy;
                    if (x >= 0 && x < width && y >= 0 && y < height)
                        pixels[(y * width) + x] = PackArgb(35, 65, 140);
                }
            }
        }

        // Outfit / torso below head
        int bodyTop = headY + headRadius;
        int bodyBottom = Math.Min(height, bodyTop + bodyHeight);
        int halfW = Math.Max(4, (int)(headRadius * 1.1));
        for (int y = bodyTop; y < bodyBottom; y++)
        {
            for (int x = Math.Max(0, cx - halfW); x < Math.Min(width, cx + halfW); x++)
                pixels[(y * width) + x] = PackArgb(40, 45, 70);
        }
    }

    [Fact]
    public void DegenerateBuffers_ReturnNull()
    {
        Assert.Null(VisualAttentionAnalyzer.AnalyzeArgb(null, 64, 64));
        Assert.Null(VisualAttentionAnalyzer.AnalyzeArgb(new int[10], 64, 64));
        Assert.Null(VisualAttentionAnalyzer.AnalyzeArgb(new int[9], 3, 3));
    }

    [Fact]
    public void OffCenterRightCharacter_ProducesRightPeakAndPansRight()
    {
        const int w = 160;
        const int h = 90;
        var pixels = CreateSolidCanvas(w, h, 245, 248, 252);
        DrawCharacter(pixels, w, h, cx: 126, headY: 26, headRadius: 14, bodyHeight: 48, hairR: 225, hairG: 110, hairB: 150);

        var profiles = VisualAttentionAnalyzer.AnalyzeArgb(pixels, w, h);
        Assert.NotNull(profiles);

        var (hProf, vProf) = profiles!.Value;
        Assert.Equal(VisualAttentionAnalyzer.DefaultProfileBins, hProf.Length);
        Assert.Equal(VisualAttentionAnalyzer.DefaultProfileBins, vProf.Length);

        var detection = new FaceDetectionResult
        {
            ImageWidth = 1600,
            ImageHeight = 900,
            Faces = Array.Empty<FaceBox>(),
            HorizontalProfile = hProf,
            VerticalProfile = vProf
        };

        var config = AutoFramingCalculator.Compute(
            1600, 900, 1080, 2400, new ImageFramingConfig(), detection, new AutoFramingOptions());

        Assert.NotNull(config);
        // Panning right means negative OffsetX (shifting image left relative to centred crop).
        Assert.True(config!.OffsetX < -200, $"expected clear pan toward right-placed character, got OffsetX={config.OffsetX:F1}");
    }

    [Fact]
    public void OffCenterLeftCharacter_WithBorderUiArtifactOnRight_StillPansLeft()
    {
        const int w = 160;
        const int h = 90;
        var pixels = CreateSolidCanvas(w, h, 250, 250, 250);
        DrawCharacter(pixels, w, h, cx: 36, headY: 26, headRadius: 14, bodyHeight: 48, hairR: 90, hairG: 140, hairB: 210);

        // Draw a small dark UI tool bar along the rightmost 3% edge (like a drawing app screenshot).
        for (int y = 10; y < 40; y++)
            for (int x = w - 4; x < w; x++)
                pixels[(y * w) + x] = PackArgb(30, 30, 35);

        var profiles = VisualAttentionAnalyzer.AnalyzeArgb(pixels, w, h);
        Assert.NotNull(profiles);

        var detection = new FaceDetectionResult
        {
            ImageWidth = 1600,
            ImageHeight = 900,
            Faces = Array.Empty<FaceBox>(),
            HorizontalProfile = profiles!.Value.HorizontalProfile,
            VerticalProfile = profiles.Value.VerticalProfile
        };

        var config = AutoFramingCalculator.Compute(
            1600, 900, 1080, 2400, new ImageFramingConfig(), detection, new AutoFramingOptions());

        Assert.NotNull(config);
        // Panning left means positive OffsetX (shifting image right relative to centred crop).
        Assert.True(config!.OffsetX > 200, $"expected clear pan toward left-placed character, got OffsetX={config.OffsetX:F1}");
    }

    [Fact]
    public void CenteredCharacter_StaysAtExactCenter()
    {
        const int w = 120;
        const int h = 160;
        var pixels = CreateSolidCanvas(w, h, 248, 248, 252);
        DrawCharacter(pixels, w, h, cx: 60, headY: 42, headRadius: 18, bodyHeight: 90, hairR: 210, hairG: 130, hairB: 165);

        var profiles = VisualAttentionAnalyzer.AnalyzeArgb(pixels, w, h);
        Assert.NotNull(profiles);

        var detection = new FaceDetectionResult
        {
            ImageWidth = 1200,
            ImageHeight = 1600,
            Faces = Array.Empty<FaceBox>(),
            HorizontalProfile = profiles!.Value.HorizontalProfile,
            VerticalProfile = profiles.Value.VerticalProfile
        };

        var config = AutoFramingCalculator.Compute(
            1200, 1600, 1080, 2400, new ImageFramingConfig(), detection, new AutoFramingOptions());

        Assert.NotNull(config);
        Assert.Equal(0.0, config!.OffsetX, 3);
        Assert.Equal(0.0, config.OffsetY, 3);
    }
}
