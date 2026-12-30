// <copyright file="ResourceFeedbackTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Tuning;

namespace Maomi.MQ.Kafka.UnitTests;

public sealed class ResourceFeedbackTests
{
    private readonly SampleClock _clock = new();
    private readonly AdaptiveHillClimber _controller;
    private ResourceFeedback.Usage _usage;
    private int _reads;

    public ResourceFeedbackTests()
    {
        _controller = new(1, 8, 4, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), 10, _clock,
            useResourceFeedback: true, readUsage: () => _usage);
    }

    [Fact]
    public void BacklogSamplesOncePerWindowAndCanRevealPressureBeforeHandlersSaturate()
    {
        Assert.Null(_controller.Evaluate(() => throw new Exception("too early"), out var early));
        Assert.Null(early);
        var first = Window(backlog: 0);
        Assert.Equal(0, first.Backlog);
        Assert.Equal(4, _controller.Current);
        Assert.Equal("probe-up", Window(backlog: 25).Reason);
        Assert.Equal(5, _controller.Current);
        Assert.Equal(2, _reads);
        _controller.Reset();
        Assert.Null(Window(backlog: -1).Backlog);
        Assert.Null(Window(backlog: null).Backlog);
    }

    [Fact]
    public void BacklogFallingButLargeRelativeToThroughputKeepsDemandVisible()
    {
        Assert.Equal("probe-up", Window(backlog: 5000).Reason);
        Assert.Equal("probe-up", Window(records: 130, backlog: 4000).Reason);
        Assert.Equal(7, _controller.Current);
    }

    [Theory]
    [InlineData(0.96, 0.01, "cpu")]
    [InlineData(0.20, 0.20, "gc-pause")]
    public void SustainedProcessPressurePausesGrowthWithoutShrinking(double cpu, double pause, string reason)
    {
        Window(cpu: cpu, pause: pause);
        for (int i = 0; i < 8; i++)
        {
            var sample = Window(backlog: 1000, cpu: cpu, pause: pause);
            Assert.Equal(reason, sample.Reason);
            Assert.Equal(cpu, sample.CpuRatio, 6);
            Assert.Equal(pause, sample.GcPauseRatio, 6);
            Assert.Equal(4, _controller.Current);
        }
        Assert.Equal("probe-up", Window(backlog: 1000).Reason);
    }

    [Fact]
    public void SustainedGcCommittedMemoryCutsOneStepEveryTwoWindows()
    {
        for (int i = 1; i <= 10; i++)
        {
            Assert.Equal("memory", Window(memory: 0.88, backlog: 500).Reason);
            Assert.Equal(Math.Max(1, 4 - i / 2), _controller.Current);
        }
        Assert.Equal("probe-up", Window(memory: 0.5, backlog: 500).Reason);
        Assert.Equal(2, _controller.Current);
    }

    [Fact]
    public void FixedExternalLatencyWithThroughputLossRestoresPriorLevelAndWaits()
    {
        Assert.Equal("latency-probe", Window(ms: 24, backlog: 1000).Reason);
        Assert.Equal(3, _controller.Current);
        Assert.Equal("latency-restore", Window(records: 80, ms: 24, backlog: 1100).Reason);
        for (int i = 0; i < 6; i++) Assert.Equal("latency-hold", Window(ms: 24, backlog: 1000).Reason);
        Assert.Equal(4, _controller.Current);
        Assert.Equal("probe-up", Window(ms: 4, backlog: 2000).Reason);
    }

    [Fact]
    public void LowerContentionCanJustifyAdditionalCutsAndHealthyWindowEndsTrial()
    {
        Window(ms: 40, backlog: 1000);
        Window(ms: 30, backlog: 1000);
        Assert.Equal(2, _controller.Current);
        Window(ms: 8, backlog: 0);
        Assert.Equal(2, _controller.Current);
        Assert.Equal("latency-probe", Window(ms: 20, backlog: 1000).Reason);
        Assert.Equal(1, _controller.Current);
    }

    [Fact]
    public void ErrorSafetyTakesPrecedenceAndClearsPendingRestore()
    {
        Window(ms: 30, backlog: 1000);
        Assert.Equal("errors", Window(records: 70, ms: 30, backlog: 2000, failed: true).Reason);
        Assert.Equal(2, _controller.Current);
        Assert.Equal("latency-probe", Window(records: 65, ms: 30, backlog: 3000).Reason);
        Assert.Equal(1, _controller.Current);
    }

    [Fact]
    public void ResetClearsHistoryAndDoesNotChargeOldUsageToNextAssignment()
    {
        Window(ms: 30, backlog: 1000, memory: 0.1);
        _usage = new(555, 50, 0.2);
        _controller.Reset();
        var fresh = Window(ms: 31, backlog: 2000, cpu: 0.25, pause: 0.03);
        Assert.Equal(0.25, fresh.CpuRatio, 6);
        Assert.Equal(0.03, fresh.GcPauseRatio, 6);
        Assert.Equal("latency-probe", fresh.Reason);
    }

    [Fact]
    public void OnlyBatchAxisCanTryOneStepAboveFloorWhileOverTarget()
    {
        var concurrency = new AdaptiveHillClimber(1, 2, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), 1,
            _clock, useResourceFeedback: true, readUsage: () => _usage);
        concurrency.Observe(100, 20, false, true);
        _clock.Advance();
        Assert.Null(concurrency.Evaluate(() => 200, out var sample));
        Assert.Equal("latency-hold", sample!.Reason);
        Assert.Equal(1, concurrency.Current);
    }

    [Theory]
    [InlineData(130, 21, "batch-keep", 2)]
    [InlineData(101, 20, "batch-revert", 1)]
    [InlineData(150, 24, "batch-revert", 1)]
    public void BatchRecoveryNeedsMoreThroughputAndComparableDuration(int records, int duration, string reason, int expected)
    {
        var batch = new AdaptiveHillClimber(1, 2, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), 1,
            _clock, useResourceFeedback: true, readUsage: () => _usage, batchAxis: true);
        batch.Observe(100, 20, false, true);
        _clock.Advance();
        Assert.Null(batch.Evaluate(() => null, out _));
        batch.Observe(100, 20, false, true);
        _clock.Advance();
        Assert.Equal("batch-recover", batch.Evaluate(() => 1000, out _)?.Reason);
        Assert.Equal(2, batch.Current);
        _clock.Advance();
        Assert.Null(batch.Evaluate(() => 1000, out var insufficient));
        Assert.Equal("insufficient", insufficient!.Reason);
        batch.Observe(records, duration, false, true);
        _clock.Advance();
        batch.Evaluate(() => 800, out var result);
        Assert.Equal(reason, result!.Reason);
        Assert.Equal(expected, batch.Current);
    }

    [Fact]
    public void DisabledFeedbackNeverReadsResourcesAndPreservesLegacyLatencyPolicy()
    {
        var old = new AdaptiveHillClimber(1, 8, 4, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), 1,
            _clock, readUsage: () => throw new Exception("disabled"));
        for (int i = 3; i >= 1; i--)
        {
            old.Observe(1, 30, false, true);
            _clock.Advance();
            Assert.Equal(i, old.Evaluate(() => throw new Exception("disabled"), out var sample)?.Current);
            Assert.Null(sample);
        }
    }

    private AdaptiveHillClimber.FeedbackSample Window(int records = 100, int ms = 5, long? backlog = null,
        double cpu = 0.3, double pause = 0, double memory = 0.1, bool failed = false)
    {
        for (int i = 0; i < 10; i++) _controller.Observe(records, ms, failed, false);
        _usage = new(_usage.CpuSeconds + cpu, _usage.PauseSeconds + pause, memory);
        _clock.Advance();
        _controller.Evaluate(() => { _reads++; return backlog; }, out var sample);
        return Assert.IsType<AdaptiveHillClimber.FeedbackSample>(sample);
    }

    private sealed class SampleClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        internal void Advance() => _now += 1000;
    }
}
