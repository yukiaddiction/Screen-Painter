using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Pure-C# multi-cue visual attention extractor (border-contrast foreground, luminance/chroma edge
/// density, and broadened anime/human skin-head synergy). Produces compact normalized 1D horizontal
/// and vertical attention profiles suitable for caching and optimal pan-only wallpaper framing.
/// </summary>
public static class VisualAttentionAnalyzer
{
    public const int DefaultProfileBins = 64;

    /// <summary>
    /// Analyses a downscaled <c>ARGB_8888</c> pixel buffer (<c>0xAARRGGBB</c>) and returns normalized
    /// horizontal (left-to-right) and vertical (top-to-bottom) attention profiles.
    /// </summary>
    public static (float[] HorizontalProfile, float[] VerticalProfile)? AnalyzeArgb(
        int[]? argbPixels,
        int width,
        int height,
        int profileBins = DefaultProfileBins)
    {
        if (argbPixels == null || width < 4 || height < 4 || argbPixels.Length < width * height)
            return null;

        profileBins = Math.Clamp(profileBins, 16, 128);
        int count = width * height;

        var y = new float[count];
        var cb = new float[count];
        var cr = new float[count];
        var rArr = new float[count];
        var bArr = new float[count];

        for (int i = 0; i < count; i++)
        {
            int px = argbPixels[i];
            float r = (px >> 16) & 0xFF;
            float g = (px >> 8) & 0xFF;
            float b = px & 0xFF;

            rArr[i] = r;
            bArr[i] = b;
            y[i] = 0.299f * r + 0.587f * g + 0.114f * b;
            cb[i] = 128f - 0.168736f * r - 0.331264f * g + 0.5f * b;
            cr[i] = 128f + 0.5f * r - 0.418688f * g - 0.081312f * b;
        }

        // 1. Border-contrast foreground map (separates subjects from clean/sky/gradient backgrounds).
        var fg = ComputeBorderContrastMap(y, cb, cr, width, height);

        // 2. Luminance + chroma detail density (handles busy/dark scenes where borders vary).
        int longEdge = Math.Max(width, height);
        var edgeRaw = ComputeGradientMagnitude(y, cb, cr, width, height);
        var edge = BoxBlurSeparable(edgeRaw, width, height, Math.Max(2, longEdge / 32));
        NormalizeByPercentile(edge, 0.95f);

        // 3. Broadened skin-tone map covering pale anime peach, tan, and real human skin.
        var skinRaw = ComputeSkinMap(y, cb, cr, rArr, bArr, count);
        var skin = BoxBlurSeparable(skinRaw, width, height, Math.Max(2, longEdge / 45));

        // 4. Fuse cues with upper-portrait face prior and outer-margin artifact taper.
        var sal = new float[count];
        float maxSal = 1e-5f;

        for (int row = 0; row < height; row++)
        {
            float yn = height > 1 ? (float)row / (height - 1) : 0.5f;
            float headYPrior = 0.25f + 0.75f * Gaussian(yn, 0.28f, 0.22f);
            float bodyYWeight = 0.45f + 0.55f * Gaussian(yn, 0.32f, 0.30f);
            float marginY = Math.Clamp(Math.Min(yn / 0.03f, (1f - yn) / 0.045f), 0.10f, 1f);
            int rowOff = row * width;

            for (int col = 0; col < width; col++)
            {
                float xn = width > 1 ? (float)col / (width - 1) : 0.5f;
                float marginX = Math.Clamp(Math.Min(xn / 0.045f, (1f - xn) / 0.045f), 0.10f, 1f);
                int idx = rowOff + col;

                float faceCue = skin[idx] * (0.55f + 0.45f * edge[idx]) * headYPrior;
                float val = (0.35f * fg[idx] * bodyYWeight
                           + 0.25f * edge[idx] * bodyYWeight
                           + 0.85f * faceCue) * marginX * marginY;

                sal[idx] = val;
                if (val > maxSal)
                    maxSal = val;
            }
        }

        float invMax = 1f / maxSal;
        for (int i = 0; i < count; i++)
            sal[i] *= invMax;

        sal = BoxBlurSeparable(sal, width, height, Math.Max(2, longEdge / 40));

        // 5. Peak-preserving 1D projections so a shorter secondary character's head stays visible.
        var colProfile = ProjectColumns(sal, width, height);
        var rowProfile = ProjectRows(sal, width, height);

        return (ResampleLinear(colProfile, profileBins), ResampleLinear(rowProfile, profileBins));
    }

    private static float[] ComputeBorderContrastMap(float[] y, float[] cb, float[] cr, int width, int height)
    {
        int bw = Math.Max(2, (int)Math.Round(width * 0.04));
        int bh = Math.Max(2, (int)Math.Round(height * 0.04));

        // Coarse 3D quantization of top, left and right border strips to identify dominant background colours.
        // Bottom is omitted because characters' torsos and legs commonly reach the bottom edge.
        var binCounts = new Dictionary<int, (int Count, float SumY, float SumCb, float SumCr)>();
        int borderTotal = 0;

        void Sample(int idx)
        {
            float fy = y[idx];
            float fcb = cb[idx] * 1.8f;
            float fcr = cr[idx] * 1.8f;

            int qy = (int)MathF.Floor(fy / 24f);
            int qcb = (int)MathF.Floor(fcb / 24f);
            int qcr = (int)MathF.Floor(fcr / 24f);
            int key = (qy * 10000) + (qcb * 100) + qcr;

            if (binCounts.TryGetValue(key, out var cur))
                binCounts[key] = (cur.Count + 1, cur.SumY + fy, cur.SumCb + fcb, cur.SumCr + fcr);
            else
                binCounts[key] = (1, fy, fcb, fcr);

            borderTotal++;
        }

        for (int row = 0; row < height; row++)
        {
            int rowOff = row * width;
            for (int col = 0; col < bw && col < width; col++)
                Sample(rowOff + col);
            for (int col = Math.Max(bw, width - bw); col < width; col++)
                Sample(rowOff + col);
        }

        for (int row = 0; row < bh && row < height; row++)
        {
            int rowOff = row * width;
            for (int col = bw; col < width - bw; col++)
                Sample(rowOff + col);
        }

        var sorted = new List<(int Count, float Y, float Cb, float Cr)>(binCounts.Count);
        foreach (var entry in binCounts.Values)
            sorted.Add((entry.Count, entry.SumY / entry.Count, entry.SumCb / entry.Count, entry.SumCr / entry.Count));
        sorted.Sort((a, b) => b.Count.CompareTo(a.Count));

        int minCount = Math.Max(4, (int)(borderTotal * 0.04f));
        int clusterCount = 0;
        var centersY = new float[6];
        var centersCb = new float[6];
        var centersCr = new float[6];

        for (int i = 0; i < sorted.Count && clusterCount < 6; i++)
        {
            if (sorted[i].Count < minCount && clusterCount >= 1)
                break;

            centersY[clusterCount] = sorted[i].Y;
            centersCb[clusterCount] = sorted[i].Cb;
            centersCr[clusterCount] = sorted[i].Cr;
            clusterCount++;
        }

        var fg = new float[width * height];
        if (clusterCount == 0)
            return fg;

        for (int i = 0; i < fg.Length; i++)
        {
            float fy = y[i];
            float fcb = cb[i] * 1.8f;
            float fcr = cr[i] * 1.8f;

            float minDistSq = float.MaxValue;
            for (int c = 0; c < clusterCount; c++)
            {
                float dy = fy - centersY[c];
                float dcb = fcb - centersCb[c];
                float dcr = fcr - centersCr[c];
                float distSq = (dy * dy) + (dcb * dcb) + (dcr * dcr);
                if (distSq < minDistSq)
                    minDistSq = distSq;
            }

            float dist = MathF.Sqrt(minDistSq);
            fg[i] = Math.Clamp((dist - 12f) / 55f, 0f, 1f);
        }

        return fg;
    }

    private static float[] ComputeGradientMagnitude(float[] y, float[] cb, float[] cr, int width, int height)
    {
        var edge = new float[width * height];

        for (int row = 1; row < height - 1; row++)
        {
            int rowOff = row * width;
            int upOff = (row - 1) * width;
            int downOff = (row + 1) * width;

            for (int col = 1; col < width - 1; col++)
            {
                int idx = rowOff + col;

                float gxy = (y[idx + 1] - y[idx - 1]) * 0.5f;
                float gyy = (y[downOff + col] - y[upOff + col]) * 0.5f;

                float gxcb = (cb[idx + 1] - cb[idx - 1]) * 0.5f;
                float gycb = (cb[downOff + col] - cb[upOff + col]) * 0.5f;

                float gxcr = (cr[idx + 1] - cr[idx - 1]) * 0.5f;
                float gycr = (cr[downOff + col] - cr[upOff + col]) * 0.5f;

                float mag = MathF.Sqrt((gxy * gxy) + (gyy * gyy))
                          + 0.8f * MathF.Sqrt((gxcb * gxcb) + (gycb * gycb))
                          + 0.8f * MathF.Sqrt((gxcr * gxcr) + (gycr * gycr));

                edge[idx] = Math.Clamp(mag / 40f, 0f, 1f);
            }
        }

        return edge;
    }

    private static float[] ComputeSkinMap(
        float[] y, float[] cb, float[] cr, float[] r, float[] b, int count)
    {
        var skin = new float[count];
        for (int i = 0; i < count; i++)
        {
            float dcb = cb[i] - 128f;
            float dcr = cr[i] - 128f;
            float chromaDist = MathF.Sqrt((dcb * dcb) + (dcr * dcr));

            float crScore = Gaussian(cr[i], 144f, 14f);
            float cbScore = Gaussian(cb[i], 116f, 14f);
            float yOk = Math.Clamp((y[i] - 45f) / 35f, 0f, 1f) * Math.Clamp((253f - y[i]) / 8f, 0f, 1f);
            float chromaOk = Math.Clamp((chromaDist - 4f) / 10f, 0f, 1f);
            float warmOk = Math.Clamp((r[i] - b[i] - 4f) / 18f, 0f, 1f);

            skin[i] = crScore * cbScore * yOk * chromaOk * warmOk;
        }

        return skin;
    }

    /// <summary>O(W*H) separable box blur using per-line prefix sums.</summary>
    private static float[] BoxBlurSeparable(float[] src, int width, int height, int radius)
    {
        if (radius <= 0)
            return src;

        var temp = new float[width * height];
        var dst = new float[width * height];
        var prefix = new float[Math.Max(width, height) + 1];

        // Horizontal pass
        for (int row = 0; row < height; row++)
        {
            int rowOff = row * width;
            prefix[0] = 0f;
            for (int col = 0; col < width; col++)
                prefix[col + 1] = prefix[col] + src[rowOff + col];

            for (int col = 0; col < width; col++)
            {
                int left = Math.Max(0, col - radius);
                int right = Math.Min(width - 1, col + radius);
                temp[rowOff + col] = (prefix[right + 1] - prefix[left]) / (right - left + 1);
            }
        }

        // Vertical pass
        for (int col = 0; col < width; col++)
        {
            prefix[0] = 0f;
            for (int row = 0; row < height; row++)
                prefix[row + 1] = prefix[row] + temp[(row * width) + col];

            for (int row = 0; row < height; row++)
            {
                int top = Math.Max(0, row - radius);
                int bottom = Math.Min(height - 1, row + radius);
                dst[(row * width) + col] = (prefix[bottom + 1] - prefix[top]) / (bottom - top + 1);
            }
        }

        return dst;
    }

    private static void NormalizeByPercentile(float[] values, float percentile)
    {
        if (values.Length == 0)
            return;

        // 256-bin histogram approximates the percentile in O(N) without sorting the pixel buffer.
        Span<int> hist = stackalloc int[256];
        for (int i = 0; i < values.Length; i++)
        {
            int bin = Math.Clamp((int)(values[i] * 255f), 0, 255);
            hist[bin]++;
        }

        int targetCount = (int)Math.Ceiling(values.Length * percentile);
        int running = 0;
        int pBin = 255;
        for (int b = 0; b < 256; b++)
        {
            running += hist[b];
            if (running >= targetCount)
            {
                pBin = b;
                break;
            }
        }

        float scale = pBin / 255f;
        if (scale <= 1e-4f)
            return;

        float inv = 1f / scale;
        for (int i = 0; i < values.Length; i++)
            values[i] = Math.Clamp(values[i] * inv, 0f, 1f);
    }

    private static float[] ProjectColumns(float[] sal, int width, int height)
    {
        var profile = new float[width];
        var colVals = new float[height];
        int topK = Math.Max(1, (int)Math.Round(height * 0.18));

        for (int col = 0; col < width; col++)
        {
            float sum = 0f;
            for (int row = 0; row < height; row++)
            {
                float v = sal[(row * width) + col];
                colVals[row] = v;
                sum += v;
            }

            Array.Sort(colVals);
            float topSum = 0f;
            for (int i = height - topK; i < height; i++)
                topSum += colVals[i];

            profile[col] = (0.45f * (sum / height)) + (0.55f * (topSum / topK));
        }

        return profile;
    }

    private static float[] ProjectRows(float[] sal, int width, int height)
    {
        var profile = new float[height];
        var rowVals = new float[width];
        int topK = Math.Max(1, (int)Math.Round(width * 0.18));

        for (int row = 0; row < height; row++)
        {
            int rowOff = row * width;
            float sum = 0f;
            for (int col = 0; col < width; col++)
            {
                float v = sal[rowOff + col];
                rowVals[col] = v;
                sum += v;
            }

            Array.Sort(rowVals);
            float topSum = 0f;
            for (int i = width - topK; i < width; i++)
                topSum += rowVals[i];

            profile[row] = (0.45f * (sum / width)) + (0.55f * (topSum / topK));
        }

        return profile;
    }

    private static float[] ResampleLinear(float[] src, int targetLength)
    {
        var dst = new float[targetLength];
        if (src.Length == 0)
            return dst;

        if (src.Length == 1)
        {
            Array.Fill(dst, src[0]);
            return dst;
        }

        float scale = (float)(src.Length - 1) / Math.Max(1, targetLength - 1);
        for (int i = 0; i < targetLength; i++)
        {
            float pos = i * scale;
            int lo = Math.Clamp((int)MathF.Floor(pos), 0, src.Length - 1);
            int hi = Math.Min(src.Length - 1, lo + 1);
            float frac = pos - lo;
            dst[i] = MathF.Round(src[lo] + ((src[hi] - src[lo]) * frac), 4);
        }

        return dst;
    }

    private static float Gaussian(float x, float mean, float sigma)
    {
        float z = (x - mean) / sigma;
        return MathF.Exp(-0.5f * z * z);
    }
}
