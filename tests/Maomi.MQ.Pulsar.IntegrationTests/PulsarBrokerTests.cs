// <copyright file="PulsarBrokerTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using DotPulsar.Exceptions;
using DotPulsar.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maomi.MQ.Pulsar.IntegrationTests;

public sealed class PulsarBrokerTests : IAsyncLifetime
{
    private const string Subscription = "billing";
    private readonly string _name = $"maomi-mq-it-{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(40));
    private readonly HttpClient _admin = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(6) };

    private string Topic => $"persistent://public/default/{_name}";
    private string Path => $"admin/v2/persistent/public/default/{_name}";
    private CancellationToken Token => _timeout.Token;

    public Task InitializeAsync()
    {
        _admin.BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")!);
        return Task.CompletedTask;
    }

    [BrokerFact]
    public async Task SharedRoutesMetadataAndTraceAndRedeliversOnlyTheRejectedId()
    {
        var received = Channel.CreateUnbounded<(MessageId Id, string Value, string Key, string Property, ActivitySpanId Parent)>();
        var attempts = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Maomi.MQ.Pulsar",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        var produced = new List<ActivitySpanId>();
        listener.ActivityStopped = a =>
        {
            if (a.Kind == ActivityKind.Producer)
            {
                produced.Add(a.SpanId);
            }
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = Build(async context =>
        {
            var message = context.Message;
            if (message.Value() == "A" && Interlocked.Increment(ref attempts) == 1)
            {
                await context.RedeliverAsync();
            }
            else
            {
                await context.AcknowledgeAsync();
            }

            var parent = Activity.Current?.ParentSpanId ?? default;
            received.Writer.TryWrite((message.MessageId, message.Value(), message.Key!, message.Properties["tenant"], parent));
        });

        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            var producer = Connection(services).GetProducer<string>("orders");
            var first = await producer.SendAsync("A", new MessageMetadata { Key = "A1", ["tenant"] = "east" }, Token);
            var second = await producer.SendAsync("B", new MessageMetadata { Key = "B1", ["tenant"] = "west" }, Token);
            var results = new List<(MessageId Id, string Value, string Key, string Property, ActivitySpanId Parent)>();
            for (var i = 0; i < 3; i++)
            {
                results.Add(await received.Reader.ReadAsync(Token));
            }

            Assert.Equal(2, produced.Count);
            Assert.Equal(2, results.Count(m => m.Equals((first, "A", "A1", "east", produced[0]))));
            Assert.Single(results, m => m.Equals((second, "B", "B1", "west", produced[1])));
            await WaitUntilDrained();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [BrokerFact]
    public async Task ReaderStartsAtMessageIdAndDoesNotAdvanceSubscription()
    {
        await using var services = Build();
        var connection = Connection(services);
        await using var consumer = await ActiveConsumer(connection, SubscriptionType.Shared);
        var producer = connection.GetProducer<string>("orders");
        var first = await producer.SendAsync("A", cancellationToken: Token);
        var second = await producer.SendAsync("B", cancellationToken: Token);
        await using (var reader = connection.CreateReader(new ReaderOptions<string>(first, Topic, Schema.String)))
        {
            Assert.Equal(first, (await reader.Receive(Token)).MessageId);
            Assert.Equal(second, (await reader.Receive(Token)).MessageId);
        }

        Assert.Equal(first, (await consumer.Receive(Token)).MessageId);
        Assert.Equal(second, (await consumer.Receive(Token)).MessageId);
        await consumer.Acknowledge(second, Token);
        await consumer.RedeliverUnacknowledgedMessages([first], Token);
        Assert.Equal(first, (await consumer.Receive(Token)).MessageId);
        await consumer.Acknowledge(first, Token);
        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task ExclusiveRejectsAnotherConsumer()
    {
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = Build(exceptionHandler: context =>
        {
            if (context.Exception.GetBaseException() is ConsumerBusyException)
            {
                busy.TrySetResult();
            }
        });
        var connection = Connection(services);
        await using var owner = await ActiveConsumer(connection, SubscriptionType.Exclusive);
        await using var other = connection.Client.CreateConsumer(Options(SubscriptionType.Exclusive));
        await busy.Task.WaitAsync(Token);
        Assert.Equal(ConsumerState.Active, await owner.State.OnStateChangeTo(ConsumerState.Active, Token));
    }

    [BrokerFact]
    public async Task FailoverPromotesStandbyAfterOwnerExits()
    {
        await using var services = Build();
        var connection = Connection(services);
        await using var primary = await ActiveConsumer(connection, SubscriptionType.Failover, "a");
        await using var standby = connection.Client.CreateConsumer(Options(SubscriptionType.Failover, "b"));
        Assert.Equal(ConsumerState.Inactive, await standby.State.OnStateChangeTo(ConsumerState.Inactive, Token));
        await primary.DisposeAsync();
        Assert.Equal(ConsumerState.Active, await standby.State.OnStateChangeTo(ConsumerState.Active, Token));
        var id = await connection.GetProducer<string>("orders").SendAsync("takeover", cancellationToken: Token);
        Assert.Equal(id, (await standby.Receive(Token)).MessageId);
        await standby.AcknowledgeCumulative(id, Token);
        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task KeySharedPreservesOneKeysOrderAcrossMembers()
    {
        await using var services = Build();
        var connection = Connection(services);
        await using var first = await ActiveConsumer(connection, SubscriptionType.KeyShared, "a");
        await using var second = await ActiveConsumer(connection, SubscriptionType.KeyShared, "b");
        var producer = connection.GetProducer<string>("orders");
        for (var i = 0; i < 10; i++)
        {
            await producer.SendAsync(i.ToString(), new MessageMetadata { Key = "same" }, Token);
        }

        using var finish = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var a = first.Receive(finish.Token).AsTask();
        var b = second.Receive(finish.Token).AsTask();
        var winner = await Task.WhenAny(a, b);
        var owner = winner == a ? first : second;
        for (var i = 0; i < 10; i++)
        {
            var message = i == 0 ? await winner : await owner.Receive(Token);
            Assert.Equal(i.ToString(), message.Value());
            await owner.Acknowledge(message.MessageId, Token);
        }

        finish.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => winner == a ? b : a);
        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task SharedHonorsDelayedDelivery()
    {
        await using var services = Build();
        var connection = Connection(services);
        await using var consumer = await ActiveConsumer(connection, SubscriptionType.Shared);
        var producer = connection.GetProducer<string>("orders");
        var due = DateTimeOffset.UtcNow.AddSeconds(4);
        var delayed = await producer.SendAsync("later", new MessageMetadata { DeliverAtTimeAsDateTimeOffset = due }, Token);
        var immediate = await producer.SendAsync("now", cancellationToken: Token);
        Assert.Equal(immediate, (await consumer.Receive(Token)).MessageId);
        await consumer.Acknowledge(immediate, Token);
        Assert.Equal(delayed, (await consumer.Receive(Token)).MessageId);
        Assert.True(DateTimeOffset.UtcNow >= due.AddSeconds(-1));
        await consumer.Acknowledge(delayed, Token);
        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task ShutdownDoesNotAutoAcknowledgeInterruptedHandler()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = Build(async context =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        });
        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        var connection = Connection(services);
        var id = await connection.GetProducer<string>("orders").SendAsync("pending", cancellationToken: Token);
        await started.Task.WaitAsync(Token);
        await host.StopAsync(Token);
        await using var replacement = await ActiveConsumer(connection, SubscriptionType.Shared);
        Assert.Equal(id, (await replacement.Receive(Token)).MessageId);
        await replacement.Acknowledge(id, Token);
        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task SharedOverlapsThreeHandlersAndRedeliversOnlyTheFailedMessage()
    {
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new ConcurrentDictionary<string, int>();
        var active = 0;
        var peak = 0;
        await using var services = Build(async context =>
        {
            var count = Interlocked.Increment(ref active);
            try
            {
                if (count >= 3)
                {
                    Interlocked.Exchange(ref peak, count);
                    full.TrySetResult();
                }

                await full.Task.WaitAsync(context.CancellationToken);
                var value = context.Message.Value();
                if (attempts.AddOrUpdate(value, 1, (_, previous) => previous + 1) == 1 && value == "2")
                {
                    throw new InvalidOperationException("Retry delivery 2 once");
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, maxConcurrency: 3);

        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            var producer = Connection(services).GetProducer<string>("orders");
            for (var i = 0; i < 12; i++)
            {
                await producer.SendAsync(i.ToString(), cancellationToken: Token);
            }

            await full.Task.WaitAsync(Token);
            await WaitUntilDrained();
            Assert.Equal(3, peak);
            Assert.Equal(12, attempts.Count);
            Assert.All(attempts, entry => Assert.Equal(entry.Key == "2" ? 2 : 1, entry.Value));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [BrokerFact]
    public async Task KeySharedProcessesDifferentKeysConcurrentlyAndKeepsEachKeySequential()
    {
        var firstPair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new ConcurrentDictionary<string, byte>();
        var results = new ConcurrentDictionary<string, ConcurrentQueue<string>>();
        var overlap = 0;
        await using var services = Build(async context =>
        {
            var key = context.Message.Properties["group"];
            if (!active.TryAdd(key, 0))
            {
                Interlocked.Increment(ref overlap);
            }

            if (active.Count == 2)
            {
                firstPair.TrySetResult();
            }

            await firstPair.Task.WaitAsync(context.CancellationToken);
            results.GetOrAdd(key, _ => new ConcurrentQueue<string>()).Enqueue(context.Message.Value());
            active.TryRemove(key, out _);
        }, maxConcurrency: 2, mode: SubscriptionType.KeyShared);

        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            var producer = Connection(services).GetProducer<string>("orders");
            // A has the same UTF-8 bytes in text and binary form. B uses an ordering key over different message keys.
            await producer.SendAsync("0", new MessageMetadata { Key = "A", ["group"] = "A" }, Token);
            await producer.SendAsync("1", new MessageMetadata { KeyBytes = [65], ["group"] = "A" }, Token);
            await producer.SendAsync("0", new MessageMetadata { Key = "A", OrderingKey = [66], ["group"] = "B" }, Token);
            await producer.SendAsync("1", new MessageMetadata { Key = "C", OrderingKey = [66], ["group"] = "B" }, Token);

            var execution = ((BackgroundService)host).ExecuteTask!;
            if (await Task.WhenAny(execution, firstPair.Task).WaitAsync(Token) == execution)
            {
                await execution;
            }

            await firstPair.Task.WaitAsync(Token);
            await WaitUntilDrained();
            Assert.Equal(0, overlap);
            Assert.Equal(new[] { "0", "1" }, results["A"]);
            Assert.Equal(new[] { "0", "1" }, results["B"]);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [BrokerFact]
    public async Task ParallelStopLeavesPendingAndActiveMessagesForAnotherMember()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        await using var services = Build(async context =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                ready.TrySetResult();
            }

            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }, maxConcurrency: 2);
        var host = services.GetRequiredService<IHostedService>();
        var connection = Connection(services);
        await host.StartAsync(Token);
        var pending = new HashSet<MessageId>();
        try
        {
            var producer = connection.GetProducer<string>("orders");
            for (var i = 0; i < 7; i++)
            {
                pending.Add(await producer.SendAsync(i.ToString(), cancellationToken: Token));
            }

            await ready.Task.WaitAsync(Token);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, started);
        await using var replacement = await ActiveConsumer(connection, SubscriptionType.Shared);
        while (pending.Count != 0)
        {
            var message = await replacement.Receive(Token);
            Assert.True(pending.Remove(message.MessageId));
            await replacement.Acknowledge(message.MessageId, Token);
        }

        await WaitUntilDrained();
    }

    [BrokerFact]
    public async Task ExistingProducerAndSubscriptionResumeAfterTopicUnload()
    {
        await using var services = Build();
        var connection = Connection(services);
        await using var consumer = await ActiveConsumer(connection, SubscriptionType.Shared);
        var producer = connection.GetProducer<string>("orders");
        var before = await producer.SendAsync("before", cancellationToken: Token);
        Assert.Equal(before, (await consumer.Receive(Token)).MessageId);
        await consumer.Acknowledge(before, Token);
        await WaitUntilDrained();

        // Only unload the private topic created by this test. The broker and other clients remain available.
        var disconnected = producer.Native.State.OnStateChangeTo(ProducerState.Disconnected, Token);
        using var unload = await _admin.PutAsync($"{Path}/unload", null, Token);
        unload.EnsureSuccessStatusCode();
        Assert.Equal(ProducerState.Disconnected, await disconnected);
        var after = await producer.SendAsync("after", cancellationToken: Token);
        Assert.Equal(after, (await consumer.Receive(Token)).MessageId);
        await consumer.Acknowledge(after, Token);
        await WaitUntilDrained();
    }

    public async Task DisposeAsync()
    {
        using (_admin)
        using (_timeout)
        {
            // Only operate on this test's private GUID topic. Do not force-delete a topic with a connected client.
            using var response = await _admin.GetAsync($"{Path}/subscriptions");
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            response.EnsureSuccessStatusCode();
            var subscriptions = await response.Content.ReadFromJsonAsync<string[]>();
            if (subscriptions!.Contains(Subscription))
            {
                using var remove = await _admin.DeleteAsync($"{Path}/subscription/{Subscription}");
                remove.EnsureSuccessStatusCode();
            }

            using var delete = await _admin.DeleteAsync(Path);
            delete.EnsureSuccessStatusCode();
        }
    }

    private async Task WaitUntilDrained()
    {
        while (true)
        {
            using var stats = await _admin.GetFromJsonAsync<JsonDocument>($"{Path}/stats?getPreciseBacklog=true", Token);
            var subscription = stats!.RootElement.GetProperty("subscriptions").GetProperty(Subscription);
            if (subscription.GetProperty("msgBacklog").GetInt64() == 0 && subscription.GetProperty("unackedMessages").GetInt64() == 0)
            {
                return;
            }

            await Task.Delay(100, Token);
        }
    }

    private ServiceProvider Build(
        Func<PulsarConsumeContext<string>, Task>? handler = null,
        Action<ExceptionContext>? exceptionHandler = null,
        int maxConcurrency = 1,
        SubscriptionType mode = SubscriptionType.Shared)
    {
        var services = new ServiceCollection();
        if (handler != null)
        {
            services.AddSingleton(new Handler(handler));
        }

        services.AddMaomiPulsar("events", o =>
        {
            o.Client.ServiceUrl(new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")!));
            if (exceptionHandler != null)
            {
                o.Client.ExceptionHandler(exceptionHandler);
            }

            o.Producer("orders", Topic, Schema.String);
            if (handler != null)
            {
                o.Subscribe<string, Handler>(Topic, Subscription, Schema.String, maxConcurrency, c => c.SubscriptionType = mode);
            }
        });
        return services.BuildServiceProvider();
    }

    private static IPulsarConnection Connection(IServiceProvider services) =>
        services.GetRequiredKeyedService<IPulsarConnection>("events");

    private ConsumerOptions<string> Options(SubscriptionType mode, string? name = null) =>
        new(Subscription, Topic, Schema.String)
        {
            SubscriptionType = mode,
            InitialPosition = SubscriptionInitialPosition.Earliest,
            ConsumerName = name,
            PriorityLevel = mode == SubscriptionType.Failover && name == "b" ? 1 : 0,
        };

    private async Task<DotPulsar.Abstractions.IConsumer<string>> ActiveConsumer(IPulsarConnection connection, SubscriptionType mode, string? name = null)
    {
        var consumer = connection.Client.CreateConsumer(Options(mode, name));
        Assert.Equal(ConsumerState.Active, await consumer.State.OnStateChangeTo(ConsumerState.Active, Token));
        return consumer;
    }

    private sealed class Handler(Func<PulsarConsumeContext<string>, Task> handle) : IPulsarConsumer<string>
    {
        public Task ConsumeAsync(PulsarConsumeContext<string> context) => handle(context);
    }

    private sealed class BrokerFactAttribute : FactAttribute
    {
        public BrokerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")))
            {
                Skip = "Requires MAOMI_PULSAR_URL and MAOMI_PULSAR_ADMIN_URL for a dedicated test broker.";
            }
        }
    }
}
