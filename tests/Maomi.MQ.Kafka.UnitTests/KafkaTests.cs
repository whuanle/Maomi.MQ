using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Confluent.Kafka;
using Maomi.MQ.Kafka.Consumer;
using Maomi.MQ.Kafka.Diagnostics;
using Maomi.MQ.Kafka.Offsets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maomi.MQ.Kafka.UnitTests;

[Collection("Kafka diagnostics")]
public sealed class KafkaTests
{
    [Fact]
    public async Task AutoTuneUsesNewLimitsAndCommitsPastThrowingNotification()
    {
        using var broker = Broker(out var bootstrap);
        var sink = new TunedSink();
        var changes = new List<(int Count, long Bytes)>();
        await using var sp = new ServiceCollection()
            .AddSingleton(sink)
            .AddMaomiKafka("logs", options =>
            {
                options.Client.BootstrapServers = bootstrap;
                options.AddProducer<string, string>();
                options.SubscribeBatch<string, string, TunedSink>("stream", "tuned", s =>
                {
                    s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                    s.CommitMode = KafkaCommitMode.Manual;
                    s.CommitInterval = TimeSpan.FromMilliseconds(50);
                    s.BatchSize = 8;
                    s.BatchTimeout = TimeSpan.FromSeconds(1);
                    s.PrefetchBatchesPerPartition = 8;
                    s.AutoTune = new KafkaAutoTuneOptions
                    {
                        MinBatchSize = 2,
                        SampleInterval = TimeSpan.FromMilliseconds(100),
                        TargetHandlerDuration = TimeSpan.FromSeconds(1),
                        MinSamples = 1,
                        OnChanged = (count, bytes) =>
                        {
                            changes.Add((count, bytes));
                            throw new InvalidOperationException("Notification failed.");
                        },
                    };
                });
            }).BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        var messages = Enumerable.Range(0, 128).Select(i => new Message<string, string> { Key = "same", Value = i.ToString() }).ToArray();
        var reports = await producer.ProduceBatchAsync("stream", messages, cancellationToken: timeout.Token);
        using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = "tuned",
            EnableAutoCommit = false,
        }).Build();
        var worker = (BackgroundService)sp.GetRequiredService<IHostedService>();
        await worker.StartAsync(timeout.Token);
        try
        {
            while (probe.Committed(new[] { reports[0].TopicPartition }, TimeSpan.FromSeconds(5))[0].Offset.Value != messages.Length)
            {
                if (worker.ExecuteTask!.IsCompleted) await worker.ExecuteTask;
                await Task.Delay(50, timeout.Token);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, sink.Counts[0]);
        Assert.Contains(sink.Counts, size => size > 2);
        Assert.All(sink.Counts, size => Assert.InRange(size, 1, 8));
        Assert.Contains((4, 0L), changes);
        Assert.Equal(Enumerable.Range(0, messages.Length).Select(i => (long)i), sink.Offsets);
    }

    private sealed class TunedSink : IKafkaBatchConsumer<string, string>
    {
        public List<int> Counts { get; } = new();
        public List<long> Offsets { get; } = new();

        public async Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken cancellationToken)
        {
            Counts.Add(context.Records.Count);
            Offsets.AddRange(context.Records.Select(r => r.Offset.Value));
            await Task.Delay(15, cancellationToken);
            context.RequestCommit();
        }
    }

    [Fact]
    public async Task BrokersAreIsolatedAndHandlersSeeNativeRecords()
    {
        using var one = Broker(out var first);
        using var two = Broker(out var second);
        using var shared = new SemaphoreSlim(1, 1);
        var collector = new Collector(shared);
        var services = new ServiceCollection().AddSingleton(collector);
        void Register(string name, string bootstrap)
        {
            services.AddMaomiKafka(name, o =>
            {
                o.Client.BootstrapServers = bootstrap;
                o.AddProducer<string, string>();
                o.SubscribeBatch<string, string, Collector>("logs", "reader", s =>
                {
                    s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                    s.BatchSize = 3;
                    s.SharedHandlerSlots = shared;
                    s.BatchTimeout = TimeSpan.FromMilliseconds(500);
                    s.RetryDelay = TimeSpan.Zero;
                    s.RetryCount = 1;
                    s.CommitMode = KafkaCommitMode.Manual;
                });
            });
        }

        Register("a", first);
        Register("b", second);
        await using var sp = services.BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var consumers = sp.GetServices<IHostedService>().ToList();
        Assert.Equal(2, consumers.Count);

        foreach (var name in new[] { "a", "b" })
        {
            var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>(name);
            Assert.Same(producer, sp.GetRequiredKeyedService<IKafkaProducer<string, string>>(name));
            var reports = await producer.ProduceBatchAsync("logs", Enumerable.Range(0, 4)
                .Select(i => new Message<string, string>
                {
                    Key = "same",
                    Value = name + i,
                    Headers = new Headers { { "v", new byte[] { 5 } } },
                }).ToArray(), 2, timeout.Token);
            Assert.Equal(new long[] { 0, 1, 2, 3 }, reports.Select(r => r.Offset.Value));
        }

        try
        {
            await Task.WhenAll(consumers.Select(c => c.StartAsync(timeout.Token)));
            var tasks = consumers.Cast<BackgroundService>().Select(c => c.ExecuteTask!).Append(collector.Done.Task);
            await await Task.WhenAny(tasks).WaitAsync(timeout.Token);
            Assert.Equal(8, collector.Items.Count);
            Assert.Equal(4, collector.Successes);
            Assert.Equal(5, collector.Attempts);
        }
        finally
        {
            await Task.WhenAll(consumers.Select(c => c.StopAsync(CancellationToken.None)));
        }

        Assert.Equal(1, shared.CurrentCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task BlockedPartitionRespectsItsLimitAndDoesNotBlockOtherPartitions(int limit)
    {
        using var broker = Broker(out var bootstrap);
        var gate = new Gate(limit);
        await using var sp = new ServiceCollection()
            .AddSingleton(gate)
            .AddMaomiKafka("logs", options =>
            {
                options.Client.BootstrapServers = bootstrap;
                options.AddProducer<string, string>();
                options.Subscribe<string, string, Gate>("stream", "gate", s =>
                {
                    s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                    s.MaxInFlightBatchesPerPartition = limit;
                    s.MaxConcurrency = 4;
                    s.CommitInterval = TimeSpan.FromMilliseconds(50);
                    s.CommitMode = KafkaCommitMode.Manual;
                });
            }).BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        var blocked = new TopicPartition("stream", 0);
        var other = new TopicPartition("stream", 1);
        foreach (var partition in new[] { blocked, blocked, blocked, blocked, other })
        {
            await producer.ProduceAsync(partition, new Message<string, string> { Value = "record" }, timeout.Token);
        }

        using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = "gate",
            EnableAutoCommit = false,
        }).Build();
        var worker = (BackgroundService)sp.GetRequiredService<IHostedService>();
        await worker.StartAsync(timeout.Token);
        try
        {
            var ready = Task.WhenAll(gate.Full.Task, gate.Other.Task);
            await await Task.WhenAny(ready, worker.ExecuteTask!).WaitAsync(timeout.Token);
            while (probe.Committed(new[] { other }, TimeSpan.FromSeconds(5))[0].Offset.Value != 1)
            {
                await Task.Delay(50, timeout.Token);
            }

            Assert.Equal(limit, gate.Started);
            Assert.Equal(Offset.Unset, probe.Committed(new[] { blocked }, TimeSpan.FromSeconds(5))[0].Offset);
            gate.Release.TrySetResult();
            await await Task.WhenAny(gate.Done.Task, worker.ExecuteTask!).WaitAsync(timeout.Token);
            while (probe.Committed(new[] { blocked }, TimeSpan.FromSeconds(5))[0].Offset.Value != 4)
            {
                await Task.Delay(50, timeout.Token);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UnrequestedManualCommitFaultsTheWorker()
    {
        using var broker = Broker(out var bootstrap);
        await using var sp = new ServiceCollection().AddMaomiKafka("logs", options =>
        {
            options.Client.BootstrapServers = bootstrap;
            options.AddProducer<string, string>();
            options.Subscribe<string, string, MissingCommit>("stream", "manual", s =>
            {
                s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                s.CommitMode = KafkaCommitMode.Manual;
            });
        }).BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        await producer.ProduceAsync("stream", new Message<string, string> { Value = "test" }, timeout.Token);
        var worker = (BackgroundService)sp.GetRequiredService<IHostedService>();
        await worker.StartAsync(timeout.Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(timeout.Token));
        Assert.Contains("RequestCommit", error.Message);
    }

    [Fact]
    public async Task BatchWindowsPreserveReportsAndDrainPartialFailuresBeforeReturning()
    {
        using var broker = Broker(out var bootstrap);
        using var listener = new MeterListener();
        long sent = 0, failed = 0;
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Maomi.MQ.Kafka")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, amount, _, _) =>
        {
            if (instrument.Name == "maomi.mq.kafka.sent") Interlocked.Add(ref sent, amount);
            if (instrument.Name == "maomi.mq.kafka.failures") Interlocked.Add(ref failed, amount);
        });
        listener.Start();

        await using var sp = new ServiceCollection().AddMaomiKafka("logs", options =>
        {
            options.Client.BootstrapServers = bootstrap;
            options.AddProducer<string, string>(configureBuilder: builder => builder.SetValueSerializer(new AsyncSerializer()));
        }).BuildServiceProvider();
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        static Message<string, string> Create(string value) => new() { Key = "key", Value = value };
        var input = new[] { Create("slow"), Create("reject"), Create("first"), Create("never") };
        await Assert.ThrowsAsync<ProduceException<string, string>>(() =>
            producer.ProduceBatchAsync("test", input, 3, timeout.Token));
        Assert.Equal(2, sent);
        Assert.Equal(1, failed);

        var values = new[] { "slow", "b", "c", "d", "e", "f", "g" };
        var reports = await producer.ProduceBatchAsync("test", values.Select(Create).ToArray(), 3, timeout.Token);
        Assert.Equal(values, reports.Select(report => report.Message.Value));
        Assert.Equal(9, sent);
        Assert.Equal(1, failed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            producer.ProduceBatchAsync("test", input, 3, new CancellationToken(true)));
        Assert.Equal(9, sent);
        Assert.Equal(1, failed);
    }

    [Fact]
    public async Task BatchPreservesAmbientW3CAndAddsOneSpanPerRecordWhenTracingStarts()
    {
        using var broker = Broker(out var bootstrap);
        await using var sp = new ServiceCollection().AddMaomiKafka("logs", options =>
        {
            options.Client.BootstrapServers = bootstrap;
            options.AddProducer<string, string>();
        }).BuildServiceProvider();
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ambient = new Activity("ambient").SetIdFormat(ActivityIdFormat.W3C).Start();
        ambient.TraceStateString = "test=ok";
        var original = new Message<string, string> { Value = "record", Headers = new Headers { { "custom", new byte[] { 7 } } } };
        var input = new[] { original, original };
        var ambientReports = await producer.ProduceBatchAsync("test", input, 1, timeout.Token);
        Assert.All(ambientReports, result =>
        {
            Assert.Equal(ambient.Id, Encoding.ASCII.GetString(result.Message.Headers.GetLastBytes("traceparent")));
            Assert.Equal("test=ok", Encoding.ASCII.GetString(result.Message.Headers.GetLastBytes("tracestate")));
        });

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Maomi.MQ.Kafka",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        var traced = await producer.ProduceBatchAsync("test", input, 2, timeout.Token);
        var spans = traced.Select(r => Encoding.ASCII.GetString(r.Message.Headers.GetLastBytes("traceparent"))).ToArray();
        Assert.NotEqual(spans[0], spans[1]);
        Assert.All(spans, span => Assert.Contains(ambient.TraceId.ToString(), span));
        Assert.Same(ambient, Activity.Current);
        Assert.Single(original.Headers);
    }

    [Fact]
    public void CoordinatorRetriesAreBoundedAndDoNotHideAuthorizationOrGenerationErrors()
    {
        var retry = new KafkaCommitRetry();
        var transient = new KafkaException(ErrorCode.NotCoordinatorForGroup);
        foreach (var delay in new[] { 100, 200, 400, 800, 1600, 2000, 2000 })
        {
            var now = retry.NextAttempt;
            Assert.True(retry.TryDefer(transient, now));
            Assert.Equal(now + delay, retry.NextAttempt);
        }

        Assert.False(retry.TryDefer(transient, retry.NextAttempt));
        retry.Reset();
        Assert.Equal(0, retry.NextAttempt);
        Assert.False(retry.TryDefer(new KafkaException(ErrorCode.GroupAuthorizationFailed), 0));
        Assert.False(retry.TryDefer(new KafkaException(ErrorCode.IllegalGeneration), 0));
        Assert.False(retry.TryDefer(new KafkaException(new Error(ErrorCode.Local_Transport, "fatal", true)), 0));
        var partitions = new List<TopicPartitionOffsetError>
        {
            new("test", 0, 1, new Error(ErrorCode.NoError)),
            new("test", 1, 2, new Error(ErrorCode.GroupLoadInProgress)),
        };
        Assert.True(retry.TryDefer(new TopicPartitionOffsetException(partitions), 0));
        partitions.Add(new("test", 2, 3, new Error(ErrorCode.TopicAuthorizationFailed)));
        Assert.False(retry.TryDefer(new TopicPartitionOffsetException(partitions), 100));
    }

    [Fact]
    public void FinalProgressStopsBeforeFailureAndGraceWaitSurfacesOriginalException()
    {
        var progress = new PartitionProgress();
        var failure = new FormatException("bad record");
        progress.Enqueue(new("log", 0, 41), Task.CompletedTask);
        progress.Enqueue(new("log", 0, 42), Task.FromException(failure));
        progress.Enqueue(new("log", 0, 43), Task.CompletedTask);
        progress.AdvanceSuccessful();
        Assert.Equal(41, progress.Ready!.Offset.Value);
        Assert.Same(failure, Assert.Throws<FormatException>(() => progress.WaitForHead(1)));
        Assert.Equal(41, progress.Ready!.Offset.Value);
    }

    [Fact]
    public void CommitsFollowDeliveryOrderAcrossGapsAndPartitions()
    {
        var progress = new PartitionProgress();
        var other = new PartitionProgress();
        var blocked = new TaskCompletionSource();
        progress.Enqueue(new("log", 0, 41), Task.CompletedTask);
        progress.Enqueue(new("log", 0, 42), blocked.Task);
        progress.Enqueue(new("log", 0, 43), Task.CompletedTask);
        other.Enqueue(new("log", 1, 41), Task.CompletedTask);
        other.Enqueue(new("log", 1, 43), Task.CompletedTask);
        progress.Advance();
        other.Advance();
        Assert.Equal(41, progress.Ready!.Offset.Value);
        Assert.Equal(43, other.Ready!.Offset.Value);
        progress.MarkCommitted();
        progress.Advance();
        Assert.Null(progress.Ready);
        blocked.SetResult();
        progress.Advance();
        Assert.Equal(43, progress.Ready!.Offset.Value);
    }

    [Fact]
    public void FailureAndRevocationDoNotSkipUnprocessedWork()
    {
        var progress = new PartitionProgress();
        progress.Enqueue(new("log", 0, 41), Task.CompletedTask);
        progress.Enqueue(new("log", 0, 42), Task.FromException(new InvalidOperationException()));
        progress.Enqueue(new("log", 0, 43), Task.CompletedTask);
        Assert.Throws<InvalidOperationException>(progress.Advance);
        Assert.Equal(41, progress.Ready!.Offset.Value);

        var stale = new TaskCompletionSource();
        var revoked = new PartitionProgress();
        revoked.Enqueue(new("log", 0, 44), stale.Task);
        var reassigned = new PartitionProgress();
        stale.SetResult();
        reassigned.Advance();
        Assert.Null(reassigned.Ready);
    }

    [Fact]
    public void BatchSizeBytesAndTimeoutRespectOversizedAndUnicodeValues()
    {
        var settings = new KafkaSubscription<string, string>(new(), "id")
        {
            BatchSize = 3,
            MaxBatchBytes = 4,
            BatchTimeout = TimeSpan.FromMilliseconds(50),
        };
        var buffer = new KafkaBatchBuffer<string, string>(settings);
        var batches = new List<string>();
        void Flush() => batches.Add(string.Concat(buffer.Take().Select(r => r.Message.Value)));
        void Add(string text, long now) => buffer.Add(new() { Message = new() { Value = text } }, now);

        Add("日", 0);
        Add("志", 1);
        Assert.True(buffer.Due(1));
        Flush();
        Assert.Equal("日", Assert.Single(batches));
        Assert.False(buffer.Due(50));
        Assert.True(buffer.Due(51));
        Flush();
        Add("oversized", 100);
        Assert.True(buffer.Due(100));
        Flush();
        Add("1", 150);
        Add("2", 151);
        Add("3", 152);
        Assert.True(buffer.Due(152));
        Flush();
        Assert.Equal(new[] { "日", "志", "oversized", "123" }, batches);
    }

    [Fact]
    public void PrefetchBatchesKeepOrderWithoutIncreasingHandlerConcurrency()
    {
        var settings = new KafkaSubscription<string, string>(new(), "reader")
        {
            BatchSize = 2,
            PrefetchBatchesPerPartition = 4,
        };
        var buffer = new KafkaBatchBuffer<string, string>(settings);
        for (var i = 0; i < 8; i++)
        {
            Assert.False(buffer.ShouldPause(i, false));
            buffer.Add(new() { Offset = i, Message = new() { Value = "x" } }, i);
        }

        Assert.True(buffer.ShouldPause(8, false));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(new long[] { 2 * i, (2 * i) + 1 }, buffer.Take().Select(r => r.Offset.Value));
            Assert.Equal(i == 0, buffer.ShouldPause(8, true));
        }

        Assert.False(buffer.Due(1000));
        Assert.Equal(1, settings.MaxInFlightBatchesPerPartition);
        settings.PrefetchBatchesPerPartition = 0;
        Assert.Throws<ArgumentException>(() => settings.Validate("reader", true));
    }

    [Fact]
    public void GracePeriodDefaultsToBatchesAndCanBeDisabled()
    {
        var settings = new KafkaSubscription<string, string>(new(), "reader");
        settings.Validate("reader", true);
        Assert.Equal(TimeSpan.FromMilliseconds(4), settings.PauseGracePeriod);
        settings.Validate("reader", false);
        Assert.Equal(TimeSpan.Zero, settings.PauseGracePeriod);
        settings.PauseGracePeriod = TimeSpan.FromMilliseconds(2);
        settings.Validate("reader", false);
        Assert.Equal(TimeSpan.FromMilliseconds(2), settings.PauseGracePeriod);
        settings.BatchSize = 2;
        settings.PauseGracePeriod = TimeSpan.Zero;
        settings.Validate("reader", true);
        Assert.Equal(TimeSpan.Zero, settings.PauseGracePeriod);
        settings.PauseGracePeriod = TimeSpan.FromMilliseconds(-1);
        Assert.Throws<ArgumentException>(() => settings.Validate("reader", true));
    }

    [Fact]
    public void SettingsProtectTheCommitBoundaryAndDuplicateRegistrations()
    {
        var services = new ServiceCollection();
        services.AddMaomiKafka("first", o => o.Client.BootstrapServers = "unused:9092");
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiKafka("first", _ => { }));
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiKafka("second", o =>
        {
            o.Client.BootstrapServers = "unused:9092";
            o.SubscribeBatch<string, string, Collector>("logs", "reader", s => s.Config.EnableAutoCommit = true);
        }));
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiKafka("third", o =>
        {
            o.Client.BootstrapServers = "unused:9092";
            o.SubscribeBatch<string, string, Collector>("logs", "reader", s => s.CommitMode = KafkaCommitMode.Transactional);
        }));
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiKafka("fourth", o =>
        {
            o.Client.BootstrapServers = "unused:9092";
            o.AddProducer<string, string>();
            o.AddProducer<string, string>();
        }));
    }

    [Fact]
    public void TransactionalSubscriptionsRequireSerialReadCommittedProcessing()
    {
        var settings = new KafkaSubscription<string, string>(new(), "stream")
        {
            CommitMode = KafkaCommitMode.Transactional,
            MaxConcurrency = 1,
            MaxInFlightBatchesPerPartition = 2,
        };
        Assert.Throws<InvalidOperationException>(() => settings.Validate("stream", true));
        settings.MaxInFlightBatchesPerPartition = 1;
        settings.Config.IsolationLevel = IsolationLevel.ReadUncommitted;
        Assert.Throws<InvalidOperationException>(() => settings.Validate("stream", true));
        settings.Config.IsolationLevel = IsolationLevel.ReadCommitted;
        settings.Validate("stream", true);
        Assert.False(settings.Config.EnableAutoCommit);
        Assert.False(settings.Config.EnableAutoOffsetStore);
    }

    [Fact]
    public void TraceContextUsesHeadersAndPreservesUserMessages()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Maomi.MQ.Kafka",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var send = KafkaTelemetry.Source.StartActivity("send")!;
        var original = new Message<string, string> { Headers = new Headers { { "test", new byte[] { 1 } } } };
        var record = new ConsumeResult<string, string> { Message = KafkaTelemetry.Inject(original, send) };
        Assert.Single(original.Headers);
        Assert.Equal(2, record.Message.Headers.Count);
        using var single = KafkaTelemetry.StartProcessing(new[] { record });
        Assert.Equal(send.SpanId, single!.ParentSpanId);
        using var batch = KafkaTelemetry.StartProcessing(new[] { record, record });
        Assert.Equal(2, batch!.Links.Count());
    }

    private static IAdminClient Broker(out string bootstrap)
    {
        var config = new AdminClientConfig();
        config.Set("test.mock.num.brokers", "1");
        var admin = new AdminClientBuilder(config).Build();
        var broker = Assert.Single(admin.GetMetadata(TimeSpan.FromSeconds(5)).Brokers);
        bootstrap = $"{broker.Host}:{broker.Port}";
        return admin;
    }

    private sealed class AsyncSerializer : IAsyncSerializer<string>
    {
        public async Task<byte[]> SerializeAsync(string data, SerializationContext context)
        {
            if (data == "reject") throw new FormatException("invalid payload");
            if (data == "slow") await Task.Delay(25);
            return Encoding.UTF8.GetBytes(data);
        }
    }

    private sealed class MissingCommit : IKafkaConsumer<string, string>
    {
        public Task ConsumeAsync(KafkaConsumeContext<string, string> context, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class Gate(int limit) : IKafkaConsumer<string, string>
    {
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Other { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Started;

        public async Task ConsumeAsync(KafkaConsumeContext<string, string> context, CancellationToken token)
        {
            if (context.Record.Partition.Value == 0)
            {
                var count = Interlocked.Increment(ref Started);
                if (count == limit)
                {
                    Full.TrySetResult();
                }

                if (context.Record.Offset.Value == 0)
                {
                    await Release.Task.WaitAsync(token);
                }

                if (count == 4)
                {
                    Done.TrySetResult();
                }
            }
            else
            {
                Other.TrySetResult();
            }

            context.RequestCommit();
        }
    }

    private sealed class Collector(SemaphoreSlim shared) : IKafkaBatchConsumer<string, string>
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HashSet<string> Items { get; } = new();
        public int Attempts { get; private set; }
        public int Successes { get; private set; }

        public Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken token)
        {
            Assert.Equal(0, shared.CurrentCount);
            lock (Items)
            {
                if (++Attempts == 1)
                {
                    throw new InvalidOperationException("Exercise retry.");
                }

                Assert.Equal(context.Records[^1].Offset + 1, context.NextOffset.Offset);
                foreach (var record in context.Records)
                {
                    Assert.Equal("same", record.Message.Key);
                    Assert.Equal(new byte[] { 5 }, record.Message.Headers.GetLastBytes("v"));
                    Assert.True(Items.Add(record.Message.Value));
                }

                Successes++;
                context.RequestCommit();
                if (Items.Count == 8)
                {
                    Done.TrySetResult();
                }
            }

            return Task.CompletedTask;
        }
    }
}
