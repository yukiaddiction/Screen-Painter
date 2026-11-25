using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// The model version is part of a cached detection's identity. The defect: the arbitrary-size
/// lookup matched on the key prefix alone, so a bumped model kept reusing the previous model's face
/// boxes instead of re-detecting.
/// </summary>
public class FaceDetectionCacheModelVersionTests
{
    private sealed class CountingDetector : IFaceDetector
    {
        private readonly FaceDetectionResult? _result;

        public CountingDetector(FaceDetectionResult? result) => _result = result;

        public int Calls { get; private set; }

        public Task<FaceDetectionResult?> DetectAsync(
            string imagePath,
            AutoFramingOptions options,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_result);
        }
    }

    private static string TempPath(string suffix)
        => Path.Combine(Path.GetTempPath(), "sp-fdcache-" + Guid.NewGuid().ToString("N") + suffix);

    private static FaceBox Face() => new() { X = 0.4, Y = 0.4, Width = 0.2, Height = 0.2, Confidence = 0.9 };

    private static FaceDetectionResult Result() => new()
    {
        ImageWidth = 1080,
        ImageHeight = 1080,
        Faces = new[] { Face() }
    };

    [Fact]
    public async Task ADetectionFromAnotherModelVersion_IsNotReused()
    {
        string cachePath = TempPath(".json");
        string imagePath = TempPath(".jpg");
        try
        {
            await File.WriteAllBytesAsync(imagePath, new byte[200_000]);

            var cache = new FaceDetectionCache(cachePath, NullLogger.Instance, TimeSpan.FromDays(1), 100);
            await cache.StoreAsync("img-1", 1080, 1080, "some-older-model", new[] { Face() });

            var detector = new CountingDetector(Result());

            var hit = await cache.GetOrDetectAsync("img-1", imagePath, new AutoFramingOptions(), detector);

            Assert.NotNull(hit);
            Assert.Equal(1, detector.Calls);
        }
        finally
        {
            foreach (string path in new[] { cachePath, imagePath })
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task ADetectionFromTheCurrentModelVersion_IsReused()
    {
        string cachePath = TempPath(".json");
        string imagePath = TempPath(".jpg");
        try
        {
            await File.WriteAllBytesAsync(imagePath, new byte[200_000]);

            var cache = new FaceDetectionCache(cachePath, NullLogger.Instance, TimeSpan.FromDays(1), 100);
            await cache.StoreAsync("img-1", 1080, 1080, FaceDetectorModel.Version, new[] { Face() });

            var detector = new CountingDetector(Result());

            var hit = await cache.GetOrDetectAsync("img-1", imagePath, new AutoFramingOptions(), detector);

            Assert.NotNull(hit);
            Assert.Equal(0, detector.Calls);
            Assert.Equal(1080, hit!.ImageWidth);
        }
        finally
        {
            foreach (string path in new[] { cachePath, imagePath })
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task EntriesFromAnotherModelVersion_AreDroppedWhenTheCacheLoads()
    {
        string cachePath = TempPath(".json");
        try
        {
            await File.WriteAllTextAsync(cachePath,
                "[{\"key\":\"img-1|1080x1080|some-older-model\",\"modelVersion\":\"some-older-model\"," +
                "\"imageWidth\":1080,\"imageHeight\":1080,\"faces\":[],\"detectedAtUtc\":\"" +
                DateTime.UtcNow.ToString("O") + "\"}]");

            var cache = new FaceDetectionCache(cachePath, NullLogger.Instance, TimeSpan.FromDays(1), 100);

            Assert.Equal(0, await cache.CountAsync());
        }
        finally
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }
}
