using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The shared store behind <see cref="RollingScalarSeries"/> and
/// <see cref="RollingDirectionSeries"/>: eviction, compaction, seeding and
/// the warmup gate, exercised through both public series so their public
/// behaviour stays pinned.</summary>
public class TimeWindowBufferTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    private static (FakeTimeProvider clock, RollingScalarSeries series) NewScalar()
    {
        var clock = new FakeTimeProvider(TestClock.FixedUtcNow);
        return (clock, new RollingScalarSeries(Retention, clock));
    }

    [Test]
    public async Task LongRun_KeepsOnlyTheRetentionWindow_InOrder()
    {
        var (clock, series) = NewScalar();

        // 3x the retention, one sample every 10 s: eviction and
        // compaction run many times.
        for (int i = 0; i < 180; i++)
        {
            series.Add(i);
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        var all = series.SnapshotIn(Retention);
        await Assert.That(all.Count).IsEqualTo(60);
        await Assert.That(all[0].Value).IsEqualTo(120.0);
        await Assert.That(all[^1].Value).IsEqualTo(179.0);
        await Assert.That(all.Zip(all.Skip(1), (a, b) => a.Time < b.Time).All(x => x)).IsTrue();
        await Assert.That(series.Count).IsEqualTo(60);
    }

    [Test]
    public async Task Count_EvictsExpiredSamplesWithoutAnyAdd()
    {
        var (clock, series) = NewScalar();
        series.Add(1);
        series.Add(2);

        clock.Advance(Retention + TimeSpan.FromSeconds(1));

        await Assert.That(series.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Count_LeavesOutTheExpired_AlsoWhileTheyAreStillHeld()
    {
        var (clock, series) = NewScalar();
        for (int i = 0; i < 4; i++)
        {
            series.Add(i);
            clock.Advance(TimeSpan.FromMinutes(3));
        }

        await Assert.That(series.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Warmup_IsNotMetByASampleThatHasExpired()
    {
        var (clock, series) = NewScalar();
        series.Add(1);
        clock.Advance(Retention - TimeSpan.FromSeconds(10));
        series.Add(2);
        clock.Advance(TimeSpan.FromSeconds(30));

        // Half a minute of samples is no half of ten minutes.
        await Assert.That(series.Mean(Retention)).IsNull();
    }

    [Test]
    public async Task ClockSetBack_TheNewSampleReplacesTheLaterOnes()
    {
        var (clock, series) = NewScalar();
        for (int i = 0; i < 4; i++)
        {
            series.Add(i);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        // To 30 s after the second sample.
        clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromSeconds(150));
        series.Add(9);

        await Assert.That(series.SnapshotIn(Retention).Select(s => s.Value).SequenceEqual([0, 1, 9])).IsTrue();

        clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromDays(1));
        series.Add(5);

        await Assert.That(series.SnapshotIn(Retention).Select(s => s.Value).SequenceEqual([5])).IsTrue();
    }

    [Test]
    public async Task Seed_AfterEvictionAdvancedTheHead_InsertsBeforeTheOldestLiveSample()
    {
        var (clock, series) = NewScalar();
        // One live sample a minute for half an hour: the head has moved on
        // many times. After 8.5 more quiet minutes only the newest sample
        // is still within retention, 30 s after the window start.
        for (int i = 0; i < 30; i++)
        {
            series.Add(1000 + i);
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        clock.Advance(TimeSpan.FromSeconds(8.5 * 60));
        var live = series.SnapshotIn(Retention);
        await Assert.That(live.Count).IsEqualTo(1);
        var oldestLive = live[0].Time;

        series.Seed([
            (oldestLive.AddSeconds(-15), 3.0),
            (oldestLive.AddSeconds(-10), 2.0),
            (oldestLive.AddSeconds(-5), 1.0),
        ], TimeSpan.FromSeconds(5));

        var all = series.SnapshotIn(Retention);
        await Assert.That(all.Select(s => s.Value).ToArray()).IsEquivalentTo(new[] { 3.0, 2.0, 1.0, 1029.0 });
        await Assert.That(all.Zip(all.Skip(1), (a, b) => a.Time < b.Time).All(x => x)).IsTrue();
    }

    /// <summary>A minute sampled live every 5 s, three minutes asleep and
    /// another minute live; live values are 1, the clock stands at the last
    /// one.</summary>
    private static (FakeTimeProvider clock, RollingScalarSeries series) NewWithAHole()
    {
        var (clock, series) = NewScalar();
        void SampleAMinute()
        {
            for (int i = 0; i <= 12; i++)
            {
                if (i > 0) clock.Advance(TimeSpan.FromSeconds(5));
                series.Add(1);
            }
        }
        SampleAMinute();
        clock.Advance(TimeSpan.FromMinutes(3));
        SampleAMinute();
        return (clock, series);
    }

    /// <summary>The last six minutes as the server recorded them, of value 2,
    /// one every 5 s.</summary>
    private static (DateTime, double)[] Recorded(FakeTimeProvider clock, TimeSpan shiftedBy = default)
    {
        var start = clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(6) + shiftedBy;
        return [.. Enumerable.Range(0, 73).Select(i => (start.AddSeconds(5 * i), 2.0))];
    }

    [Test]
    public async Task Seed_FillsTheTimeBeforeAndTheHoles_AndLeavesTheLiveStretches()
    {
        var (clock, series) = NewWithAHole();

        series.Seed(Recorded(clock), TimeSpan.FromSeconds(5));

        var all = series.SnapshotIn(Retention);
        await Assert.That(all.Zip(all.Skip(1), (a, b) => b.Time - a.Time).All(gap => gap == TimeSpan.FromSeconds(5))).IsTrue();
        // A minute before, a minute live, the hole, a minute live.
        double[] expected = [.. Enumerable.Repeat(2.0, 12), .. Enumerable.Repeat(1.0, 13), .. Enumerable.Repeat(2.0, 35), .. Enumerable.Repeat(1.0, 13)];
        await Assert.That(all.Select(s => s.Value).SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(2)]
    [Arguments(-2)]
    public async Task Seed_Again_AddsNothing_AlsoWithItsTimesMovedALittle(int seconds)
    {
        var (clock, series) = NewWithAHole();
        series.Seed(Recorded(clock), TimeSpan.FromSeconds(5));
        long version = series.Version;
        int count = series.Count;

        series.Seed(Recorded(clock, TimeSpan.FromSeconds(seconds)).Where(r => r.Item1 >= clock.GetUtcNow().UtcDateTime.AddMinutes(-6)),
            TimeSpan.FromSeconds(5));

        await Assert.That(series.Count).IsEqualTo(count);
        await Assert.That(series.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Seed_WithoutAGap_Throws()
    {
        var (_, series) = NewScalar();
        await Assert.That(() => series.Seed([], TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Seed_OutsideRetentionOrFuture_IsIgnored_AndDoesNotBumpVersion()
    {
        var (clock, series) = NewScalar();
        series.Add(5);
        long before = series.Version;
        var now = clock.GetUtcNow().UtcDateTime;

        series.Seed([(now - Retention - TimeSpan.FromMinutes(1), 1.0), (now + TimeSpan.FromMinutes(1), 2.0)], TimeSpan.FromSeconds(5));

        await Assert.That(series.Version).IsEqualTo(before);
        await Assert.That(series.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Seed_TakesFromTheStartOfTheRetentionToNow_InTimeOrder()
    {
        var (clock, series) = NewScalar();
        var now = clock.GetUtcNow().UtcDateTime;

        series.Seed([(now - Retention, 1), (now - TimeSpan.FromMinutes(5), 2), (now - TimeSpan.FromMinutes(7), 3),
            (now - TimeSpan.FromMinutes(5), 4), (now, 5)], TimeSpan.FromSeconds(5));

        await Assert.That(series.SnapshotIn(Retention).Select(s => s.Value).SequenceEqual([1, 2, 5])).IsTrue();
    }

    [Test]
    public async Task Seed_ASampleThatHasExpired_KeepsNoRecordedOneOut()
    {
        var (clock, series) = NewScalar();
        series.Add(1);
        clock.Advance(Retention + TimeSpan.FromSeconds(1));

        series.Seed([(clock.GetUtcNow().UtcDateTime - Retention + TimeSpan.FromSeconds(1), 2)], TimeSpan.FromSeconds(5));

        await Assert.That(series.SnapshotIn(Retention).Select(s => s.Value).SequenceEqual([2])).IsTrue();
    }

    [Test]
    public async Task Seed_Null_Throws()
    {
        var (_, series) = NewScalar();

        await Assert.That(() => series.Seed(null!, TimeSpan.FromSeconds(5))).Throws<ArgumentNullException>();
        await Assert.That(() => new RollingDirectionSeries(Retention, TestClock.New()).Seed(null!, TimeSpan.FromSeconds(5))).Throws<ArgumentNullException>();
    }

    [Test]
    [Arguments(-0.1)]
    [Arguments(1.1)]
    public async Task Query_WithWarmupRatioOutsideZeroToOne_ReturnsNull(double ratio)
    {
        var (clock, series) = NewScalar();
        series.Add(1);
        clock.Advance(TimeSpan.FromMinutes(5));
        series.Add(2);

        await Assert.That(series.Mean(TimeSpan.FromMinutes(1), ratio)).IsNull();
        await Assert.That(series.Stats(TimeSpan.FromMinutes(1), ratio)).IsNull();
    }

    [Test]
    public async Task Warmup_ZeroRatio_PublishesImmediately_FullRatioWaitsForTheWholeWindow()
    {
        var (clock, series) = NewScalar();
        series.Add(4);
        clock.Advance(TimeSpan.FromSeconds(30));
        series.Add(6);

        await Assert.That(series.Mean(TimeSpan.FromMinutes(1), 0.0)).IsEqualTo(5.0);
        await Assert.That(series.Mean(TimeSpan.FromMinutes(1), 1.0)).IsNull();

        clock.Advance(TimeSpan.FromSeconds(30));
        await Assert.That(series.Mean(TimeSpan.FromMinutes(1), 1.0)).IsEqualTo(5.0);
    }

    [Test]
    public async Task Window_EdgeSampleExactlyAtTheCutoff_IsIncluded()
    {
        var (clock, series) = NewScalar();
        series.Add(1);
        clock.Advance(TimeSpan.FromMinutes(1));
        series.Add(3);

        // Window = exactly the age of the first sample.
        await Assert.That(series.SnapshotIn(TimeSpan.FromMinutes(1)).Count).IsEqualTo(2);
        await Assert.That(series.Mean(TimeSpan.FromMinutes(1), 0.0)).IsEqualTo(2.0);
    }

    private readonly record struct Stamped(DateTime Ts) : ITimedSample;

    private static TimeWindowBuffer<Stamped> NewBuffer(FakeTimeProvider clock, TimeSpan retention) => new(retention, clock);

    private static void Sample(TimeWindowBuffer<Stamped> buffer, FakeTimeProvider clock, int count, TimeSpan between)
    {
        for (int i = 0; i < count; i++)
        {
            buffer.Add(new Stamped(buffer.Now));
            clock.Advance(between);
        }
    }

    [Test]
    public async Task WithoutAnyQuery_TheExpiredDoNotPileUp()
    {
        var clock = TestClock.New();
        var buffer = NewBuffer(clock, TimeSpan.FromSeconds(10));

        Sample(buffer, clock, 1000, TimeSpan.FromSeconds(1));

        await Assert.That(buffer.End - buffer.Head).IsEqualTo(11);
        await Assert.That(buffer.End).IsLessThanOrEqualTo(22);
    }

    [Test]
    public async Task WhatExpired_IsNeitherFoundNorKeptByASeed()
    {
        var clock = TestClock.New();
        var buffer = NewBuffer(clock, Retention);
        Sample(buffer, clock, 4, TimeSpan.FromMinutes(3));
        buffer.EvictOlderThan(buffer.Now - Retention);
        await Assert.That(buffer.Head).IsEqualTo(1);
        await Assert.That(buffer.FirstIndexSince(DateTime.MinValue)).IsEqualTo(1);

        buffer.Seed([new Stamped(buffer.Now - TimeSpan.FromMinutes(1))], TimeSpan.FromSeconds(5));

        await Assert.That((buffer.Head, buffer.End)).IsEqualTo((0, 4));
    }

    [Test]
    public async Task AnEmptyBuffer_AnswersNoQuery() =>
        await Assert.That(NewBuffer(TestClock.New(), Retention).TryPrepareQuery(TimeSpan.FromMinutes(1), 0, out _)).IsFalse();
}
