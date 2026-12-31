// <copyright file="PulsarFastEndpointsTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using FastEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Maomi.MQ.Pulsar.FastEndpoints.UnitTests;

public sealed class PulsarFastEndpointsTests : IDisposable
{
    private readonly IServiceCollection _services = new ServiceCollection().AddPulsarFastEndpoints().AddPulsarFastEndpoints();
    private readonly Channel<IMessage<Order>> _messages = Channel.CreateUnbounded<IMessage<Order>>();
    private readonly Channel<(MessageId Id, bool Ack)> _settlements = Channel.CreateUnbounded<(MessageId, bool)>();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

    private CancellationToken Token => _timeout.Token;

    [Fact]
    public async Task CommandHandlerSeesNativeMetadataFromConstructionAndIsDisposedBeforeAck()
    {
        var order = new Order(42);
        var message = Enqueue(order, MessageId.Latest);
        CommandHandler? handler = null;
        _services.AddScoped<ICommandHandler<Order>>(sp => handler = new CommandHandler(
            Assert.Single(sp.GetServices<PulsarFastEndpointsContext<Order>>())));
        await RunAsync<PulsarFastEndpointsCommandConsumer<Order>>(async () =>
        {
            Assert.Equal((MessageId.Latest, true), await _settlements.Reader.ReadAsync(Token));
            Assert.NotNull(handler);
            Assert.Same(message, handler.Message);
            Assert.Equal("order-42", handler.Message.Key);
            Assert.Equal("billing", handler.Subscription);
            Assert.Equal(SubscriptionType.Shared, handler.Mode);
            Assert.Same(order, Assert.Single(handler.Received));
            Assert.True(handler.TokenMatches);
            Assert.True(handler.Disposed);
            Assert.Throws<InvalidOperationException>(() => handler.Context.Message);
        });
    }

    [Fact]
    public async Task EventHandlersShareOneScopeAndFinishInOrderBeforeAck()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> calls = [];
        List<PulsarFastEndpointsContext<Order>> scopes = [];
        AddEventHandler(async (current, order, token) =>
        {
            scopes.Add(current);
            calls.Add(order.Id);
            started.SetResult();
            await finish.Task.WaitAsync(token);
            calls.Add(2);
        });
        AddEventHandler((current, _, _) =>
        {
            scopes.Add(current);
            calls.Add(3);
            return Task.CompletedTask;
        });
        Enqueue(new Order(1), MessageId.Latest);
        await RunAsync<PulsarFastEndpointsEventConsumer<Order>>(async () =>
        {
            await started.Task.WaitAsync(Token);
            Assert.Equal([1], calls);
            Assert.False(_settlements.Reader.TryPeek(out _));
            finish.SetResult();
            Assert.Equal((MessageId.Latest, true), await _settlements.Reader.ReadAsync(Token));
            Assert.Equal([1, 2, 3], calls);
            Assert.Same(scopes[0], scopes[1]);
            Assert.Throws<InvalidOperationException>(() => scopes[0].Subscription);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task InvalidCommandHandlerCountRequestsRedeliveryWithoutExecution(int count)
    {
        var calls = 0;
        for (var i = 0; i < count; i++)
        {
            var handler = new Mock<ICommandHandler<Order>>();
            handler.Setup(h => h.ExecuteAsync(It.IsAny<Order>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls++).Returns(Task.CompletedTask);
            _services.AddScoped(_ => handler.Object);
        }

        await AssertRedeliveredAsync<PulsarFastEndpointsCommandConsumer<Order>>();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MissingEventHandlersRequestRedelivery() =>
        await AssertRedeliveredAsync<PulsarFastEndpointsEventConsumer<Order>>();

    [Fact]
    public async Task SynchronousCommandFailureRequestsRedelivery()
    {
        var handler = new Mock<ICommandHandler<Order>>();
        handler.Setup(h => h.ExecuteAsync(It.IsAny<Order>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("Command failed"));
        _services.AddScoped(_ => handler.Object);
        await AssertRedeliveredAsync<PulsarFastEndpointsCommandConsumer<Order>>();
        handler.Verify(h => h.ExecuteAsync(It.IsAny<Order>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AsyncEventFailureStopsSubsequentHandlersAndClearsContext()
    {
        PulsarFastEndpointsContext<Order>? captured = null;
        var skipped = true;
        AddEventHandler(async (current, _, _) =>
        {
            captured = current;
            await Task.Yield();
            throw new InvalidOperationException("Event failed");
        });
        AddEventHandler((_, _, _) =>
        {
            skipped = false;
            return Task.CompletedTask;
        });
        await AssertRedeliveredAsync<PulsarFastEndpointsEventConsumer<Order>>();
        Assert.True(skipped);
        Assert.NotNull(captured);
        Assert.Throws<InvalidOperationException>(() => captured.Message);
    }

    [Fact]
    public async Task HostShutdownCancelsHandlerAndDoesNotSettle()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PulsarFastEndpointsContext<Order>? captured = null;
        CancellationToken received = default;
        AddEventHandler(async (current, _, token) =>
        {
            captured = current;
            received = token;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        Enqueue(new Order(1), MessageId.Latest);
        await RunAsync<PulsarFastEndpointsEventConsumer<Order>>(() => started.Task.WaitAsync(Token));
        Assert.True(received.IsCancellationRequested);
        Assert.NotNull(captured);
        Assert.Throws<InvalidOperationException>(() => captured.CancellationToken);
    }

    [Fact]
    public async Task AdaptiveSharedSubscriptionIsolatesOverlappingDeliveries()
    {
        var bothRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var scopes = new PulsarFastEndpointsContext<Order>[2];
        AddEventHandler(async (current, order, token) =>
        {
            scopes[order.Id] = current;
            if (Interlocked.Increment(ref calls) == 2)
            {
                bothRunning.SetResult();
            }

            await bothRunning.Task.WaitAsync(token);
            Assert.Equal($"order-{order.Id}", current.Message.Key);
        });
        Enqueue(new Order(0), MessageId.Earliest);
        Enqueue(new Order(1), MessageId.Latest);
        await RunAsync<PulsarFastEndpointsEventConsumer<Order>>(async () =>
        {
            var results = new[] { await _settlements.Reader.ReadAsync(Token), await _settlements.Reader.ReadAsync(Token) };
            Assert.Contains((MessageId.Earliest, true), results);
            Assert.Contains((MessageId.Latest, true), results);
            Assert.NotSame(scopes[0], scopes[1]);
        }, adaptive: true);
    }

    public void Dispose() => _timeout.Dispose();

    private void AddEventHandler(Func<PulsarFastEndpointsContext<Order>, Order, CancellationToken, Task> handle) =>
        _services.AddScoped<IEventHandler<Order>>(sp => new EventHandler(sp.GetRequiredService<PulsarFastEndpointsContext<Order>>(), handle));

    private async Task AssertRedeliveredAsync<TConsumer>() where TConsumer : class, IPulsarConsumer<Order>
    {
        Enqueue(new Order(1), MessageId.Latest);
        await RunAsync<TConsumer>(async () => Assert.Equal((MessageId.Latest, false), await _settlements.Reader.ReadAsync(Token)));
    }

    private IMessage<Order> Enqueue(Order order, MessageId id)
    {
        var message = new Mock<IMessage<Order>>();
        message.SetupGet(m => m.MessageId).Returns(id);
        message.SetupGet(m => m.Key).Returns($"order-{order.Id}");
        message.SetupGet(m => m.Properties).Returns(new Dictionary<string, string>());
        message.Setup(m => m.Value()).Returns(order);
        _messages.Writer.TryWrite(message.Object);
        return message.Object;
    }

    private async Task RunAsync<TConsumer>(Func<Task> check, bool adaptive = false) where TConsumer : class, IPulsarConsumer<Order>
    {
        var consumer = new Mock<DotPulsar.Abstractions.IConsumer<Order>>();
        consumer.SetupGet(c => c.SubscriptionType).Returns(SubscriptionType.Shared);
        consumer.SetupGet(c => c.SubscriptionName).Returns("billing");
        consumer.Setup(c => c.Receive(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => _messages.Reader.ReadAsync(token));
        consumer.Setup(c => c.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()))
            .Callback((MessageId id, CancellationToken _) => _settlements.Writer.TryWrite((id, true)));
        consumer.Setup(c => c.RedeliverUnacknowledgedMessages(It.IsAny<IEnumerable<MessageId>>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<MessageId> ids, CancellationToken _) => _settlements.Writer.TryWrite((ids.Single(), false)));
        var client = new Mock<IPulsarClient>();
        client.Setup(c => c.CreateConsumer(It.IsAny<ConsumerOptions<Order>>())).Returns(consumer.Object);
        _services.AddMaomiPulsar("events", options =>
        {
            if (adaptive)
            {
                options.SubscribeAdaptive<Order, TConsumer>("orders", "billing", Schema.Json<Order>(), 2, new PulsarAutoTuneOptions(), failureDelay: TimeSpan.Zero);
            }
            else
            {
                options.Subscribe<Order, TConsumer>("orders", "billing", Schema.Json<Order>(), failureDelay: TimeSpan.Zero);
            }
        });
        _services.AddKeyedSingleton("events", client.Object);
        await using var provider = _services.BuildServiceProvider(validateScopes: true);
        var host = Assert.Single(provider.GetServices<IHostedService>());
        await host.StartAsync(Token);
        try
        {
            await check();
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.False(_settlements.Reader.TryPeek(out _));
    }

    public sealed record Order(int Id) : ICommand, IEvent;

    private sealed class CommandHandler(PulsarFastEndpointsContext<Order> current) : ICommandHandler<Order>, IDisposable
    {
        public PulsarFastEndpointsContext<Order> Context { get; } = current;
        public IMessage<Order> Message { get; } = current.Message;
        public string Subscription { get; } = current.Subscription;
        public SubscriptionType Mode { get; } = current.SubscriptionType;
        public List<Order> Received { get; } = [];
        public bool Disposed { get; private set; }
        public bool TokenMatches { get; private set; }

        public Task ExecuteAsync(Order command, CancellationToken ct)
        {
            TokenMatches = ct.CanBeCanceled && ct == Context.CancellationToken;
            Received.Add(command);
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class EventHandler(
        PulsarFastEndpointsContext<Order> current,
        Func<PulsarFastEndpointsContext<Order>, Order, CancellationToken, Task> handle) : IEventHandler<Order>
    {
        public Task HandleAsync(Order notification, CancellationToken ct) => handle(current, notification, ct);
    }
}
