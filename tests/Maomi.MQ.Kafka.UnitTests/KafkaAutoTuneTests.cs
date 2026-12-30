using System.Diagnostics.Metrics;
using Confluent.Kafka;
using Maomi.MQ.Kafka.Consumer;
using Maomi.MQ.Kafka.Offsets;
using Maomi.MQ.Kafka.Tuning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maomi.MQ.Kafka.UnitTests;

[Collection("Kafka diagnostics")]
public sealed class KafkaAutoTuneTests
{
    [Fact]
    public void DefaultsRequireExplicitOptInAndRejectUnsupportedSubscriptions()
    {
        var options = new KafkaSubscription<string, string>(new(), "g");
        Assert.Null(options.AutoTune);
        var tune = options.AutoTune = new();
        Assert.Equal(64, tune.MinBatchSize);
        Assert.Equal(131072, tune.MinBatchBytes);
        Assert.Equal(TimeSpan.FromSeconds(5), tune.SampleInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(100), tune.TargetHandlerDuration);
        Assert.Equal(32, tune.MinSamples);
        Assert.False(tune.UseResourceFeedback);
        Assert.Null(tune.OnSample);
        Assert.Throws<InvalidOperationException>(() => options.Validate("g", false));
        Assert.Equal(500, options.BatchSize);
        options.CommitMode = KafkaCommitMode.Transactional;
        options.MaxConcurrency = 1;
        Assert.Throws<InvalidOperationException>(() => options.Validate("g", true));
        options.CommitMode = KafkaCommitMode.Manual;
        options.Validate("g", true);
        options.MaxBatchBytes = 16;
        Assert.Throws<ArgumentException>(() => options.Validate("g", true));
        tune.MinBatchBytes = 1;
        tune.MinBatchSize = 501;
        Assert.Throws<ArgumentException>(() => options.Validate("g", true));
        tune.MinBatchSize = 1;
        tune.MinSamples = 0;
        Assert.Throws<ArgumentException>(() => options.Validate("g", true));
        tune.MinSamples = 1;
        tune.SampleInterval = TimeSpan.FromMilliseconds(99);
        Assert.Throws<ArgumentException>(() => options.Validate("g", true));
        tune.SampleInterval = TimeSpan.FromMilliseconds(100);
        tune.TargetHandlerDuration = TimeSpan.Zero;
        Assert.Throws<ArgumentException>(() => options.Validate("g", true));
    }

    [Fact]
    public void BacklogIncludesPendingBatchesAndFollowsOnlyTheCurrentAssignment()
    {
        var a = new TopicPartition("orders", 0);
        var b = new TopicPartition("orders", 1);
        var owned = new List<TopicPartition> { a, b };
        var progress = new Dictionary<TopicPartition, PartitionProgress> { [a] = new(40), [b] = new(81) };
        var high = new Dictionary<TopicPartition, long> { [a] = 50, [b] = 84 };
        var probe = new KafkaBacklog(() => owned, p => new(Offset.Unset, high[p]), p => progress[p].NextUnprocessed);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        progress[a].Enqueue(new(a, 43), blocked.Task);
        progress[a].Enqueue(new(a, 48), Task.CompletedTask);
        progress[b].Enqueue(new(b, 84), Task.CompletedTask);
        Assert.Equal(13, probe.Read());
        progress[a].Advance();
        progress[b].Advance();
        Assert.Equal(10, probe.Read());
        progress[b].MarkCommitted();
        Assert.Equal(10, probe.Read());
        owned.Remove(a);
        blocked.SetResult();
        progress[a].Advance();
        Assert.Equal(0, probe.Read());
        owned.Add(a);
        progress[a] = new PartitionProgress(45);
        Assert.Equal(5, probe.Read());
        owned.Clear();
        Assert.Null(probe.Read());
    }

    [Fact]
    public void BacklogNeverReturnsPartialOrStaleTotals()
    {
        var a = new TopicPartition("orders", 0);
        var b = new TopicPartition("orders", 1);
        var high = new Dictionary<TopicPartition, long> { [a] = 93, [b] = 100 };
        long? next = 90;
        var probe = new KafkaBacklog(() => [a, b], p => new(Offset.Unset, high[p]), _ => next);
        Assert.Equal(13, probe.Read());
        high[b] = Offset.Unset.Value;
        Assert.Null(probe.Read());
        high[b] = 88;
        Assert.Null(probe.Read());
        high[b] = 100;
        next = null;
        Assert.Null(probe.Read());
        next = -1;
        Assert.Null(probe.Read());
        next = 0;
        high[b] = long.MaxValue;
        Assert.Null(probe.Read());
        high.Remove(b);
        Assert.Null(probe.Read());
        Assert.Null(new KafkaBacklog(() => throw new KafkaException(ErrorCode.Local_State), _ => new(0, 0), _ => 0).Read());
    }

    [Fact]
    public void OptionalFeedbackReadsOncePerWindowAndSurvivesCallbackFailures()
    {
        var recorded = new List<long>();
        var samples = new List<KafkaTuningSample>();
        var clock = new SampleClock();
        var options = new KafkaAutoTuneOptions
        {
            MinBatchSize = 4,
            MinSamples = 1,
            OnSample = sample =>
            {
                samples.Add(sample);
                throw new ApplicationException("This callback must not break polling.");
            },
        };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Name == "maomi.mq.kafka.tuning.backlog")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => recorded.Add(value));
        listener.Start();

        int reads = 0;
        long? Read() => ++reads == 1 ? 72 : null;
        var disabled = new KafkaBatchTuner(options, 4, 0, "logs", "events", NullLogger.Instance, clock);
        disabled.Observe(4, 4, false, true);
        clock.Advance(options.SampleInterval);
        disabled.Evaluate(Read);
        Assert.Equal(0, reads);
        Assert.Empty(samples);
        options.UseResourceFeedback = true;
        var enabled = new KafkaBatchTuner(options, 4, 0, "logs", "events", NullLogger.Instance, clock);
        enabled.Observe(4, 4, false, true);
        enabled.Observe(4, 6, false, true);
        enabled.Evaluate(Read);
        Assert.Equal(0, reads);
        clock.Advance(options.SampleInterval);
        enabled.Evaluate(Read);
        enabled.Evaluate(Read);
        Assert.Equal(1, reads);
        var first = Assert.Single(samples);
        Assert.Equal(72, first.Backlog);
        Assert.Equal(1.6, first.Throughput, 5);
        Assert.Equal(5, first.MeanDurationMs);
        Assert.False(string.IsNullOrEmpty(first.Reason));
        Assert.True(double.IsFinite(first.CpuRatio) && double.IsFinite(first.MemoryRatio) && double.IsFinite(first.GcPauseRatio));
        enabled.Reset();
        clock.Advance(options.SampleInterval);
        enabled.Evaluate(Read);
        Assert.Equal(2, reads);
        Assert.Equal(2, samples.Count);
        Assert.Null(samples[1].Backlog);
        Assert.Equal(new long[] { 72 }, recorded);
    }

    [Fact]
    public async Task ConsumerSamplesCachedHighWatermarksWhileAllAssignedPartitionsArePaused()
    {
        var config = new AdminClientConfig();
        config.Set("test.mock.num.brokers", "1");
        using var admin = new AdminClientBuilder(config).Build();
        var broker = Assert.Single(admin.GetMetadata(TimeSpan.FromSeconds(5)).Brokers);
        var bootstrap = $"{broker.Host}:{broker.Port}";
        var gate = new FeedbackGate();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var services = new ServiceCollection().AddSingleton(gate).AddMaomiKafka("logs", options =>
        {
            options.Client.BootstrapServers = bootstrap;
            options.AddProducer<string, string>();
            options.SubscribeBatch<string, string, FeedbackGate>("backlog", "feedback", s =>
            {
                s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                s.MaxConcurrency = 16;
                s.BatchSize = 2;
                s.PauseGracePeriod = TimeSpan.Zero;
                s.CommitInterval = TimeSpan.FromMilliseconds(50);
                s.AutoTune = new KafkaAutoTuneOptions
                {
                    MinBatchSize = 2,
                    SampleInterval = TimeSpan.FromMilliseconds(100),
                    UseResourceFeedback = true,
                    OnSample = sample =>
                    {
                        if (Volatile.Read(ref gate.Started) == count && sample.Backlog == 4 * count)
                            paused.TrySetResult();
                        if (gate.Release.Task.IsCompleted && sample.Backlog == 0)
                            caughtUp.TrySetResult();
                    },
                };
            });
        }).BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var producer = services.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        var partitions = admin.GetMetadata("backlog", TimeSpan.FromSeconds(5)).Topics.Single(t => t.Topic == "backlog").Partitions;
        count = partitions.Count;
        Assert.InRange(count, 1, 16);
        foreach (var partition in partitions)
        {
            var target = new TopicPartition("backlog", partition.PartitionId);
            for (var i = 0; i < 4; i++)
                await producer.ProduceAsync(target, new Message<string, string> { Value = "record" }, timeout.Token);
        }

        var worker = (BackgroundService)services.GetRequiredService<IHostedService>();
        await worker.StartAsync(timeout.Token);
        try
        {
            await await Task.WhenAny(paused.Task, worker.ExecuteTask!).WaitAsync(timeout.Token);
            Assert.True(paused.Task.IsCompletedSuccessfully);
            gate.Release.TrySetResult();
            await await Task.WhenAny(caughtUp.Task, worker.ExecuteTask!).WaitAsync(timeout.Token);
            Assert.True(caughtUp.Task.IsCompletedSuccessfully);
            Assert.Equal(2 * count, gate.Started);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FeedbackGate : IKafkaBatchConsumer<string, string>
    {
        public int Started;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken token)
        {
            Interlocked.Increment(ref Started);
            await Release.Task.WaitAsync(token);
        }
    }

    [Fact]
    public void LevelsClampIndependentlyAndNeverOverflow()
    {
        var settings = new KafkaAutoTuneOptions { MinBatchSize = 3, MinBatchBytes = 5 };
        Assert.Equal(new[] { (3, 5L), (6, 10L), (7, 20L), (7, 25L) }, KafkaBatchTuner.Levels(settings, 7, 25));
        Assert.Equal(new[] { (3, 0L), (6, 0L), (7, 0L) }, KafkaBatchTuner.Levels(settings, 7, 0));
        var levels = KafkaBatchTuner.Levels(settings, int.MaxValue, long.MaxValue);
        Assert.Equal((int.MaxValue, long.MaxValue), levels[^1]);
        Assert.All(levels, level => Assert.True(level.Count > 0 && level.Bytes > 0));
    }

    [Fact]
    public void NewLimitsApplyOnlyToTheNextBatchAndCallbackFailuresAreIsolated()
    {
        var limits = new List<(int, long)>();
        var recordedSizes = new List<int>();
        var recordedBytes = new List<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Name is "maomi.mq.kafka.batch.limit.records" or "maomi.mq.kafka.batch.limit.bytes")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => recordedSizes.Add(value));
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => recordedBytes.Add(value));
        listener.Start();

        var clock = new SampleClock();
        var tune = new KafkaAutoTuneOptions
        {
            MinBatchSize = 2,
            MinBatchBytes = 4,
            MinSamples = 2,
            OnChanged = (count, bytes) =>
            {
                limits.Add((count, bytes));
                throw new ApplicationException("A notification must not fail the poll loop.");
            },
        };
        var settings = new KafkaSubscription<string, string>(new(), "g")
        {
            AutoTune = tune,
            BatchSize = 8,
            MaxBatchBytes = 16,
            PrefetchBatchesPerPartition = 4,
        };
        var tuner = new KafkaBatchTuner(tune, settings.BatchSize, settings.MaxBatchBytes, "logs", "events", NullLogger.Instance, clock);
        var buffer = new KafkaBatchBuffer<string, string>(settings, tuner);
        void Add(string value) => buffer.Add(new() { Message = new() { Value = value } }, 0);
        Add("aa");
        tuner.Observe(2, 4, false, true);
        tuner.Observe(2, 5, false, true);
        clock.Advance(tune.SampleInterval);
        tuner.Evaluate();
        Assert.Equal((4, 8L), tuner.Current);
        Add("bb");
        Assert.True(buffer.Saturated);
        Add("ccc");
        Add("ddd");
        Assert.Equal(2, buffer.Take().Count);
        Assert.False(buffer.Due(0));

        tuner.Observe(4, 500, false, true);
        tuner.Observe(4, 500, false, true);
        clock.Advance(tune.SampleInterval);
        tuner.Evaluate();
        Assert.Equal((2, 4L), tuner.Current);
        Assert.False(buffer.Due(0));
        Add("ee");
        Assert.Equal(3, buffer.Take().Count);
        Add("abc");
        Add("xyz");
        Assert.True(buffer.Saturated);
        Assert.Equal("abc", Assert.Single(buffer.Take()).Message.Value);
        Assert.False(buffer.Saturated);
        Assert.True(buffer.Due(100));
        Assert.Equal("xyz", Assert.Single(buffer.Take()).Message.Value);
        Assert.Equal(new[] { (4, 8L), (2, 4L) }, limits);
        Assert.Equal(new[] { 4, 2 }, recordedSizes);
        Assert.Equal(new[] { 8L, 4L }, recordedBytes);
        Assert.Equal(8, settings.BatchSize);
        Assert.Equal(16, settings.MaxBatchBytes);
        Assert.Equal(2, tune.MinBatchSize);
    }

    [Fact]
    public void CountOnlyTuningIgnoresByteFloorAndResetsOldAssignmentSamples()
    {
        var clock = new SampleClock();
        var tune = new KafkaAutoTuneOptions { MinBatchSize = 2, MinSamples = 16 };
        var tuner = new KafkaBatchTuner(tune, 8, 0, "logs", "events", NullLogger.Instance, clock);
        Parallel.For(0, 32, _ => tuner.Observe(2, 4, false, true));
        tuner.Reset();
        clock.Advance(tune.SampleInterval);
        tuner.Evaluate();
        Assert.Equal((2, 0L), tuner.Current);
        Parallel.For(0, 32, _ => tuner.Observe(2, 4, false, true));
        clock.Advance(tune.SampleInterval);
        tuner.Evaluate();
        Assert.Equal((4, 0L), tuner.Current);
        tuner.Reset();
        Assert.Equal((4, 0L), tuner.Current);
        Parallel.For(0, 32, i => tuner.Observe(4, 4, i == 0, true));
        clock.Advance(tune.SampleInterval);
        tuner.Evaluate();
        Assert.Equal((2, 0L), tuner.Current);
    }

    private sealed class SampleClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan interval) => _ticks += interval.Ticks;
    }
}
