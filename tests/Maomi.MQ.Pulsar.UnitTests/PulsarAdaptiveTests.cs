// <copyright file="PulsarAdaptiveTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using DotPulsar;
using Maomi.MQ.Pulsar.Tuning;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maomi.MQ.Pulsar.UnitTests;

[Collection("Pulsar adaptive telemetry")]
public sealed class PulsarAdaptiveTests
{
    [Theory]
    [InlineData(SubscriptionType.Exclusive)]
    [InlineData(SubscriptionType.Failover)]
    [InlineData(SubscriptionType.KeyShared)]
    public void AdaptiveRejectsOrderedModesEvenWithOneWorker(SubscriptionType mode)
    {
        var options = new PulsarOptions();
        Assert.Throws<ArgumentException>(() => options.SubscribeAdaptive<string, Handler>(
            "orders", "billing", Schema.String, 1, new() { InitialConcurrency = 1 }, c => c.SubscriptionType = mode));
        Assert.Empty(options.Subscriptions);
    }

    [Fact]
    public void InvalidLimitsAreRejectedBeforeNativeConsumerCreation()
    {
        var options = new PulsarOptions();
        void Register(PulsarAutoTuneOptions tuning) =>
            options.SubscribeAdaptive<string, Handler>("orders", "billing", Schema.String, 4, tuning);
        Assert.Throws<ArgumentNullException>(() => Register(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { MinConcurrency = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { MinConcurrency = 3 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { InitialConcurrency = 5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { SampleInterval = TimeSpan.FromMilliseconds(99) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { TargetHandlerDuration = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(new() { MinSamples = 0 }));
        Assert.Empty(options.Subscriptions);
        Register(new());
        Assert.Single(options.Subscriptions);
    }

    [Fact]
    public async Task DownshiftRetiresOccupiedSlotsAndAnUpshiftCanReclaimThem()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var slots = new PulsarAdaptiveSlots(new() { InitialConcurrency = 3 }, 4, "test", NullLogger.Instance);
        for (int i = 0; i < 3; i++) await slots.EnterAsync(timeout.Token);
        Assert.True(slots.Saturated);
        slots.Resize(-2);
        var waiting = slots.EnterAsync(timeout.Token);
        slots.Exit();
        Assert.False(waiting.IsCompleted);
        slots.Resize(1);
        Assert.False(waiting.IsCompleted);
        slots.Exit();
        await waiting;
        Assert.True(slots.Saturated);
        slots.Resize(2);
        await slots.EnterAsync(timeout.Token);
        await slots.EnterAsync(timeout.Token);
        Assert.True(slots.Saturated);
        for (int i = 0; i < 4; i++) slots.Exit();
        slots.Resize(-3);
        await slots.EnterAsync(timeout.Token);
        Assert.True(slots.Saturated);
        slots.Exit();
    }

    [Fact]
    public async Task HealthyPressureRaisesTargetThenFailureLowersItDespiteCallbackException()
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var changes = Channel.CreateUnbounded<int>();
        var values = new ConcurrentQueue<int>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "Maomi.MQ.Pulsar" && instrument.Name == "maomi.mq.pulsar.consumer.concurrency")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => values.Enqueue(value));
        listener.Start();
        int resourceCallbacks = 0;
        var tuning = new PulsarAutoTuneOptions
        {
            InitialConcurrency = 1,
            SampleInterval = TimeSpan.FromMilliseconds(100),
            MinSamples = 1,
            BacklogProvider = () => Interlocked.Increment(ref resourceCallbacks),
            OnSample = _ => Interlocked.Increment(ref resourceCallbacks),
            OnChanged = target =>
            {
                changes.Writer.TryWrite(target);
                throw new InvalidOperationException("test notification failure");
            },
        };
        using var slots = new PulsarAdaptiveSlots(tuning, 2, "test", NullLogger.Instance);
        slots.Controller.Observe(1, 1, false, true);
        var evaluation = slots.EvaluateAsync(shutdown);
        try
        {
            Assert.Equal(2, await changes.Reader.ReadAsync(shutdown.Token));
            Assert.Contains(2, values);
            slots.Controller.Observe(1, 1, true, true);
            Assert.Equal(1, await changes.Reader.ReadAsync(shutdown.Token));
            Assert.Contains(1, values);
            Assert.Equal(0, resourceCallbacks);
        }
        finally
        {
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        }
    }

    [Fact]
    public async Task ReadsBacklogOncePerWindowAndFallsBackToLocalDepthAcrossCallbackFailures()
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var samples = Channel.CreateUnbounded<PulsarTuningSample>();
        var depths = new ConcurrentQueue<(long Count, string? Source)>();
        var ratios = new ConcurrentQueue<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "Maomi.MQ.Pulsar" &&
                instrument.Name is "maomi.mq.pulsar.consumer.backlog" or "maomi.mq.pulsar.consumer.resource.ratio")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => depths.Enqueue((value, tags[0].Value as string)));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => ratios.Enqueue(tags[0].Value as string));
        listener.Start();
        int reads = 0, localReads = 0;
        var tuning = new PulsarAutoTuneOptions
        {
            UseResourceFeedback = true,
            InitialConcurrency = 1,
            SampleInterval = TimeSpan.FromMilliseconds(100),
            MinSamples = 1,
            BacklogProvider = () => Interlocked.Increment(ref reads) switch
            {
                1 => 0L,
                2 => -1L,
                3 => null,
                4 => throw new InvalidOperationException("cache unavailable"),
                _ => 123L,
            },
            OnSample = sample =>
            {
                samples.Writer.TryWrite(sample);
                throw new InvalidOperationException("sample sink unavailable");
            },
        };
        using var slots = new PulsarAdaptiveSlots(tuning, 2, "test", NullLogger.Instance, () =>
        {
            Interlocked.Increment(ref localReads);
            return 7;
        });
        slots.Controller.Observe(1, 2, false, true);
        var evaluation = slots.EvaluateAsync(shutdown);
        try
        {
            foreach (long expected in new long[] { 0, 7, 7, 7, 123 })
            {
                var sample = await samples.Reader.ReadAsync(shutdown.Token);
                Assert.Equal(expected, sample.Backlog);
                Assert.True(double.IsFinite(sample.CpuRatio));
                Assert.True(double.IsFinite(sample.MemoryRatio));
                Assert.True(double.IsFinite(sample.GcPauseRatio));
                slots.Controller.Observe(1, 2, false, true);
            }
        }
        finally
        {
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        }

        Assert.Equal(5 + samples.Reader.Count, reads);
        Assert.Equal(3, localReads);
        Assert.Equal(new[] { "subscription", "local", "local", "local", "subscription" }, depths.Take(5).Select(x => x.Source));
        Assert.Equal(new long[] { 0, 7, 7, 7, 123 }, depths.Take(5).Select(x => x.Count));
        Assert.Equal(new[] { "cpu", "memory", "gc_pause" }, ratios.Take(3));
        Assert.Equal(reads * 3, ratios.Count);
    }

    private sealed class Handler : IPulsarConsumer<string>
    {
        public Task ConsumeAsync(PulsarConsumeContext<string> context) => context.AcknowledgeAsync();
    }
}
