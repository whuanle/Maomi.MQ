using Confluent.Kafka;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);
var config = builder.Configuration;
var topic = config["MAOMI_KAFKA_TOPIC"] ?? "maomi-demo-logs";
var group = config["MAOMI_KAFKA_GROUP"] ?? "maomi-demo-log-sink";

builder.Services.AddMaomiKafka("logs", options =>
{
    options.Client.BootstrapServers = config["MAOMI_KAFKA_BOOTSTRAP_SERVERS"] ?? "localhost:9092";
    if (config["MAOMI_KAFKA_USERNAME"] is { Length: > 0 } username)
    {
        options.Client.SecurityProtocol = SecurityProtocol.SaslPlaintext;
        options.Client.SaslMechanism = SaslMechanism.ScramSha512;
        options.Client.SaslUsername = username;
        options.Client.SaslPassword = config["MAOMI_KAFKA_PASSWORD"];
    }

    options.AddProducer<string, string>(p =>
    {
        p.EnableIdempotence = true;
        p.CompressionType = CompressionType.Lz4;
        p.LingerMs = 5;
    });

    options.SubscribeBatch<string, string, LogSink>(topic, group, s =>
    {
        s.Config.AllowAutoCreateTopics = false;
        s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
        s.BatchSize = 100;
        s.MaxBatchBytes = 64 * 1024;
        s.BatchTimeout = TimeSpan.FromMilliseconds(150);
        s.MaxConcurrency = 4;
        s.PrefetchBatchesPerPartition = 4;
    });
});

using var host = builder.Build();
await host.StartAsync();
try
{
    var producer = host.Services.GetRequiredKeyedService<IKafkaProducer<string, string>>("logs");
    var logs = Enumerable.Range(0, 300).Select(i => new Message<string, string>
    {
        Key = $"web-{i % 8}",
        Value = $"request {i} completed",
    }).ToArray();

    var reports = await producer.ProduceBatchAsync(topic, logs, maxInFlight: 128);
    Console.WriteLine($"Delivered {reports.Length} records to {topic}. Press Ctrl+C to stop.");
}
catch
{
    await host.StopAsync();
    throw;
}

await host.WaitForShutdownAsync();

internal sealed class LogSink(ILogger<LogSink> logger) : IKafkaBatchConsumer<string, string>
{
    public Task ConsumeAsync(KafkaBatchContext<string, string> context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        logger.LogInformation(
            "{Partition} processed {Count} logs from offset {First} through {Last}",
            context.Record.TopicPartition,
            context.Records.Count,
            context.Record.Offset,
            context.Records[^1].Offset);
        return Task.CompletedTask;
    }
}
