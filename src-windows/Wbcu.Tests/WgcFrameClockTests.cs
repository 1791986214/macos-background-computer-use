using Wbcu.Windows.Capture;
using Xunit;

namespace Wbcu.Tests;

public sealed class WgcFrameClockTests
{
    private const long Frequency = 24_000_000;
    private const long QpcNow = 12_345_678_000;

    [Fact]
    public void TimeSpanProjectionUsesNativeFrequencyAndPreservesAge()
    {
        long raw = (long)((Int128)QpcNow * TimeSpan.TicksPerSecond / Frequency) - 17 * TimeSpan.TicksPerMillisecond;
        var reading = new WgcClockReading(raw, QpcNow, Frequency);
        var clock = new WgcFrameClock();

        Assert.True(clock.Observe(reading, out _));
        Assert.Equal(WgcClockBasis.QpcTimeSpan, clock.Basis);
        Assert.True(reading.TryAge(clock.Basis, 800, out var age));
        Assert.Equal(170_000, age);
        Assert.False(reading.TryAge(clock.Basis, 16, out _));
    }

    [Fact]
    public void NativeProjectionNeedsTwoAdvancingFreshSamples()
    {
        var clock = new WgcFrameClock();
        long raw = QpcNow - Frequency / 100;
        var first = new WgcClockReading(raw, QpcNow, Frequency);
        Assert.False(clock.Observe(first, out var reason));
        Assert.Equal("confirming_native_qpc_basis", reason);
        Assert.False(clock.Observe(first, out _));
        Assert.Equal(WgcClockBasis.Unestablished, clock.Basis);

        var second = new WgcClockReading(raw + Frequency / 50, QpcNow + Frequency / 50, Frequency);
        Assert.True(clock.Observe(second, out _));
        Assert.Equal(WgcClockBasis.NativeQpcTicks, clock.Basis);
        Assert.True(second.TryAge(clock.Basis, 800, out var age));
        Assert.Equal(100_000, age);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(500_000_000L)]
    [InlineData(491_990_000L)] // 801 ms old
    [InlineData(501_010_000L)] // 101 ms in the future
    public void InvalidOldFutureAndUnrelatedEpochStayRejected(long raw)
    {
        var clock = new WgcFrameClock();
        var target = new WgcClockReading(raw, 500_000_000, TimeSpan.TicksPerSecond);
        if (raw == 500_000_000L)
        {
            Assert.True(clock.Observe(target, out _));
            Assert.Equal(WgcClockBasis.QpcTimeSpan, clock.Basis);
        }
        else
        {
            Assert.False(clock.Observe(target, out _));
        }
    }

    [Fact]
    public void EstablishedStreamCannotReinterpretUnrelatedStampsAsFresh()
    {
        var clock = new WgcFrameClock();
        var normalized = (long)((Int128)QpcNow * TimeSpan.TicksPerSecond / Frequency);
        Assert.True(clock.Observe(new WgcClockReading(normalized, QpcNow, Frequency), out _));
        Assert.False(clock.Observe(new WgcClockReading(QpcNow, QpcNow, Frequency), out _));
        Assert.Equal(WgcClockBasis.QpcTimeSpan, clock.Basis);
    }

    [Fact]
    public void NearInt64CounterLimitDoesNotOverflowOrRoundAwayAge()
    {
        var now = long.MaxValue - 500;
        var reading = new WgcClockReading(now - 24_000, now, Frequency);
        Assert.True(reading.TryAge(WgcClockBasis.NativeQpcTicks, 800, out var age));
        Assert.Equal(10_000, age);
        Assert.False(reading.TryAge(WgcClockBasis.QpcTimeSpan, 800, out _));
        Assert.Contains(now.ToString(), reading.Diagnostic);
        Assert.Contains("unavailable", (reading with { QpcFrequency = 0 }).Diagnostic);
    }

    [Fact]
    public void DifferentPlausibleUnitsDoNotPublishAnAmbiguousStamp()
    {
        var clock = new WgcFrameClock();
        var reading = new WgcClockReading(3_999_000, 8_000_000, 20_000_000);
        Assert.False(clock.Observe(reading, out var reason));
        Assert.Equal("compositor_timestamp_basis_ambiguous", reason);
    }

    [Fact]
    public void Pc004EarlyFrameWaitsForItsOwnTimestampUsingFreshQpc()
    {
        var initial = new WgcClockReading(1_888_854_722_579, 1_888_854_495_456, TimeSpan.TicksPerSecond);
        var clock = new WgcFrameClock();
        Assert.True(clock.Observe(initial, out _));
        Assert.False(initial.TryAge(clock.Basis, 800, out _));
        Assert.Equal(-227_123, (long)initial.TimeSpanDelta);

        var waits = new List<int>();
        var qpc = initial.QpcRaw;
        WgcClockReading Read(long raw)
        {
            Assert.Equal(initial.CompositorRaw, raw);
            return initial with { QpcRaw = qpc };
        }
        void Wait(int ms)
        {
            waits.Add(ms);
            // Simulate an early wake at 22 ms. The pump must resample and
            // wait another millisecond before publishing these same pixels.
            var elapsed = waits.Count == 1 ? 22 : ms;
            qpc += elapsed * TimeSpan.TicksPerMillisecond;
        }

        Assert.True(WgcFrameClock.WaitUntilDue(initial, clock.Basis, Read, Wait, out var due));
        Assert.Equal(new[] { 23, 1 }, waits);
        Assert.Equal(initial.CompositorRaw, due.CompositorRaw);
        Assert.True(due.TryAge(clock.Basis, 800, out var age));
        Assert.Equal(2_877, age);
    }

    [Fact]
    public void DueWaitRejectsTooFarFutureWithoutSleeping()
    {
        var raw = QpcNow + 101 * TimeSpan.TicksPerMillisecond;
        var reading = new WgcClockReading(raw, QpcNow, TimeSpan.TicksPerSecond);
        Assert.False(WgcFrameClock.WaitUntilDue(reading, WgcClockBasis.QpcTimeSpan,
            _ => throw new InvalidOperationException("no sample should be needed"),
            _ => throw new InvalidOperationException("no sleep should be needed"), out _));
    }

    [Fact]
    public void DueWaitRejectsOverstaleAfterWakingAndDoesNotRebase()
    {
        var initial = new WgcClockReading(QpcNow + 23 * TimeSpan.TicksPerMillisecond, QpcNow, TimeSpan.TicksPerSecond);
        var stale = initial with { QpcRaw = initial.CompositorRaw + 801 * TimeSpan.TicksPerMillisecond };

        Assert.False(WgcFrameClock.WaitUntilDue(initial, WgcClockBasis.QpcTimeSpan,
            _ => stale, duration => Assert.Equal(23, duration), out var due));
        Assert.Equal(stale, due);
    }

    [Fact]
    public void DueWaitStopsWithinBudgetWhenClockDoesNotAdvance()
    {
        var initial = new WgcClockReading(QpcNow + 23 * TimeSpan.TicksPerMillisecond, QpcNow, TimeSpan.TicksPerSecond);
        var spent = 0;
        Assert.False(WgcFrameClock.WaitUntilDue(initial, WgcClockBasis.QpcTimeSpan, _ => initial,
            duration => spent += duration, out _));
        Assert.InRange(spent, 23, WgcFrameClock.MaxLeadMs);
    }

    [Fact]
    public void SubTickFutureInNativeDomainIsNotRoundedToAgeZero()
    {
        var reading = new WgcClockReading(QpcNow + 1, QpcNow, Frequency);
        Assert.Equal(-1, (long)reading.NativeDelta);
        Assert.False(reading.TryAge(WgcClockBasis.NativeQpcTicks, 800, out _));
    }

    [Fact]
    public void DueWaitRejectsAResampleForAnotherCompositorFrame()
    {
        var initial = new WgcClockReading(QpcNow + 23 * TimeSpan.TicksPerMillisecond, QpcNow, TimeSpan.TicksPerSecond);
        Assert.False(WgcFrameClock.WaitUntilDue(initial, WgcClockBasis.QpcTimeSpan,
            _ => initial with { CompositorRaw = initial.CompositorRaw - 1 }, _ => { }, out _));
    }
}
