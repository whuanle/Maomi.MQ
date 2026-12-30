// <copyright file="PulsarTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics.Metrics;
using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Connection;
using Maomi.MQ.Pulsar.Hosts;
using Maomi.MQ.Pulsar.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Consumer = DotPulsar.Abstractions.IConsumer<string>;

namespace Maomi.MQ.Pulsar.UnitTests;

public sealed class PulsarTests
{
    private readonly Mock<Consumer> _consumer = new();
    private readonly Mock<IMessage<string>> _message = new();
    private readonly MessageId _id = MessageId.Latest;

    public PulsarTests()
    {
        _consumer.SetupGet(x => x.SubscriptionType).Returns(SubscriptionType.Shared);
        _message.SetupGet(x => x.Properties).Returns(new Dictionary<string, string>());
        _message.SetupGet(x => x.MessageId).Returns(_id);
    }

    [Fact]
    public async Task ProducerInstancesAreBoundedByAliasAndConnection()
    {
        var options = new PulsarOptions();
        options.Producer("one", "events", Schema.String, o => o.MaxPendingMessages = 123);
        options.Producer("two", "events", Schema.String, o => o.MaxPendingMessages = 456);
        var client = new Mock<IPulsarClient>();
        var native = new Mock<IProducer<string>>();
        client.Setup(c => c.CreateProducer(It.IsAny<ProducerOptions<string>>())).Returns(native.Object);
        await using var first = new PulsarConnection(client.Object, options.Producers);
        await using var second = new PulsarConnection(client.Object, options.Producers);
        var producers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => first.GetProducer<string>("one"))));
        Assert.All(producers, p => Assert.Same(producers[0], p));
        Assert.NotSame(producers[0], first.GetProducer<string>("two"));
        Assert.NotSame(producers[0], second.GetProducer<string>("one"));
        Assert.Throws<KeyNotFoundException>(() => first.GetProducer<string>("unknown"));
        Assert.Throws<InvalidOperationException>(() => first.GetProducer<int>("one"));
        client.Verify(x => x.CreateProducer(It.Is<ProducerOptions<string>>(o => o.MaxPendingMessages == 123)), Times.Exactly(2));
        client.Verify(x => x.CreateProducer(It.Is<ProducerOptions<string>>(o => o.MaxPendingMessages == 456)), Times.Once);
        await first.DisposeAsync();
        native.Verify(p => p.DisposeAsync(), Times.Exactly(2));
        Assert.Throws<ObjectDisposedException>(() => first.GetProducer<string>("one"));
    }

    [Fact]
    public void RegistrationRejectsDuplicatesAndZeroPendingQueue()
    {
        var services = new ServiceCollection();
        services.AddMaomiPulsar("events", _ => { });
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiPulsar("events", _ => { }));
        var options = new PulsarOptions();
        options.Producer("orders", "one", Schema.String);
        Assert.Throws<InvalidOperationException>(() => options.Producer("orders", "two", Schema.ByteArray));
        Assert.Throws<ArgumentException>(() => options.Producer("test", "two", Schema.String, o => o.MaxPendingMessages = 0));
    }

    [Fact]
    public async Task BrokerReceivesNativeValueMetadataAndMetricsWithoutTraceListener()
    {
        var count = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Maomi.MQ.Pulsar" && instrument.Name == "maomi.mq.pulsar.messages")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "messaging.operation.name" && Equals(tag.Value, "send"))
                {
                    Assert.Equal(2, tags.Length);
                    Interlocked.Add(ref count, value);
                }
            }
        });
        listener.Start();
        var metadata = new MessageMetadata { Key = "test", ["tenant"] = "east" };
        var native = new Mock<IProducer<int>>();
        native.Setup(x => x.Send(metadata, 42, default)).ReturnsAsync(_id);
        var producer = new PulsarProducer<int>(native.Object, "topic");
        Assert.Same(_id, await producer.SendAsync(42, metadata));
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(SubscriptionType.Shared)]
    [InlineData(SubscriptionType.KeyShared)]
    public async Task SharedRejectsCumulativeAndLimitsRedeliveryToOneId(SubscriptionType mode)
    {
        _consumer.SetupGet(x => x.SubscriptionType).Returns(mode);
        var context = new PulsarConsumeContext<string>(_consumer.Object, _message.Object, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.AcknowledgeCumulativeAsync());
        await context.RedeliverAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.AcknowledgeAsync());
        VerifyRedelivery();
        VerifyNoAck();
    }

    [Theory]
    [InlineData(SubscriptionType.Exclusive)]
    [InlineData(SubscriptionType.Failover)]
    public async Task OrderedSubscriptionsSupportCumulativeAndFullRedelivery(SubscriptionType mode)
    {
        _consumer.SetupGet(x => x.SubscriptionType).Returns(mode);
        await new PulsarConsumeContext<string>(_consumer.Object, _message.Object, default).AcknowledgeCumulativeAsync();
        await new PulsarConsumeContext<string>(_consumer.Object, _message.Object, default).RedeliverAsync();
        _consumer.Verify(x => x.AcknowledgeCumulative(_id, default), Times.Once);
        _consumer.Verify(x => x.RedeliverUnacknowledgedMessages(default(CancellationToken)), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulHandlerAcknowledgesExactlyOnce(bool manual)
    {
        await Dispatch(context => manual ? context.AcknowledgeAsync() : Task.CompletedTask);
        _consumer.Verify(x => x.Acknowledge(_id, default), Times.Once);
    }

    [Fact]
    public async Task MissingManualAcknowledgementRequestsRedelivery()
    {
        await Dispatch(_ => Task.CompletedTask, auto: false);
        VerifyRedelivery();
        VerifyNoAck();
    }

    [Fact]
    public async Task FailedHandlerDoesNotConfirmMessage()
    {
        await Dispatch(_ => throw new FormatException());
        VerifyRedelivery();
        VerifyNoAck();
    }

    [Fact]
    public async Task FailedExplicitAcknowledgementIsNotRetriedOrReversed()
    {
        _consumer.Setup(x => x.Acknowledge(_id, default)).ThrowsAsync(new IOException());
        await Assert.ThrowsAsync<IOException>(() => Dispatch(context => context.AcknowledgeAsync()));
        _consumer.Verify(x => x.Acknowledge(_id, default), Times.Once);
        _consumer.Verify(x => x.RedeliverUnacknowledgedMessages(It.IsAny<IEnumerable<MessageId>>(), default), Times.Never);
    }

    [Fact]
    public async Task CancellationDuringHandlingSuppressesConfirmation()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Dispatch(context =>
        {
            stop.Cancel();
            return Task.CompletedTask;
        }, token: stop.Token));
        VerifyNoAck();
    }

    private void VerifyNoAck()
    {
        _consumer.Verify(x => x.Acknowledge(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Never);
        _consumer.Verify(x => x.AcknowledgeCumulative(It.IsAny<MessageId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void VerifyRedelivery() => _consumer.Verify(
        x => x.RedeliverUnacknowledgedMessages(It.Is<IEnumerable<MessageId>>(ids => ids.Single().Equals(_id)), default), Times.Once);

    private async Task Dispatch(Func<PulsarConsumeContext<string>, Task> callback, bool auto = true, CancellationToken token = default)
    {
        await using var services = new ServiceCollection().AddScoped(_ => new Handler(callback)).BuildServiceProvider();
        using var service = new PulsarConsumerService<string, Handler>(
            services.GetRequiredService<IServiceScopeFactory>(), Mock.Of<IPulsarClient>(),
            new ConsumerOptions<string>("sub", "topic", Schema.String), auto, TimeSpan.Zero,
            NullLogger<PulsarConsumerService<string, Handler>>.Instance);
        await service.ProcessAsync(_consumer.Object, _message.Object, token);
    }

    private sealed class Handler(Func<PulsarConsumeContext<string>, Task> callback) : IPulsarConsumer<string>
    {
        public Task ConsumeAsync(PulsarConsumeContext<string> context) => callback(context);
    }
}
