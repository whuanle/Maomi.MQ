// <copyright file="AdaptiveHillClimberTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Tuning;

namespace Maomi.MQ.Kafka.UnitTests;

public sealed class AdaptiveHillClimberTests
{
    private readonly SampleClock _clock = new();
    private readonly AdaptiveHillClimber _controller;

    public AdaptiveHillClimberTests()
    {
        _controller = new(1, 8, 2, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100), 10, _clock);
    }

    [Fact]
    public void RespectsWindowAndIgnoresIdleAndUndersampledPeriods()
    {
        for (int i = 0; i < 9; i++) _controller.Observe(100, 1, false, true);
        Assert.Null(_controller.Evaluate());
        _clock.Advance();
        Assert.Null(_controller.Evaluate());
        _clock.Advance();
        Assert.Null(_controller.Evaluate());
        Assert.Equal(2, _controller.Current);
        Assert.Equal(3, Window(100)?.Current);
        _clock.Advance();
        Assert.Null(_controller.Evaluate());
        Assert.Equal(4, Window(20)?.Current);
    }

    [Fact]
    public void SustainedImprovementClimbsThenHoldsCeilingUnderPressure()
    {
        Assert.Equal(3, Window(100)?.Current);
        Assert.Equal(5, Window(120)?.Current);
        Assert.Equal(8, Window(160)?.Current);
        for (int i = 0; i < 50; i++) Assert.Null(Window(200));
        Assert.Equal(8, _controller.Current);
    }

    [Fact]
    public void FailedProbeRollsBackAndBackoffGrowsOnPlateaus()
    {
        Assert.Equal(3, Window(100)?.Current);
        var rollback = Window(104);
        Assert.Equal("rollback", rollback?.Reason);
        Assert.Equal(2, rollback?.Current);
        for (int i = 0; i < 2; i++) Assert.Null(Window(100));
        Assert.Equal(3, Window(100)?.Current);
        Assert.Equal(2, Window(100)?.Current);
        for (int i = 0; i < 4; i++) Assert.Null(Window(100));
        Assert.Equal(3, Window(100)?.Current);
    }

    [Fact]
    public void SettlesForSmallerSettingOnNearTieButRejectsSignificantLoss()
    {
        Assert.Null(Window(100, pressure: false));
        Assert.Equal(1, Window(100, pressure: false)?.Current);
        Assert.Null(Window(98, pressure: false));
        Assert.Equal(1, _controller.Current);
        Assert.Equal(2, Window(100)?.Current);
        Assert.Null(Window(130, pressure: false));
        Assert.Equal(1, Window(130, pressure: false)?.Current);
        Assert.Equal(2, Window(100, pressure: false)?.Current);
    }

    [Fact]
    public void AbruptHandlerCostChangeInvalidatesOldThroughput()
    {
        Assert.Equal(3, Window(100)?.Current);
        Assert.Equal(4, Window(20, ms: 30)?.Current);
        Assert.Equal(6, Window(30, ms: 30)?.Current);
        Assert.Equal("latency", Window(50, ms: 101)?.Reason);
        Assert.Equal(4, _controller.Current);
    }

    [Fact]
    public void ErrorsExcludeFailedRecordsAndCannotReduceBelowMinimum()
    {
        Assert.Equal(3, Window(100, failures: 1)?.Current);
        var change = Window(200, failures: 2);
        Assert.Equal("errors", change?.Reason);
        Assert.Equal(19600d, change!.Throughput);
        Assert.Equal(1, Window(200, failures: 100)?.Current);
        Assert.Null(Window(200, failures: 100));
        Assert.Equal(1, _controller.Current);
    }

    [Fact]
    public void ParallelWorkersProduceOneConsistentSnapshotAndRebalanceDiscardsOldSamples()
    {
        Parallel.For(0, 10000, _ => _controller.Observe(10, 5, false, true));
        _clock.Advance();
        var decision = _controller.Evaluate();
        Assert.Equal(100000d, decision!.Throughput);
        Assert.Equal(5d, decision.MeanDurationMs);
        Assert.Null(_controller.Evaluate());
        _controller.Reset();
        Assert.Equal(4, Window(1)?.Current);
    }

    private AdaptiveHillClimber.TuningDecision? Window(int records, int failures = 0, int ms = 1, bool pressure = true)
    {
        for (int i = 0; i < 100; i++) _controller.Observe(records, ms, i < failures, pressure);
        _clock.Advance();
        return _controller.Evaluate();
    }

    private sealed class SampleClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Advance() => _now += 1000;
    }
}
