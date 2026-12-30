// <copyright file="KafkaWorkload.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal sealed record KafkaSettings(string Scenario, int Count, int Seed, int Concurrency,
    int Partitions, short Replicas, int Window, int WindowBytes, int Batch, int BatchBytes,
    int Prefetch, int SinkMs, int FetchBackoffMs, CompressionType Compression, WorkloadTuning Tuning)
{
    public int Warmup => Scenario == "longlogs" ? 512 : 4096;
}

internal static class KafkaWorkload
{
    public static async Task<object> RunAsync(KafkaSettings s, CancellationToken ct)
    {
        var servers = Environment.GetEnvironmentVariable("MAOMI_KAFKA_BOOTSTRAP_SERVERS");
        ArgumentException.ThrowIfNullOrWhiteSpace(servers);
        var topic = "maomi-load-" + Guid.NewGuid().ToString("N");
        var group = topic + "-reader";
        Console.Error.WriteLine($"Testing {s.Scenario} on {topic}.");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification
        {
            Name = topic,
            ReplicationFactor = s.Replicas,
            NumPartitions = s.Partitions,
            Configs = new Dictionary<string, string>
            {
                ["retention.ms"] = "3600000",
                ["min.insync.replicas"] = s.Replicas >= 3 ? "2" : "1",
            },
        }], new CreateTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

        try
        {
            var metrics = new KafkaRun(s);
            await using var sp = new ServiceCollection().AddSingleton(metrics)
                .AddMaomiKafka("ingest", o =>
                {
                    o.Client.BootstrapServers = servers;
                    o.AddProducer<string, byte[]>(p =>
                    {
                        p.EnableIdempotence = true;
                        p.Acks = Acks.All;
                        p.Partitioner = Partitioner.Murmur2;
                        p.LingerMs = 5;
                        p.CompressionType = s.Compression;
                        p.StatisticsIntervalMs = 250;
                        p.MessageTimeoutMs = 60000;
                    }, b => b.SetStatisticsHandler((_, json) => metrics.ObserveProducer(json)));
                    o.SubscribeBatch<string, byte[], KafkaRun>(topic, group, o =>
                    {
                        o.Config.AllowAutoCreateTopics = false;
                        o.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                        o.Config.QueuedMaxMessagesKbytes = 64 * 1024;
                        o.Config.FetchQueueBackoffMs = s.FetchBackoffMs;
                        o.MaxConcurrency = s.Concurrency;
                        o.BatchSize = s.Batch;
                        o.MaxBatchBytes = s.BatchBytes;
                        o.BatchTimeout = TimeSpan.FromMilliseconds(40);
                        o.PrefetchBatchesPerPartition = s.Prefetch;
                        o.CommitInterval = TimeSpan.FromMilliseconds(200);
                        if (s.Tuning.Adaptive)
                        {
                            o.AutoTune = new KafkaAutoTuneOptions
                            {
                                MinBatchSize = 128,
                                MinBatchBytes = 262144,
                                MinSamples = 12,
                                SampleInterval = TimeSpan.FromMilliseconds(s.Tuning.IntervalMs),
                                TargetHandlerDuration = TimeSpan.FromMilliseconds(s.Tuning.TargetMs),
                                OnChanged = s.Tuning.KafkaChanged,
                                UseResourceFeedback = s.Tuning.Feedback,
                                OnSample = s.Tuning.Feedback ? sample => s.Tuning.RecordSample(
                                    sample.Backlog, sample.CpuRatio, sample.MemoryRatio, sample.GcPauseRatio,
                                    sample.Throughput, sample.MeanDurationMs, sample.Reason) : null,
                            };
                        }
                    });
                }).BuildServiceProvider();
            using var probe = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
            {
                BootstrapServers = servers,
                GroupId = group,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
            }).Build();
            var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, byte[]>>("ingest");
            var service = (BackgroundService)sp.GetRequiredService<IHostedService>();
            await service.StartAsync(ct);
            try
            {
                return await metrics.Execute(topic, producer, probe, service.ExecuteTask!, ct);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            try
            {
                await admin.DeleteGroupsAsync([group], new DeleteGroupsOptions { RequestTimeout = TimeSpan.FromSeconds(15) });
            }
            catch (DeleteGroupsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.GroupIdNotFound)) { }
            finally
            {
                await admin.DeleteTopicsAsync([topic], new DeleteTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(15) });
            }
        }
    }
}
