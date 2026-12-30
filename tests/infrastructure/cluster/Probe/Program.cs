using System.Diagnostics;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var cancellation = timeout.Token;
switch (args.Single())
{
    case "kafka":
        await KafkaProbe.Run(cancellation);
        break;
    case "pulsar":
        await PulsarProbe.Run(cancellation);
        break;
    default:
        throw new ArgumentException("Expected a test cluster name.");
}

internal static class Fault
{
    public static async Task Signal(string action, string node, CancellationToken ct)
    {
        Console.WriteLine($"{action} {node}");
        await File.WriteAllTextAsync($"/tmp/{action}.tmp", node, ct);
        File.Move($"/tmp/{action}.tmp", $"/tmp/{action}");
        await Until(() => File.Exists($"/tmp/{action}.done"), ct);
    }

    public static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(150, ct);
    }
}

internal static class KafkaProbe
{
    private const string Servers = "k1:9092,k2:9092,k3:9092";
    private const int Batch = 256;

    public static async Task Run(CancellationToken ct)
    {
        var topic = $"maomi-failover-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Servers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification
        {
            Name = topic,
            ReplicationFactor = 3,
            NumPartitions = 1,
            Configs = new Dictionary<string, string> { ["min.insync.replicas"] = "2" },
        }]);

        try
        {
            PartitionMetadata Metadata() => admin.GetMetadata(topic, TimeSpan.FromSeconds(8)).Topics.Single().Partitions.Single();
            await Fault.Until(() => Metadata().InSyncReplicas.Length == 3, ct);
            var leader = Metadata().Leader;
            if (leader is < 1 or > 3) throw new InvalidDataException("Unexpected leader ID.");
            var node = $"k{leader}";
            var sink = new Sink();
            await using var provider = new ServiceCollection().AddSingleton(sink)
                .AddMaomiKafka("lab", o =>
                {
                    o.Client.BootstrapServers = Servers;
                    o.AddProducer<int, int>(p =>
                    {
                        p.EnableIdempotence = true;
                        p.Acks = Acks.All;
                        p.MessageTimeoutMs = 60000;
                    });
                    o.SubscribeBatch<int, int, Sink>(topic, topic, s =>
                    {
                        s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                        s.Config.AllowAutoCreateTopics = false;
                        s.BatchSize = 64;
                        s.CommitInterval = TimeSpan.FromMilliseconds(100);
                        s.PrefetchBatchesPerPartition = 4;
                    });
                }).BuildServiceProvider();
            using var reader = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
            {
                BootstrapServers = Servers,
                GroupId = topic,
                EnableAutoCommit = false,
            }).Build();
            var worker = (BackgroundService)provider.GetRequiredService<IHostedService>();
            var producer = provider.GetRequiredKeyedService<IKafkaProducer<int, int>>("lab");
            await worker.StartAsync(ct);

            async Task Deliver(int start)
            {
                var watch = Stopwatch.StartNew();
                var messages = Enumerable.Range(start, Batch).Select(i => new Message<int, int> { Key = i, Value = i }).ToArray();
                var reports = await producer.ProduceBatchAsync(topic, messages, cancellationToken: ct);
                if (reports.Length != Batch || reports.Where((r, i) => r.Status != PersistenceStatus.Persisted ||
                    r.Offset.Value != start + i).Any()) throw new InvalidDataException("Unexpected delivery sequence.");

                await Fault.Until(() =>
                {
                    if (worker.ExecuteTask!.IsCompleted) throw new InvalidOperationException("Worker stopped", worker.ExecuteTask.Exception);
                    if (sink.Count < start + Batch) return false;
                    try
                    {
                        return reader.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.Value == start + Batch;
                    }
                    catch (KafkaException e) when (e.Error.Code is ErrorCode.NotCoordinatorForGroup or ErrorCode.GroupCoordinatorNotAvailable
                        or ErrorCode.GroupLoadInProgress or ErrorCode.Local_TimedOut)
                    {
                        return false;
                    }
                }, ct);
                Console.WriteLine($"offset={sink.Count} elapsed_ms={watch.ElapsedMilliseconds} duplicate_deliveries={sink.Replays}");
            }

            try
            {
                await Deliver(0);
                await Fault.Signal("stop", node, ct);
                await Deliver(Batch);
                var replacement = Metadata();
                if (replacement.Leader == leader || replacement.Leader < 1) throw new Exception("Leader did not change.");
                Console.WriteLine($"leader {leader} -> {replacement.Leader}");
                await Fault.Signal("start", node, ct);
                await Fault.Until(() => Metadata().InSyncReplicas.Length == 3, ct);
                await Deliver(Batch * 2);
                Console.WriteLine($"Kafka complete: ISR=3 processed={sink.Count}");
            }
            finally
            {
                await worker.StopAsync(ct);
            }
        }
        finally
        {
            await admin.DeleteTopicsAsync([topic], new DeleteTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(15) });
        }
    }

    private sealed class Sink : IKafkaBatchConsumer<int, int>
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);
        public int Replays { get; private set; }

        public Task ConsumeAsync(KafkaBatchContext<int, int> batch, CancellationToken token)
        {
            foreach (var record in batch.Records)
            {
                var id = record.Message.Value;
                if (id != record.Offset.Value || id != record.Message.Key || id > Count)
                    throw new InvalidDataException($"Gap at {Count}, got {id}.");
                if (id < Count) Replays++;
                else Interlocked.Increment(ref _count);
            }

            return Task.CompletedTask;
        }
    }
}
