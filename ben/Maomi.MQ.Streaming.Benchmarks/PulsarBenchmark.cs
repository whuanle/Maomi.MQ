using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;

internal static class PulsarBenchmark
{
    private const string Subscription = "bench";

    public static async Task Run(Settings s, Measurement run, CancellationToken token)
    {
        var service = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")
            ?? throw new InvalidOperationException("Missing Pulsar service URL."));
        using var admin = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")
                ?? throw new InvalidOperationException("Missing Pulsar admin URL.")),
            Timeout = TimeSpan.FromSeconds(10),
        };
        var path = $"admin/v2/persistent/public/default/{s.Topic}";
        var topic = $"persistent://public/default/{s.Topic}";
        async Task WaitForSubscription()
        {
            while (true)
            {
                using var response = await admin.GetAsync($"{path}/subscriptions", token);
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                    if ((await response.Content.ReadFromJsonAsync<string[]>(token))!.Contains(Subscription)) return;
                }
                await Task.Delay(100, token);
            }
        }

        async Task Drained()
        {
            while (true)
            {
                using var stats = await admin.GetFromJsonAsync<JsonDocument>($"{path}/stats?getPreciseBacklog=true", token);
                var subscription = stats!.RootElement.GetProperty("subscriptions").GetProperty(Subscription);
                if (subscription.GetProperty("msgBacklog").GetInt64() == 0 &&
                    subscription.GetProperty("unackedMessages").GetInt64() == 0) return;
                await Task.Delay(100, token);
            }
        }

        void Configure(ConsumerOptions<byte[]> options)
        {
            options.InitialPosition = SubscriptionInitialPosition.Earliest;
            options.MessagePrefetchCount = (uint)s.Window;
            options.SubscriptionType = SubscriptionType.Shared;
        }

        async Task Produce(int index, int length, CancellationToken ct,
            Func<byte[], MessageMetadata, CancellationToken, ValueTask<MessageId>> send)
        {
            // A new topic may drop the first messages if the first subscription does not yet exist.
            if (index == 0) await WaitForSubscription();
            var pending = new Task<MessageId>[length];
            for (int i = 0; i < length; i++)
                pending[i] = send(run.Payload(index + i), new MessageMetadata(), ct).AsTask();
            await Task.WhenAll(pending);
        }

        try
        {
            if (s.IsMaomi)
            {
                await using var sp = new ServiceCollection().AddSingleton(run).AddMaomiPulsar("bench", options =>
                {
                    options.Client.ServiceUrl(service);
                    options.Producer("writer", topic, Schema.ByteArray, p => p.MaxPendingMessages = (uint)s.Window);
                    options.Subscribe<byte[], Handler>(topic, Subscription, Schema.ByteArray, s.Concurrency, Configure);
                }).BuildServiceProvider();
                var producer = sp.GetRequiredKeyedService<IPulsarConnection>("bench").GetProducer<byte[]>("writer");
                await run.Hosted(sp, (index, length, ct) => Produce(index, length, ct, producer.SendAsync), token, Drained);
            }
            else
            {
                await using var client = PulsarClient.Builder().ServiceUrl(service).Build();
                var options = new ConsumerOptions<byte[]>(Subscription, topic, Schema.ByteArray);
                Configure(options);
                await using var consumer = client.CreateConsumer(options);
                await using var producer = client.CreateProducer(new ProducerOptions<byte[]>(topic, Schema.ByteArray)
                {
                    MaxPendingMessages = (uint)s.Window,
                });
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var workers = Consume(consumer, run, s.Concurrency, stop.Token);
                try
                {
                    await run.Measure((index, length, ct) => Produce(index, length, ct,
                        (value, metadata, cancel) => producer.Send(metadata, value, cancel)), workers, token, Drained);
                }
                finally
                {
                    await stop.CancelAsync();
                    try { await workers.WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (OperationCanceledException) when (workers.IsCanceled) { }
                }
            }
        }
        finally
        {
            // Clients are already disposed. Do not force-delete active topics.
            using var unsubscribe = await admin.DeleteAsync($"{path}/subscription/{Subscription}");
            if (unsubscribe.StatusCode != HttpStatusCode.NotFound) unsubscribe.EnsureSuccessStatusCode();
            using var delete = await admin.DeleteAsync(path);
            if (delete.StatusCode != HttpStatusCode.NotFound) delete.EnsureSuccessStatusCode();
        }
    }

    private static async Task Consume(DotPulsar.Abstractions.IConsumer<byte[]> consumer, Measurement run,
        int concurrency, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var queue = Channel.CreateBounded<IMessage<byte[]>>(new BoundedChannelOptions(concurrency) { SingleWriter = true });
        async Task Receive()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                    await queue.Writer.WriteAsync(await consumer.Receive(stop.Token), stop.Token);
            }
            finally
            {
                stop.Cancel();
                queue.Writer.TryComplete();
            }
        }

        async Task Worker()
        {
            try
            {
                await foreach (var message in queue.Reader.ReadAllAsync(stop.Token))
                {
                    run.Receive(message.Value());
                    await consumer.Acknowledge(message.MessageId, stop.Token);
                }
            }
            finally { stop.Cancel(); }
        }

        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Worker()).Append(Receive()));
    }

    private sealed class Handler(Measurement run) : IPulsarConsumer<byte[]>
    {
        public Task ConsumeAsync(PulsarConsumeContext<byte[]> context)
        {
            run.Receive(context.Message.Value());
            return Task.CompletedTask;
        }
    }
}
