using System.Collections.Concurrent;
using System.Diagnostics;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maomi.MQ.Kafka.IntegrationTests;

public sealed class KafkaBrokerTests
{
    [KafkaFact]
    public async Task RoundTrip_RebalanceAndRedeliverUncommittedRecord()
    {
        await WithTopicAsync(async (topic, client, admin) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            var token = timeout.Token;
            var seen = new ConcurrentDictionary<string, string>();
            var spans = new ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Maomi.MQ.Kafka",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = spans.Enqueue,
            };
            ActivitySource.AddActivityListener(listener);
            var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var partitions = Enumerable.Range(0, 3).Select(i => new TopicPartition(topic, i)).ToArray();
            var group = topic + "-group";
            using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig(client.ToDictionary())
            {
                GroupId = group,
                EnableAutoCommit = false,
            }).Build();

            ServiceProvider Member(string id) => new ServiceCollection()
                .AddSingleton(new Handler(id, seen, interrupted))
                .AddMaomiKafka("logs", options =>
                {
                    Copy(client, options.Client);
                    options.AddProducer<string, string>(p => p.EnableIdempotence = true);
                    options.SubscribeBatch<string, string, Handler>(topic, group, o =>
                    {
                        o.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                        o.Config.AllowAutoCreateTopics = false;
                        o.BatchSize = 3;
                        o.PrefetchBatchesPerPartition = 4;
                        o.BatchTimeout = TimeSpan.FromMilliseconds(80);
                        o.CommitInterval = TimeSpan.FromMilliseconds(75);
                    });
                }).BuildServiceProvider();

            await using var first = Member("A");
            await using var second = Member("B");
            var a = first.GetRequiredService<IHostedService>();
            var b = second.GetRequiredService<IHostedService>();
            var producer = first.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");

            async Task SendAsync(string round, int count)
            {
                foreach (var partition in partitions)
                {
                    for (int i = 0; i < count; i++)
                    {
                        var receipt = await producer.ProduceAsync(partition, new Message<string, string>
                        {
                            Key = partition.Partition.Value.ToString(),
                            Value = $"{round}/{partition.Partition.Value}/{i}",
                            Headers = new Headers { { "format", new byte[] { 1 } } },
                        }, token);
                        Assert.Equal(partition, receipt.TopicPartition);
                    }
                }
            }

            async Task WaitForOffsetAsync(int offset)
            {
                while (!ReadCommitted(probe, partitions, token).All(x => x.Offset.Value == offset))
                {
                    await Task.Delay(100, token);
                }
            }

            // Seed a complete batch and a partial one per partition before assignment.
            await SendAsync("initial", 4);
            await a.StartAsync(token);
            try
            {
                await WaitForOffsetAsync(4);
                Assert.Equal(12, seen.Count);
                Assert.All(seen.Values, id => Assert.Equal("A", id));
                var sent = spans.Where(s => s.Kind == ActivityKind.Producer).Select(s => s.SpanId).ToHashSet();
                var processed = spans.Where(s => s.Kind == ActivityKind.Consumer).ToArray();
                Assert.Equal(12, sent.Count);
                Assert.Contains(processed, s => s.Links.Any());
                var parents = processed.SelectMany(s => s.Links.Any()
                    ? s.Links.Select(link => link.Context.SpanId)
                    : new[] { s.ParentSpanId });
                Assert.True(sent.SetEquals(parents));
                await b.StartAsync(token);
                try
                {
                    // Start B and keep the test rate low until it receives an assignment.
                    var round = 0;
                    do
                    {
                        await Task.Delay(800, token);
                        await SendAsync("join" + ++round, 1);
                        await WaitForOffsetAsync(4 + round);
                    }
                    while (!seen.Values.Contains("B"));

                    Assert.Equal(2, seen.Where(x => x.Key.StartsWith("join" + round + "/")).Select(x => x.Value).Distinct().Count());
                }
                finally
                {
                    await b.StopAsync(CancellationToken.None);
                }

                await SendAsync("leave", 1);
                while (seen.Count(x => x.Key.StartsWith("leave/") && x.Value == "A") != 3)
                {
                    await Task.Delay(100, token);
                }

                await SendAsync("replay", 1);
                await interrupted.Task.WaitAsync(token);
            }
            finally
            {
                await a.StopAsync(CancellationToken.None);
            }

            await using var restarted = Member("restarted");
            var resumed = restarted.GetRequiredService<IHostedService>();
            await resumed.StartAsync(token);
            try
            {
                while (seen.Count(x => x.Key.StartsWith("replay/") && x.Value == "restarted") != 3)
                {
                    await Task.Delay(100, token);
                }
            }
            finally
            {
                await resumed.StopAsync(CancellationToken.None);
            }
        }, deleteGroup: true);
    }

    [KafkaFact]
    public async Task CooperativeSticky_RevokesOnlyTransferredWorkAndPreservesPausedPartitions()
    {
        await WithTopicAsync(async (topic, client, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            var token = timeout.Token;
            var group = topic + "-group";
            var partitions = Enumerable.Range(0, 3).Select(i => new TopicPartition(topic, i)).ToArray();
            var gates = new CooperativeGates();

            ServiceProvider Member(string id) => new ServiceCollection()
                .AddSingleton(new CooperativeHandler(id, gates))
                .AddMaomiKafka("cooperative", options =>
                {
                    Copy(client, options.Client);
                    options.Subscribe<string, string, CooperativeHandler>(topic, group, s =>
                    {
                        s.Config.GroupProtocol = GroupProtocol.Classic;
                        s.Config.PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky;
                        s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                        s.Config.AllowAutoCreateTopics = false;
                        s.MaxConcurrency = 3;
                        s.PrefetchBatchesPerPartition = 1;
                        s.CommitInterval = TimeSpan.FromMilliseconds(50);
                    });
                }).BuildServiceProvider();

            using var producer = new ProducerBuilder<string, string>(client).Build();
            using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig(client.ToDictionary())
            {
                GroupId = group,
                EnableAutoCommit = false,
            }).Build();
            await using var first = Member("A");
            await using var second = Member("B");
            var a = (BackgroundService)first.GetRequiredService<IHostedService>();
            var b = (BackgroundService)second.GetRequiredService<IHostedService>();
            async Task WaitForAsync(Func<bool> done)
            {
                while (!done())
                {
                    foreach (var service in new[] { a, b })
                    {
                        if (service.ExecuteTask is { IsFaulted: true } failure)
                        {
                            await failure;
                        }
                    }

                    await Task.Delay(100, token);
                }
            }

            Task SeedAsync(int round) => Task.WhenAll(partitions.Select(p =>
                producer.ProduceAsync(p, new Message<string, string> { Value = round.ToString() }, token)));
            List<TopicPartitionOffset> ReadOffsets() => ReadCommitted(probe, partitions, token);
            await SeedAsync(0);
            await SeedAsync(1);
            await a.StartAsync(token);
            try
            {
                await WaitForAsync(() => gates.Blocked.Count == 3);
                await b.StartAsync(token);
                try
                {
                    // The two retained partitions must stay blocked on A. B must replay both records of the revoked one.
                    await WaitForAsync(() => !gates.Cancelled.IsEmpty && ReadOffsets().Any(o => o.Offset.Value == 2));
                    var moved = Assert.Single(gates.Cancelled);
                    foreach (var offset in ReadOffsets())
                    {
                        Assert.Equal(offset.TopicPartition == moved ? new Offset(2) : Offset.Unset, offset.Offset);
                    }

                    Assert.Equal("B", gates.Completed[(moved, 0)]);
                    Assert.Equal("B", gates.Completed[(moved, 1)]);
                    gates.Release.TrySetResult();
                    await WaitForAsync(() => ReadOffsets().All(o => o.Offset.Value == 2));
                    foreach (var retained in partitions.Where(p => p != moved))
                    {
                        Assert.Equal("A", gates.Completed[(retained, 0)]);
                        Assert.Equal("A", gates.Completed[(retained, 1)]);
                    }
                }
                finally
                {
                    await b.StopAsync(CancellationToken.None);
                }

                await SeedAsync(2);
                await WaitForAsync(() => ReadOffsets().All(o => o.Offset.Value == 3));
                Assert.All(partitions, p => Assert.Equal("A", gates.Completed[(p, 2)]));
                Assert.Single(gates.Cancelled);
            }
            finally
            {
                await a.StopAsync(CancellationToken.None);
            }
        }, deleteGroup: true);
    }

    private sealed class CooperativeGates
    {
        public ConcurrentBag<TopicPartition> Blocked { get; } = new();
        public ConcurrentBag<TopicPartition> Cancelled { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<(TopicPartition, long), string> Completed { get; } = new();
    }

    private sealed class CooperativeHandler(string member, CooperativeGates gates) : IKafkaConsumer<string, string>
    {
        public async Task ConsumeAsync(KafkaConsumeContext<string, string> context, CancellationToken token)
        {
            var record = context.Record;
            if (member == "A" && record.Offset.Value == 0)
            {
                gates.Blocked.Add(record.TopicPartition);
                try
                {
                    await gates.Release.Task.WaitAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    gates.Cancelled.Add(record.TopicPartition);
                    throw;
                }
            }

            Assert.True(gates.Completed.TryAdd((record.TopicPartition, record.Offset.Value), member));
        }
    }

    [KafkaFact]
    public async Task Transactions_ReadCommittedSkipsAbortedRecords()
    {
        await WithTopicAsync(async (topic, client, _) =>
        {
            await using var services = new ServiceCollection().AddMaomiKafka("tx", o =>
            {
                Copy(client, o.Client);
                o.AddProducer<string, string>(p =>
                {
                    p.EnableIdempotence = true;
                    p.TransactionalId = topic + "-transaction";
                    p.TransactionTimeoutMs = 20000;
                });
            }).BuildServiceProvider();

            var producer = services.GetRequiredKeyedService<IKafkaProducer<string, string>>("tx");
            var partition = new TopicPartition(topic, 0);
            producer.Native.InitTransactions(TimeSpan.FromSeconds(20));
            producer.Native.BeginTransaction();
            await producer.ProduceAsync(partition, new Message<string, string> { Key = "key", Value = "discard" });
            producer.Native.AbortTransaction();
            producer.Native.BeginTransaction();
            await producer.ProduceAsync(partition, new Message<string, string> { Key = "key", Value = "deliver" });
            producer.Native.CommitTransaction();

            using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig(client.ToDictionary())
            {
                GroupId = topic + "-probe",
                EnableAutoCommit = false,
                IsolationLevel = IsolationLevel.ReadCommitted,
            }).Build();
            consumer.Assign(new TopicPartitionOffset(partition, Offset.Beginning));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Assert.Equal("deliver", consumer.Consume(timeout.Token).Message.Value);
            consumer.Close();
        });
    }

    [KafkaFact]
    public async Task TransactionalConsumer_FencesStaleOffsetsAndCommitsOutput()
    {
        await WithTopicAsync((source, client, _) => WithTopicAsync(async (destination, _, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            var ct = timeout.Token;
            var group = source + "-group";
            var input = new TopicPartition(source, 0);
            var output = new TopicPartition(destination, 0);
            var gates = new TransactionGates();

            ServiceProvider Member(string member) => new ServiceCollection()
                .AddSingleton(sp => new Forwarder(
                    sp.GetRequiredKeyedService<IKafkaProducer<string, string>>("tx"), output, gates))
                .AddMaomiKafka("tx", options =>
                {
                    Copy(client, options.Client);
                    options.AddProducer<string, string>(p =>
                    {
                        p.TransactionalId = source + "-tx-" + member;
                        p.TransactionTimeoutMs = 30000;
                    });
                    options.SubscribeBatch<string, string, Forwarder>(source, group, s =>
                    {
                        // Force eager revocation even if the first member retains partition zero.
                        s.Config.GroupProtocol = GroupProtocol.Classic;
                        s.Config.PartitionAssignmentStrategy = PartitionAssignmentStrategy.Range;
                        s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                        s.Config.AllowAutoCreateTopics = false;
                        s.CommitMode = KafkaCommitMode.Transactional;
                        s.MaxConcurrency = 1;
                        s.BatchSize = 2;
                        s.BatchTimeout = TimeSpan.FromSeconds(2);
                    });
                }).BuildServiceProvider();

            using var seed = new ProducerBuilder<string, string>(client).Build();
            foreach (var value in new[] { "first", "last" })
            {
                await seed.ProduceAsync(input, new Message<string, string> { Value = value }, ct);
            }

            using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig(client.ToDictionary())
            {
                GroupId = group,
                EnableAutoCommit = false,
            }).Build();
            Offset ReadOffset() => ReadCommitted(probe, new[] { input }, ct).Single().Offset;
            await using var first = Member("a");
            await using var second = Member("b");
            var a = (BackgroundService)first.GetRequiredService<IHostedService>();
            var b = (BackgroundService)second.GetRequiredService<IHostedService>();
            var producer = first.GetRequiredKeyedService<IKafkaProducer<string, string>>("tx");
            producer.Native.InitTransactions(TimeSpan.FromSeconds(20));
            second.GetRequiredKeyedService<IKafkaProducer<string, string>>("tx").Native.InitTransactions(TimeSpan.FromSeconds(20));

            async Task WaitForAsync(Task signal)
            {
                var workers = new[] { a.ExecuteTask, b.ExecuteTask }.OfType<Task>();
                var task = await Task.WhenAny(workers.Append(signal)).WaitAsync(ct);
                await task;
                Assert.Same(signal, task);
            }

            await a.StartAsync(ct);
            try
            {
                await WaitForAsync(gates.Aborted.Task);
                var stale = await gates.Aborted.Task;
                Assert.Equal(Offset.Unset, ReadOffset());
                await b.StartAsync(ct);
                await WaitForAsync(Task.WhenAll(gates.Cancelled.Task, gates.Reassigned.Task));

                // Both handlers are quiescent. Simulate a late transaction with the old generation.
                producer.Native.BeginTransaction();
                try
                {
                    await producer.ProduceAsync(output, new Message<string, string> { Value = "stale" }, ct);
                    var error = Assert.ThrowsAny<KafkaException>(() => producer.Native.SendOffsetsToTransaction(
                        new[] { stale.NextOffset }, stale.GroupMetadata!, TimeSpan.FromSeconds(10)));
                    Assert.Contains(error.Error.Code, new[]
                    {
                        ErrorCode.IllegalGeneration, ErrorCode.UnknownMemberId, ErrorCode.RebalanceInProgress,
                        ErrorCode.FencedInstanceId, ErrorCode.FencedMemberEpoch, ErrorCode.StaleMemberEpoch,
                    });
                }
                finally
                {
                    producer.Native.AbortTransaction();
                }

                Assert.Equal(Offset.Unset, ReadOffset());
                gates.AllowCommit.TrySetResult();
                await WaitForAsync(gates.Committed.Task);
                while (ReadOffset().Value != 2)
                {
                    await Task.Delay(100, ct);
                }

                string[] ReadOutput(IsolationLevel isolation, int count)
                {
                    using var reader = new ConsumerBuilder<string, string>(new ConsumerConfig(client.ToDictionary())
                    {
                        GroupId = source + "-read",
                        EnableAutoCommit = false,
                        IsolationLevel = isolation,
                    }).Build();
                    reader.Assign(new TopicPartitionOffset(output, Offset.Beginning));
                    var values = Enumerable.Range(0, count).Select(_ => reader.Consume(ct).Message.Value).ToArray();
                    reader.Close();
                    return values;
                }

                Assert.Equal(new[] { "aborted", "stale", "committed" }, ReadOutput(IsolationLevel.ReadUncommitted, 3));
                Assert.Equal(new[] { "committed" }, ReadOutput(IsolationLevel.ReadCommitted, 1));
            }
            finally
            {
                await Task.WhenAll(a.StopAsync(CancellationToken.None), b.StopAsync(CancellationToken.None));
            }
        }), deleteGroup: true);
    }

    private sealed class TransactionGates
    {
        public TaskCompletionSource<KafkaBatchContext<string, string>> Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reassigned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Forwarder(
        IKafkaProducer<string, string> producer, TopicPartition output, TransactionGates gates)
        : IKafkaBatchConsumer<string, string>
    {
        public async Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken token)
        {
            Assert.NotNull(context.GroupMetadata);
            Assert.Equal(new long[] { 0, 1 }, context.Records.Select(record => record.Offset.Value));
            Assert.Equal(2, context.NextOffset.Offset.Value);
            var replay = gates.Aborted.Task.IsCompleted;
            if (replay)
            {
                gates.Reassigned.TrySetResult();
                await gates.AllowCommit.Task.WaitAsync(token);
            }

            var native = producer.Native;
            native.BeginTransaction();
            try
            {
                var message = new Message<string, string> { Value = replay ? "committed" : "aborted" };
                await producer.ProduceAsync(output, message, token);
                token.ThrowIfCancellationRequested();
                native.SendOffsetsToTransaction(new[] { context.NextOffset }, context.GroupMetadata, TimeSpan.FromSeconds(10));
            }
            catch
            {
                native.AbortTransaction();
                throw;
            }

            if (replay)
            {
                native.CommitTransaction();
                gates.Committed.TrySetResult();
                return;
            }

            native.AbortTransaction();
            gates.Aborted.TrySetResult(context);
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                gates.Cancelled.TrySetResult();
                throw;
            }
        }
    }

    private static List<TopicPartitionOffset> ReadCommitted(
        IConsumer<Ignore, Ignore> probe, TopicPartition[] partitions, CancellationToken token)
    {
        static bool WaitingForCoordinator(ErrorCode code) => code is ErrorCode.NotCoordinatorForGroup
            or ErrorCode.GroupCoordinatorNotAvailable or ErrorCode.GroupLoadInProgress or ErrorCode.Local_WaitCoord;
        static bool Transient(KafkaException error) => !error.Error.IsFatal &&
            (error is TopicPartitionOffsetException partial && partial.Results.Count != 0
                ? partial.Results.All(r => !r.Error.IsError || WaitingForCoordinator(r.Error.Code))
                : WaitingForCoordinator(error.Error.Code));

        // The offsets topic can still be electing its leaders on a newly initialized cluster.
        for (int retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return probe.Committed(partitions, TimeSpan.FromSeconds(5));
            }
            catch (KafkaException ex) when (retry < 7 && Transient(ex))
            {
                token.WaitHandle.WaitOne(Math.Min(100 << retry, 2000));
            }
        }
    }

    private static async Task WithTopicAsync(Func<string, ClientConfig, IAdminClient, Task> test, bool deleteGroup = false)
    {
        var client = new ClientConfig { BootstrapServers = Environment.GetEnvironmentVariable("MAOMI_KAFKA_BOOTSTRAP_SERVERS") };
        if (Environment.GetEnvironmentVariable("MAOMI_KAFKA_USERNAME") is { Length: > 0 } username)
        {
            client.SecurityProtocol = SecurityProtocol.SaslPlaintext;
            client.SaslMechanism = SaslMechanism.ScramSha512;
            client.SaslUsername = username;
            client.SaslPassword = Environment.GetEnvironmentVariable("MAOMI_KAFKA_PASSWORD");
        }

        var topic = "maomi-mq-it-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(client).Build();
        await admin.CreateTopicsAsync(new[]
        {
            new TopicSpecification
            {
                Name = topic,
                NumPartitions = 3,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["retention.ms"] = "600000" },
            },
        });
        try
        {
            await test(topic, client, admin);
        }
        finally
        {
            try
            {
                if (deleteGroup)
                {
                    try
                    {
                        await admin.DeleteGroupsAsync(new[] { topic + "-group" });
                    }
                    catch (DeleteGroupsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.GroupIdNotFound))
                    {
                        // Setup failed before the first member could create the group.
                    }
                }
            }
            finally
            {
                await admin.DeleteTopicsAsync(new[] { topic });
            }
        }
    }

    private static void Copy(ClientConfig source, ClientConfig target)
    {
        foreach (var pair in source)
        {
            target.Set(pair.Key, pair.Value);
        }
    }

    private sealed class Handler(string id, ConcurrentDictionary<string, string> seen, TaskCompletionSource interrupted)
        : IKafkaBatchConsumer<string, string>
    {
        public async Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken token)
        {
            Assert.InRange(context.Records.Count, 1, 3);
            foreach (var record in context.Records)
            {
                Assert.Equal(context.Record.TopicPartition, record.TopicPartition);
                Assert.Equal(record.Partition.Value.ToString(), record.Message.Key);
                Assert.Equal(new byte[] { 1 }, record.Message.Headers.GetLastBytes("format"));
                if (record.Message.Value.StartsWith("replay/") && id == "A")
                {
                    interrupted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                seen[record.Message.Value] = id;
            }
        }
    }

    private sealed class KafkaFactAttribute : FactAttribute
    {
        public KafkaFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAOMI_KAFKA_BOOTSTRAP_SERVERS")))
            {
                Skip = "Set MAOMI_KAFKA_BOOTSTRAP_SERVERS to run opt-in broker tests.";
            }
        }
    }
}
