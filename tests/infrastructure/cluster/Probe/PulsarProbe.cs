using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal static class PulsarProbe
{
    private const int Batch = 128;

    public static async Task Run(CancellationToken ct)
    {
        var name = $"maomi-failover-{Guid.NewGuid():N}";
        var topic = $"persistent://public/default/{name}";
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };

        async Task<string> Owner(string broker)
        {
            using var doc = await http.GetFromJsonAsync<JsonDocument>(
                $"http://{broker}:8080/lookup/v2/topic/persistent/public/default/{name}", ct);
            return new Uri(doc!.RootElement.GetProperty("brokerUrl").GetString()!).Host;
        }

        var owner = await Owner("p1");
        var entry = owner switch
        {
            "p1" => "p2",
            "p2" => "p1",
            _ => throw new InvalidDataException("Unexpected broker host."),
        };
        var sink = new Sink();
        // Keep the lookup endpoint alive while the actual owner of the topic is stopped.
        await using var provider = new ServiceCollection().AddSingleton(sink)
            .AddMaomiPulsar("lab", options =>
            {
                options.Client.ServiceUrl(new Uri($"pulsar://{entry}:6650"));
                options.Producer("writer", topic, Schema.String);
                options.Subscribe<string, Sink>(topic, "check", Schema.String, maxConcurrency: 8,
                    configure: c => c.SubscriptionType = SubscriptionType.Shared, autoAcknowledge: false);
            }).BuildServiceProvider();
        var worker = (BackgroundService)provider.GetRequiredService<IHostedService>();
        var writer = provider.GetRequiredKeyedService<IPulsarConnection>("lab").GetProducer<string>("writer");

        async Task Deliver(int start)
        {
            var watch = Stopwatch.StartNew();
            var ids = await Task.WhenAll(Enumerable.Range(start, Batch).Select(async i =>
                await writer.SendAsync(i.ToString(), new MessageMetadata { Key = $"key-{i % 32}" }, ct)));
            if (ids.Distinct().Count() != Batch) throw new InvalidDataException("Duplicate published ID.");
            await Fault.Until(() =>
            {
                if (worker.ExecuteTask!.IsCompleted) throw new InvalidOperationException("Worker stopped", worker.ExecuteTask.Exception);
                return sink.Seen.Count == start + Batch;
            }, ct);
            for (var i = 0; i < Batch; i++)
            {
                if (!sink.Seen[start + i].Equals(ids[i])) throw new InvalidDataException("Received ID mismatch.");
            }

            Console.WriteLine($"received={sink.Seen.Count} elapsed_ms={watch.ElapsedMilliseconds} duplicate_deliveries={sink.Replays}");
        }

        await worker.StartAsync(ct);
        try
        {
            await Deliver(0);
            if (await Owner(entry) != owner) throw new Exception("Owner changed before fault injection.");
            await Fault.Signal("stop", owner, ct);
            await Deliver(Batch);
            if (await Owner(entry) != entry) throw new Exception("The surviving broker did not take ownership.");
            Console.WriteLine($"topic owner {owner} -> {entry}");
            await Fault.Signal("start", owner, ct);
            while (true)
            {
                var brokers = await http.GetFromJsonAsync<string[]>($"http://{entry}:8080/admin/v2/brokers/lab", ct);
                if (brokers?.Length == 2) break;
                await Task.Delay(500, ct);
            }

            await Deliver(2 * Batch);
            Console.WriteLine($"Pulsar complete: brokers=2 processed={sink.Seen.Count}");
        }
        finally
        {
            await worker.StopAsync(ct);
        }
    }

    private sealed class Sink : IPulsarConsumer<string>
    {
        private int _replays;
        public int Replays => Volatile.Read(ref _replays);
        public ConcurrentDictionary<int, MessageId> Seen { get; } = new();

        public async Task ConsumeAsync(PulsarConsumeContext<string> context)
        {
            var id = int.Parse(context.Message.Value());
            await context.AcknowledgeAsync();
            if (!Seen.TryAdd(id, context.Message.MessageId)) Interlocked.Increment(ref _replays);
        }
    }
}
