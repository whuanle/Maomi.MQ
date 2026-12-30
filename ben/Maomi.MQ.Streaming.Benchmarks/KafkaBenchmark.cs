using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Record = Confluent.Kafka.ConsumeResult<int, byte[]>;

internal static class KafkaBenchmark
{
    private const int BatchTimeoutMs = 25;
    private const int CommitMs = 250;

    public static async Task Run(Settings s, Measurement run, CancellationToken token)
    {
        var config = new AdminClientConfig { SocketTimeoutMs = 10000 };
        if (s.Mock) config.Set("test.mock.num.brokers", "1");
        else config.BootstrapServers = Environment.GetEnvironmentVariable("MAOMI_KAFKA_BOOTSTRAP_SERVERS")
            ?? throw new InvalidOperationException("Missing bootstrap servers.");

        using var admin = new AdminClientBuilder(config).Build();
        var bootstrap = config.BootstrapServers!;
        var group = s.Topic + "-group";
        if (s.Mock)
        {
            var broker = admin.GetMetadata(TimeSpan.FromSeconds(5)).Brokers.Single();
            bootstrap = $"{broker.Host}:{broker.Port}";
        }
        else
        {
            await admin.CreateTopicsAsync([new TopicSpecification
            {
                Name = s.Topic, NumPartitions = s.Partitions, ReplicationFactor = s.Replicas,
                Configs = new Dictionary<string, string> { ["retention.ms"] = "600000" },
            }]);
        }

        try
        {
            if (s.IsMaomi) await Maomi(s, run, bootstrap, group, token);
            else await Native(s, run, bootstrap, group, token);
        }
        finally
        {
            if (!s.Mock)
            {
                try
                {
                    await admin.DeleteGroupsAsync([group]);
                }
                catch (DeleteGroupsException e) when (e.Results.All(g => g.Error.Code == ErrorCode.GroupIdNotFound)) { }
                finally
                {
                    await admin.DeleteTopicsAsync([s.Topic]);
                }
            }
        }
    }

    private static void Producer(ProducerConfig config)
    {
        config.Acks = Acks.All;
        config.EnableIdempotence = true;
        config.Partitioner = Partitioner.Murmur2;
        config.LingerMs = 5;
        config.CompressionType = CompressionType.None;
        config.MessageTimeoutMs = 30000;
    }

    private static void Consumer(ConsumerConfig config)
    {
        config.AutoOffsetReset = AutoOffsetReset.Earliest;
        config.EnableAutoCommit = false;
        config.EnableAutoOffsetStore = false;
    }

    private static Message<int, byte[]>[] Messages(Measurement run, int index, int length)
    {
        var messages = new Message<int, byte[]>[length];
        for (int i = 0; i < length; i++)
            messages[i] = new() { Key = index + i, Value = run.Payload(index + i) };
        return messages;
    }

    private static async Task Maomi(Settings s, Measurement run, string bootstrap, string group, CancellationToken token)
    {
        await using var sp = new ServiceCollection().AddSingleton(run).AddMaomiKafka("bench", k =>
        {
            k.Client.BootstrapServers = bootstrap;
            k.AddProducer<int, byte[]>(Producer);
            k.SubscribeBatch<int, byte[], Handler>(s.Topic, group, o =>
            {
                Consumer(o.Config);
                o.BatchSize = s.Batch;
                o.MaxBatchBytes = (long)s.Batch * s.Payload;
                o.BatchTimeout = TimeSpan.FromMilliseconds(BatchTimeoutMs);
                o.CommitInterval = TimeSpan.FromMilliseconds(CommitMs);
                o.MaxConcurrency = s.Concurrency;
                o.PrefetchBatchesPerPartition = 4;
                o.MaxInFlightBatchesPerPartition = 1;
            });
        }).BuildServiceProvider();
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<int, byte[]>>("bench");
        await run.Hosted(sp, async (index, length, ct) =>
        {
            var messages = Messages(run, index, length);
            await producer.ProduceBatchAsync(s.Topic, messages, s.Window, ct);
        }, token);
    }

    private static async Task Native(Settings s, Measurement run, string bootstrap, string group, CancellationToken token)
    {
        var config = new ProducerConfig { BootstrapServers = bootstrap };
        Producer(config);
        using var producer = new ProducerBuilder<int, byte[]>(config).Build();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var consumer = Task.Factory.StartNew(() => Poll(s, run, bootstrap, group, stop.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await run.Measure(async (index, length, ct) =>
            {
                var messages = Messages(run, index, length);
                var pending = new Task<DeliveryResult<int, byte[]>>[length];
                for (int i = 0; i < length; i++) pending[i] = producer.ProduceAsync(s.Topic, messages[i], ct);
                await Task.WhenAll(pending);
            }, consumer, token);
        }
        finally
        {
            await stop.CancelAsync();
            await consumer.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static void Poll(Settings s, Measurement run, string bootstrap, string group, CancellationToken token)
    {
        var config = new ConsumerConfig { BootstrapServers = bootstrap, GroupId = group };
        Consumer(config);
        using var consumer = new ConsumerBuilder<int, byte[]>(config).Build();
        consumer.Subscribe(s.Topic);
        var buffers = Enumerable.Range(0, s.Partitions).Select(_ => new List<Record>(s.Batch)).ToArray();
        var first = new long[s.Partitions];
        var pending = new Dictionary<int, TopicPartitionOffset>();
        long commit = Environment.TickCount64, sweep = commit;
        void Flush(int partition)
        {
            var buffer = buffers[partition];
            Handle(run, buffer);
            var last = buffer[^1];
            pending[partition] = new TopicPartitionOffset(last.TopicPartition, last.Offset + 1);
            buffer.Clear();
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                var record = consumer.Consume(1);
                long now = Environment.TickCount64;
                if (record != null && !record.IsPartitionEOF)
                {
                    int p = record.Partition.Value;
                    if (buffers[p].Count == 0) first[p] = now;
                    buffers[p].Add(record);
                    if (buffers[p].Count == s.Batch) Flush(p);
                }

                if (sweep == now) continue;
                sweep = now;
                for (int p = 0; p < buffers.Length; p++)
                    if (buffers[p].Count > 0 && now - first[p] >= BatchTimeoutMs) Flush(p);
                if (now - commit >= CommitMs && pending.Count > 0)
                {
                    consumer.Commit(pending.Values);
                    pending.Clear();
                    commit = now;
                }
            }
        }
        finally
        {
            try { if (pending.Count != 0) consumer.Commit(pending.Values); }
            finally { consumer.Close(); }
        }
    }

    private static void Handle(Measurement run, IReadOnlyList<Record> records)
    {
        run.Batch(records.Count);
        var partition = records[0].Partition.Value;
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Partition.Value != partition) throw new InvalidDataException("Mixed partitions.");
            run.Receive(record.Message.Value, partition, record.Message.Key);
        }
    }

    private sealed class Handler(Measurement run) : IKafkaBatchConsumer<int, byte[]>
    {
        public Task ConsumeAsync(KafkaBatchContext<int, byte[]> batch, CancellationToken ct)
        {
            Handle(run, batch.Records);
            return Task.CompletedTask;
        }
    }
}
