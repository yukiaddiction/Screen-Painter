using System;
using Screen_Painter.Services.Cache;

namespace ScreenPainter.Tests;

public class CloudRefillBackoffTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RecordFailure_EscalatesExponentiallyAndCapsAtThirtyMinutes()
    {
        var backoff = new CloudRefillBackoff();

        Assert.True(backoff.CanAttempt("col-1", T0));

        var d1 = backoff.RecordFailure("col-1", T0);
        Assert.Equal(TimeSpan.FromMinutes(1), d1);
        Assert.False(backoff.CanAttempt("col-1", T0.AddSeconds(30)));
        Assert.True(backoff.CanAttempt("col-1", T0.AddMinutes(1)));

        var d2 = backoff.RecordFailure("col-1", T0.AddMinutes(1));
        var d3 = backoff.RecordFailure("col-1", T0.AddMinutes(3));
        var d4 = backoff.RecordFailure("col-1", T0.AddMinutes(8));
        var d5 = backoff.RecordFailure("col-1", T0.AddMinutes(23));
        var d6 = backoff.RecordFailure("col-1", T0.AddMinutes(53));

        Assert.Equal(TimeSpan.FromMinutes(2), d2);
        Assert.Equal(TimeSpan.FromMinutes(5), d3);
        Assert.Equal(TimeSpan.FromMinutes(15), d4);
        Assert.Equal(TimeSpan.FromMinutes(30), d5);
        Assert.Equal(TimeSpan.FromMinutes(30), d6);
    }

    [Fact]
    public void ResetAndResetAll_ImmediatelyAllowRetry()
    {
        var backoff = new CloudRefillBackoff();
        backoff.RecordFailure("col-1", T0);
        backoff.RecordFailure("col-2", T0);

        backoff.Reset("col-1");
        Assert.True(backoff.CanAttempt("col-1", T0.AddSeconds(1)));
        Assert.False(backoff.CanAttempt("col-2", T0.AddSeconds(1)));

        backoff.ResetAll();
        Assert.True(backoff.CanAttempt("col-2", T0.AddSeconds(1)));
    }

    [Fact]
    public void RecordCatalogFullyCached_SuppressesImmediateRetriesWithoutEscalatingFailures()
    {
        var backoff = new CloudRefillBackoff();
        backoff.RecordCatalogFullyCached("col-small", T0);

        Assert.False(backoff.CanAttempt("col-small", T0.AddMinutes(10)));
        Assert.True(backoff.CanAttempt("col-small", T0.AddMinutes(30)));

        // Subsequent real failure starts fresh at 1 minute, not escalated.
        Assert.Equal(TimeSpan.FromMinutes(1), backoff.RecordFailure("col-small", T0.AddMinutes(30)));
    }
}
