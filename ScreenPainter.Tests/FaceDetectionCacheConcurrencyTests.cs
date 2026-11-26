using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// Detection cache concurrency. Guards two defects: readers enumerated the shared entry list outside
/// the lock (crashing on a concurrent store), and simultaneous requests for one picture both ran the model.
/// </summary>
public class FaceDetectionCacheConcurrencyTests
{
    /// <summary>The delay keeps concurrent callers overlapping, so a missing de-duplication shows up as extra calls.</summary>
    private sealed class SlowCountingDetector : IFaceDetector
    {
        private readonly FaceDetectionResult _result;
        private readonly TimeSpan _delay;
        private int _calls;

        public SlowCountingDetector(FaceDetectionResult result, TimeSpan delay)
        {
            _result = result;
            _delay = delay;
        }

        public int Calls => Volatile.Read(ref _calls);

        public async Task<FaceDetectionResult?> DetectAsync(
            string imagePath,
            AutoFramingOptions options,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
            return _result;
        }
    }

    private static string TempPath(string suffix)
        => Path.Combine(Path.GetTempPath(), "sp-fdcache-race-" + Guid.NewGuid().ToString("N") + suffix);

    private static FaceBox Face() => new() { X = 0.4, Y = 0.4, Width = 0.2, Height = 0.2, Confidence = 0.9 };

    private static FaceDetectionResult Result() => new()
    {
        ImageWidth = 1080,
        ImageHeight = 1080,
        Faces = new[] { Face() }
    };

    [Fact]
    public async Task ConcurrentStoresAndLookups_DoNotThrow()
    {
        string cachePath = TempPath(".json");
        try
        {
            var cache = new FaceDetectionCache(cachePath, NullLogger.Instance, TimeSpan.FromDays(1), 50);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

            var writer = Task.Run(async () =>
            {
                int i = 0;
                while (!stop.IsCancellationRequested)
                    await cache.StoreAsync("img-" + (i++ % 5), 1080, 1080, FaceDetectorModel.Version, new[] { Face() });
            });

            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await cache.TryGetArbitrarySizeAsync("img-0", FaceDetectorModel.Version);
                    await cache.CountAsync();
                }
            });

            // A collection-modified InvalidOperationException would fault one of these.
            await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task TwoConcurrentRequestsForTheSameImage_DetectOnce()
    {
        string cachePath = TempPath(".json");
        string imagePath = TempPath(".jpg");
        try
        {
            await File.WriteAllBytesAsync(imagePath, new byte[200_000]);

            var cache = new FaceDetectionCache(cachePath, NullLogger.Instance, TimeSpan.FromDays(1), 100);
            var detector = new SlowCountingDetector(Result(), TimeSpan.FromMilliseconds(150));

            var first = cache.GetOrDetectAsync("img-1", imagePath, new AutoFramingOptions(), detector);
            var second = cache.GetOrDetectAsync("img-1", imagePath, new AutoFramingOptions(), detector);

            await Task.WhenAll(first, second);

            Assert.Equal(1, detector.Calls);
            Assert.NotNull(await first);
            Assert.NotNull(await second);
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
}
