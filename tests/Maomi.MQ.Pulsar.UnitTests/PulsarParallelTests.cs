// <copyright file="PulsarParallelTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Consumer = DotPulsar.Abstractions.IConsumer<string>;

namespace Maomi.MQ.Pulsar.UnitTests;

[Collection("Pulsar adaptive telemetry")]
public sealed class PulsarParallelTests : IDisposable
{
    private readonly Mock<Consumer> _consumer = new();
    private readonly Channel<IMessage<string>> _messages = Channel.CreateUnbounded<IMessage<string>>();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly TaskCompletionSource _saturated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _received;
    private int _disposed;

    private CancellationToken Token => _timeout.Token;

    [Fact]
    public async Task TwoSubscriptionsShareOnePermitAndStopWhileWaiting()
    {
        using var other = new PulsarParallelTests();
        using var shared = new SemaphoreSlim(1, 1);
        var tuning = new PulsarAutoTuneOptions { SharedHandlerSlots = shared };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task Handle(PulsarConsumeContext<string> context)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }

        await using var first = CreateSubscription(2, 1, Handle, tuning: tuning);
        await using var second = other.CreateSubscription(2, 5, Handle, tuning: tuning);
        var a = first.GetRequiredService<IHostedService>();
        var b = second.GetRequiredService<IHostedService>();
        await a.StartAsync(Token);
        await b.StartAsync(Token);
        try
        {
            _messages.Writer.TryWrite(Message("first"));
            await started.Task.WaitAsync(Token);
            for (int i = 0; i < 5; i++) other._messages.Writer.TryWrite(Message("wait"));
            await other._saturated.Task.WaitAsync(Token);
            Assert.Equal(0, shared.CurrentCount);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            await b.StopAsync(Token);
            await a.StopAsync(Token);
        }

        Assert.Equal(1, calls);
        Assert.Equal(1, shared.CurrentCount);
        Assert.Equal(0, other._disposed);
        Assert.Equal(1, _disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdaptiveUsesInitialLimitAndStopsWithQueuedAndWaitingWorkers(bool resourceFeedback)
    {
        int started = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullQueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tuning = new PulsarAutoTuneOptions
        {
            InitialConcurrency = 2,
            SampleInterval = TimeSpan.FromMilliseconds(100),
            UseResourceFeedback = resourceFeedback,
            OnSample = sample =>
            {
                if (sample.Backlog == 6) fullQueue.TrySetResult();
            },
        };
        await using var services = CreateSubscription(6, 9, async context =>
        {
            if (Interlocked.Increment(ref started) == 2) ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }, tuning: tuning);
        tuning.InitialConcurrency = 6;
        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            for (int i = 0; i < 20; i++) _messages.Writer.TryWrite(Message(i.ToString()));
            await Task.WhenAll(ready.Task, _saturated.Task).WaitAsync(Token);
            if (resourceFeedback) await fullQueue.Task.WaitAsync(Token);
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.Equal(2, started);
        Assert.Equal(9, _received);
        Assert.Equal(2, _disposed);
        _consumer.Verify(x => x.DisposeAsync(), Times.Once);
        _consumer.Verify(x => x.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(SubscriptionType.Exclusive)]
    [InlineData(SubscriptionType.Failover)]
    public void ParallelRegistrationRejectsModesWithCumulativeAcknowledgements(SubscriptionType mode)
    {
        var options = new PulsarOptions();
        Assert.Throws<ArgumentException>(() =>
            options.Subscribe<string, Handler>("orders", "billing", Schema.String, 2, c => c.SubscriptionType = mode));
        options.Subscribe<string, Handler>("orders", "billing", Schema.String, 1, c => c.SubscriptionType = mode);
        Assert.Single(options.Subscriptions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveWorkerCountFailsAtRegistration(int workers) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PulsarOptions().Subscribe<string, Handler>("orders", "billing", Schema.String, workers));

    [Theory]
    [InlineData(null, 1, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 5)]
    [InlineData(4, 4, 9)]
    public async Task SaturatedSubscriptionBoundsReceiveAndDisposesEveryStartedScope(int? workers, int expectedActive, int expectedReceived)
    {
        var active = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = CreateSubscription(workers, expectedReceived, async context =>
        {
            if (Interlocked.Increment(ref active) == expectedActive)
            {
                allStarted.TrySetResult();
            }

            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        });
        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            for (var i = 0; i < 20; i++)
            {
                _messages.Writer.TryWrite(Message(i.ToString()));
            }

            await Task.WhenAll(allStarted.Task, _saturated.Task).WaitAsync(Token);
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.Equal(expectedActive, active);
        Assert.Equal(expectedReceived, _received);
        Assert.Equal(expectedActive, _disposed);
        _consumer.Verify(x => x.DisposeAsync(), Times.Once);
        _consumer.Verify(x => x.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FailedAcknowledgementCancelsSiblingAndReceiverWaitingForNetwork()
    {
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingStopped = false;
        _consumer.Setup(c => c.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("ack"));
        await using var services = CreateSubscription(2, 2, async context =>
        {
            if (context.Message.Value() == "wait")
            {
                siblingStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, context.CancellationToken);
                }
                finally
                {
                    siblingStopped = true;
                }
            }
            else
            {
                await siblingStarted.Task.WaitAsync(context.CancellationToken);
            }
        });
        var host = Assert.IsAssignableFrom<BackgroundService>(services.GetRequiredService<IHostedService>());
        await host.StartAsync(Token);
        _messages.Writer.TryWrite(Message("wait"));
        _messages.Writer.TryWrite(Message("ack"));
        await Assert.ThrowsAsync<IOException>(() => host.ExecuteTask!.WaitAsync(Token));
        Assert.True(siblingStopped);
        Assert.Equal(2, _disposed);
        _consumer.Verify(x => x.DisposeAsync(), Times.Once);
        _consumer.Verify(x => x.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Once);
        _consumer.Verify(x => x.RedeliverUnacknowledgedMessages(It.IsAny<IEnumerable<MessageId>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReceiveFailureCancelsActiveHandlersAndSurfacesToTheHost()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = CreateSubscription(2, 1, async context =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        });
        var host = Assert.IsAssignableFrom<BackgroundService>(services.GetRequiredService<IHostedService>());
        await host.StartAsync(Token);
        _messages.Writer.TryWrite(Message("wait"));
        await started.Task.WaitAsync(Token);
        _messages.Writer.Complete();
        await Assert.ThrowsAsync<ChannelClosedException>(() => host.ExecuteTask!.WaitAsync(Token));
        Assert.Equal(1, _disposed);
        _consumer.Verify(x => x.DisposeAsync(), Times.Once);
        _consumer.Verify(x => x.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingKeysStaySequentialAndCannotGrowAnUnboundedQueue()
    {
        var active = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = CreateSubscription(4, 3, async context =>
        {
            Interlocked.Increment(ref active);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }, SubscriptionType.KeyShared);
        var host = services.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            for (var i = 0; i < 20; i++)
            {
                _messages.Writer.TryWrite(Message(i.ToString()));
            }

            await Task.WhenAll(started.Task, _saturated.Task).WaitAsync(Token);
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.Equal(1, active);
        Assert.Equal(3, _received);
        Assert.Equal(1, _disposed);
    }

    public void Dispose() => _timeout.Dispose();

    private static IMessage<string> Message(string value)
    {
        var message = new Mock<IMessage<string>>();
        message.SetupGet(m => m.MessageId).Returns(MessageId.Latest);
        message.SetupGet(m => m.Properties).Returns(new Dictionary<string, string>());
        message.Setup(m => m.Value()).Returns(value);
        return message.Object;
    }

    private ServiceProvider CreateSubscription(int? workers, int limit, Func<PulsarConsumeContext<string>, Task> handle, SubscriptionType mode = SubscriptionType.Shared, PulsarAutoTuneOptions? tuning = null)
    {
        var services = new ServiceCollection();
        var client = new Mock<IPulsarClient>();
        client.Setup(c => c.CreateConsumer(It.IsAny<ConsumerOptions<string>>())).Returns(_consumer.Object);
        _consumer.SetupGet(c => c.SubscriptionType).Returns(mode);
        _consumer.Setup(c => c.Receive(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
        {
            var message = await _messages.Reader.ReadAsync(token);
            if (Interlocked.Increment(ref _received) == limit)
            {
                _saturated.TrySetResult();
            }

            return message;
        });

        services.AddScoped(_ => new Handler(handle, () => Interlocked.Increment(ref _disposed)));
        services.AddMaomiPulsar("events", o =>
        {
            if (tuning != null)
            {
                o.SubscribeAdaptive<string, Handler>("orders", "billing", Schema.String, workers!.Value, tuning);
            }
            else if (workers.HasValue)
            {
                o.Subscribe<string, Handler>("orders", "billing", Schema.String, workers.Value, c => c.SubscriptionType = mode);
            }
            else
            {
                o.Subscribe<string, Handler>("orders", "billing", Schema.String);
            }
        });
        services.AddKeyedSingleton("events", client.Object);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class Handler(Func<PulsarConsumeContext<string>, Task> handle, Action onDispose) : IPulsarConsumer<string>, IDisposable
    {
        public Task ConsumeAsync(PulsarConsumeContext<string> context) => handle(context);

        public void Dispose() => onDispose();
    }
}
