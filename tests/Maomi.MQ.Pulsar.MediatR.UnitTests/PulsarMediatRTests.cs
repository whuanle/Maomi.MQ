// <copyright file="PulsarMediatRTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using MediatR;
using MediatR.Registration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Maomi.MQ.Pulsar.MediatR.UnitTests;

public sealed class PulsarMediatRTests : IDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly ServiceCollection _services = new();
    private readonly Channel<MessageId> _acks = Channel.CreateUnbounded<MessageId>();
    private readonly Channel<MessageId> _retries = Channel.CreateUnbounded<MessageId>();

    private CancellationToken Token => _timeout.Token;

    [Fact]
    public async Task CommandIsDecodedOnceAndAcknowledgedAfterScopeDisposal()
    {
        var started = new TaskCompletionSource<Command>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int created = 0, disposed = 0;
        _services.AddScoped<IRequestHandler<Command>>(_ =>
        {
            Interlocked.Increment(ref created);
            return new CommandHandler(async (command, token) =>
            {
                started.TrySetResult(command);
                await gate.Task.WaitAsync(token);
            }, () => Interlocked.Increment(ref disposed));
        });

        await Run<Command, PulsarCommandConsumer<Command>>(async messages =>
        {
            var first = new Command();
            var message = Message(first, MessageId.Earliest);
            messages.TryWrite(message.Object);
            Assert.Same(first, await started.Task.WaitAsync(Token));
            Assert.False(_acks.Reader.TryPeek(out _));
            Assert.Equal(0, Volatile.Read(ref disposed));
            gate.SetResult();
            Assert.Equal(MessageId.Earliest, await _acks.Reader.ReadAsync(Token));
            Assert.Equal(1, Volatile.Read(ref disposed));
            message.Verify(m => m.Value(), Times.Once);
            messages.TryWrite(Message(new Command(), MessageId.Latest).Object);
            Assert.Equal(MessageId.Latest, await _acks.Reader.ReadAsync(Token));
            Assert.Equal(2, Volatile.Read(ref created));
            Assert.Equal(2, Volatile.Read(ref disposed));
        });
        Assert.False(_retries.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task FailedNotificationAfterAnotherHandlerSucceedsRequestsRedelivery()
    {
        var notification = new Notification();
        var completed = new List<Notification>();
        _services.AddScoped<INotificationHandler<Notification>>(_ => new Handler<Notification>((value, _) =>
        {
            completed.Add(value);
            return Task.CompletedTask;
        }));
        var failing = new Mock<INotificationHandler<Notification>>();
        failing.Setup(h => h.Handle(notification, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Failed notification"));
        _services.AddScoped(_ => failing.Object);

        await Run<Notification, PulsarNotificationConsumer<Notification>>(async messages =>
        {
            messages.TryWrite(Message(notification, MessageId.Earliest).Object);
            Assert.Equal(MessageId.Earliest, await _retries.Reader.ReadAsync(Token));
        });
        Assert.Same(notification, Assert.Single(completed));
        failing.Verify(h => h.Handle(notification, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(_acks.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task ContextCommandPreservesNativeMessageAndSubscription()
    {
        var received = new TaskCompletionSource<(PulsarRequest<string>, CancellationToken)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<IRequestHandler<PulsarRequest<string>>>();
        handler.Setup(h => h.Handle(It.IsAny<PulsarRequest<string>>(), It.IsAny<CancellationToken>()))
            .Callback<PulsarRequest<string>, CancellationToken>((request, token) => received.TrySetResult((request, token)))
            .Returns(Task.CompletedTask);
        _services.AddScoped(_ => handler.Object);

        await Run<string, PulsarContextCommandConsumer<string>>(async messages =>
        {
            var message = Message("created", MessageId.Latest);
            messages.TryWrite(message.Object);
            var (request, token) = await received.Task.WaitAsync(Token);
            Assert.Same(message.Object, request.Message);
            Assert.Equal("billing", request.Subscription);
            Assert.Equal(SubscriptionType.Shared, request.SubscriptionType);
            Assert.True(token.CanBeCanceled);
            Assert.Equal(token, request.CancellationToken);
            message.Verify(m => m.Value(), Times.Never);
            Assert.Equal(MessageId.Latest, await _acks.Reader.ReadAsync(Token));
        });
    }

    [Fact]
    public async Task AdaptiveSubscriptionCancelsContextNotificationWithoutAckOrRedelivery()
    {
        var started = new TaskCompletionSource<(PulsarNotification<string>, CancellationToken)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _services.AddScoped<INotificationHandler<PulsarNotification<string>>>(_ =>
            new Handler<PulsarNotification<string>>(async (notification, token) =>
            {
                started.TrySetResult((notification, token));
                await Task.Delay(Timeout.Infinite, token);
            }));

        await Run<string, PulsarContextNotificationConsumer<string>>(async messages =>
        {
            var message = Message("created", MessageId.Earliest);
            messages.TryWrite(message.Object);
            var (notification, token) = await started.Task.WaitAsync(Token);
            Assert.Same(message.Object, notification.Message);
            Assert.Equal(notification.CancellationToken, token);
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
        }, adaptive: true);

        Assert.True((await started.Task).Item2.IsCancellationRequested);
        Assert.False(_acks.Reader.TryPeek(out _));
        Assert.False(_retries.Reader.TryPeek(out _));
    }

    public void Dispose() => _timeout.Dispose();

    private static Mock<IMessage<T>> Message<T>(T value, MessageId id)
    {
        var message = new Mock<IMessage<T>>();
        message.SetupGet(m => m.MessageId).Returns(id);
        message.SetupGet(m => m.Properties).Returns(new Dictionary<string, string>());
        message.Setup(m => m.Value()).Returns(value);
        return message;
    }

    private async Task Run<T, TConsumer>(Func<ChannelWriter<IMessage<T>>, Task> exercise, bool adaptive = false)
        where TConsumer : class, IPulsarConsumer<T>
    {
        var messages = Channel.CreateUnbounded<IMessage<T>>();
        var client = new Mock<IPulsarClient>();
        var consumer = new Mock<DotPulsar.Abstractions.IConsumer<T>>();
        client.Setup(c => c.CreateConsumer(It.IsAny<ConsumerOptions<T>>())).Returns(consumer.Object);
        consumer.SetupGet(c => c.SubscriptionType).Returns(SubscriptionType.Shared);
        consumer.SetupGet(c => c.SubscriptionName).Returns("billing");
        consumer.Setup(c => c.Receive(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => messages.Reader.ReadAsync(token));
        consumer.Setup(c => c.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()))
            .Callback<MessageId, CancellationToken>((id, _) => _acks.Writer.TryWrite(id));
        consumer.Setup(c => c.RedeliverUnacknowledgedMessages(It.IsAny<IEnumerable<MessageId>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<MessageId>, CancellationToken>((ids, _) => _retries.Writer.TryWrite(ids.Single()));

        _services.AddLogging();
        ServiceRegistrar.AddRequiredServices(_services, new MediatRServiceConfiguration());
        _services.AddMaomiPulsar("events", options =>
        {
            var schema = Mock.Of<ISchema<T>>();
            if (adaptive)
            {
                options.SubscribeAdaptive<T, TConsumer>("orders", "billing", schema, 2, new PulsarAutoTuneOptions());
            }
            else
            {
                options.Subscribe<T, TConsumer>("orders", "billing", schema, failureDelay: TimeSpan.Zero);
            }
        });
        _services.AddKeyedSingleton("events", client.Object);
        await using var provider = _services.BuildServiceProvider(validateScopes: true);
        var host = provider.GetRequiredService<IHostedService>();
        await host.StartAsync(Token);
        try
        {
            await exercise(messages.Writer);
        }
        finally
        {
            await host.StopAsync(Token);
        }
    }

    public sealed record Command : IRequest;

    public sealed record Notification : INotification;

    private sealed class CommandHandler(Func<Command, CancellationToken, Task> handle, Action onDispose) : IRequestHandler<Command>, IDisposable
    {
        public Task Handle(Command request, CancellationToken cancellationToken) => handle(request, cancellationToken);

        public void Dispose() => onDispose();
    }

    private sealed class Handler<T>(Func<T, CancellationToken, Task> handle) : INotificationHandler<T>
        where T : INotification
    {
        public Task Handle(T notification, CancellationToken cancellationToken) => handle(notification, cancellationToken);
    }
}
