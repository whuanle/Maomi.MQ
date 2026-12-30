using Maomi.MQ;
using Maomi.MQ.Consumer;
using Maomi.MQ.Default;
using Maomi.MQ.Diagnostics;
using Maomi.MQ.Hosts;
using Maomi.MQ.RabbitMQ.UnitTests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Paramore.Fences;
using Paramore.Fences.Retry;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Maomi.MQ.RabbitMQ.UnitTests.Hosts;

public class MessageConsumerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettlementFailureDoesNotRetryBusinessCodeOrSendAnotherSettlement(bool ack)
    {
        var provider = CreateServiceProvider(new FixedRetryPolicyFactory(2), [new FakeMessageSerializer("application/json")]);
        var delivery = CreateEventArgs(ack ? "application/json" : "unknown", new TestMessage());
        var channel = CreateAckNackChannel();
        var failure = new IOException("connection lost during settlement");
        if (ack)
        {
            channel.Setup(c => c.BasicAckAsync(1, false, default)).ThrowsAsync(failure);
        }
        else
        {
            channel.Setup(c => c.BasicNackAsync(1, false, false, default)).ThrowsAsync(failure);
        }

        var calls = new List<string>();
        var handler = new DelegateConsumer(
            (_, _) => { calls.Add("execute"); return Task.CompletedTask; },
            (_, _, _, _) => { calls.Add("retry"); return Task.CompletedTask; },
            (_, _, _) => { calls.Add("fallback"); return Task.FromResult(ConsumerState.NackAndNoRequeue); });
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("orders", true), _ => handler);
        var error = await Assert.ThrowsAsync<IOException>(() => consumer.ConsumerAsync(channel.Object, delivery));

        Assert.Same(failure, error);
        Assert.Single(channel.Invocations);
        Assert.Equal(ack ? "execute" : "fallback", Assert.Single(calls));
    }

    [Theory]
    [InlineData("null", typeof(ArgumentNullException))]
    [InlineData("{invalid", typeof(System.Text.Json.JsonException))]
    public async Task InvalidJsonGoesDirectlyToFallbackWithoutCreatingRetryPolicy(string body, Type errorType)
    {
        var policies = new Mock<IRetryPolicyFactory>(MockBehavior.Strict);
        var provider = CreateServiceProvider(policies.Object, [new FakeMessageSerializer("application/json")]);
        var channel = CreateAckNackChannel();
        var properties = new BasicProperties { MessageId = "bad", ContentType = "APPLICATION/JSON" };
        var delivery = new BasicDeliverEventArgs("tag", 72, false, "", "orders", properties,
            System.Text.Encoding.UTF8.GetBytes(body), default);
        var failures = new List<(string Id, TestMessage? Body, Exception? Error)>();
        var handler = new DelegateConsumer(
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => throw new InvalidOperationException(),
            (header, message, error) =>
            {
                failures.Add((header.Id, message, error));
                return Task.FromResult(ConsumerState.NackAndNoRequeue);
            });
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("orders", true), _ => handler);
        await consumer.ConsumerAsync(channel.Object, delivery);

        var failure = Assert.Single(failures);
        Assert.Equal("bad", failure.Id);
        Assert.Null(failure.Body);
        Assert.IsAssignableFrom(errorType, failure.Error);
        policies.VerifyNoOtherCalls();
        channel.Verify(c => c.BasicNackAsync(72, false, false, default), Times.Once);
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OverlappingDeliveriesSharingOneRetryPolicyKeepIndependentAttemptsAndIds()
    {
        var provider = CreateServiceProvider(new FixedRetryPolicyFactory(1), [new FakeMessageSerializer("application/json")]);
        var channel = CreateAckNackChannel();
        var firstAttempts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;

        async Task Deliver(int value)
        {
            var delivery = CreateEventArgs("application/json", new TestMessage { Value = value }, (ulong)value);
            var calls = 0;
            var failures = new List<(string Id, int Value, int Attempt)>();
            var handler = new DelegateConsumer(async (_, _) =>
            {
                if (++calls == 1)
                {
                    if (Interlocked.Increment(ref arrivals) == 2)
                    {
                        firstAttempts.SetResult();
                    }

                    await firstAttempts.Task;
                    throw new IOException();
                }
            }, (header, _, count, message) =>
            {
                failures.Add((header.Id, message.Value, count));
                return Task.CompletedTask;
            }, (_, _, _) => Task.FromResult(ConsumerState.Nack));
            var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("orders"), _ => handler);
            await consumer.ConsumerAsync(channel.Object, delivery);
            Assert.Equal(2, calls);
            Assert.Equal((delivery.BasicProperties.MessageId!, value, 1), Assert.Single(failures));
        }

        await Task.WhenAll(Deliver(1), Deliver(2)).WaitAsync(TimeSpan.FromSeconds(5));
        channel.Verify(c => c.BasicAckAsync(1, false, default), Times.Once);
        channel.Verify(c => c.BasicAckAsync(2, false, default), Times.Once);
        channel.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("application/json", "Application/Json", "APPLICATION/JSON")]
    [InlineData("Application/Json", "application/json", "application/json")]
    [InlineData("application/json", "application/json", "Application/Json")]
    public async Task ConsumerAsync_DuplicateContentTypes_ShouldUseFirstSerializerIgnoringCase(
        string firstType, string secondType, string deliveryType)
    {
        var second = new Mock<IMessageSerializer>(MockBehavior.Strict);
        second.SetupGet(x => x.ContentType).Returns(secondType);
        var provider = CreateServiceProvider(
            new FixedRetryPolicyFactory(0),
            [new FakeMessageSerializer(firstType), second.Object]);
        var channel = CreateAckNackChannel();
        var received = new List<int>();
        var handler = new DelegateConsumer(
            execute: (_, message) =>
            {
                received.Add(message.Value);
                return Task.CompletedTask;
            },
            faild: (_, _, _, _) => Task.CompletedTask,
            fallback: (_, _, _) => Task.FromResult(ConsumerState.Nack));
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("queue-a"), _ => handler);
        var delivery = CreateEventArgs(deliveryType, new TestMessage { Value = 42 });

        await consumer.ConsumerAsync(channel.Object, delivery);

        Assert.Equal(42, Assert.Single(received));
        channel.Verify(x => x.BasicAckAsync(delivery.DeliveryTag, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConsumerAsync_WhenConsumerInstanceIsMissing_ShouldNotifyBreakdownAndThrow()
    {
        var breakdown = new Mock<IBreakdown>(MockBehavior.Strict);
        breakdown
            .Setup(x => x.NotFoundConsumerAsync("queue-a", typeof(TestMessage), typeof(IConsumer<TestMessage>)))
            .Returns(Task.CompletedTask);

        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")],
            breakdown: breakdown.Object);

        var channel = CreateAckNackChannel();
        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a"),
            _ => new object());

        var eventArgs = CreateEventArgs("application/json", new TestMessage { Value = 1 });

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() => consumer.ConsumerAsync(channel.Object, eventArgs));

        Assert.Equal("consumer", ex.ParamName);
        breakdown.VerifyAll();
        channel.Verify(
            x => x.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        channel.Verify(
            x => x.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConsumerAsync_WhenFallbackReturnsAck_ShouldAckMessage()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var consumerInstance = new DelegateConsumer(
            execute: (_, _) => Task.CompletedTask,
            faild: (_, _, _, _) => Task.CompletedTask,
            fallback: (_, _, _) => Task.FromResult(ConsumerState.Ack));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a", retryFaildRequeue: false),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "application/xml", body: new TestMessage { Value = 1 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        channel.Verify(
            x => x.BasicAckAsync(eventArgs.DeliveryTag, false, It.IsAny<CancellationToken>()),
            Times.Once);
        channel.Verify(
            x => x.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConsumerAsync_WhenFallbackReturnsNack_ShouldUseRetryFaildRequeueFlag()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var consumerInstance = new DelegateConsumer(
            execute: (_, _) => Task.CompletedTask,
            faild: (_, _, _, _) => Task.CompletedTask,
            fallback: (_, _, _) => Task.FromResult(ConsumerState.Nack));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a", retryFaildRequeue: true),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "unsupported/type", body: new TestMessage { Value = 2 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        channel.Verify(
            x => x.BasicNackAsync(eventArgs.DeliveryTag, false, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConsumerAsync_WhenFallbackReturnsNackAndNoRequeue_ShouldNackWithoutRequeue()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var consumerInstance = new DelegateConsumer(
            execute: (_, _) => Task.CompletedTask,
            faild: (_, _, _, _) => Task.CompletedTask,
            fallback: (_, _, _) => Task.FromResult(ConsumerState.NackAndNoRequeue));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a", retryFaildRequeue: true),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "unsupported/type", body: new TestMessage { Value = 3 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        channel.Verify(
            x => x.BasicNackAsync(eventArgs.DeliveryTag, false, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConsumerAsync_WhenExecuteFailsThenRetrySucceeds_ShouldAckAndCallFaildOnce()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(1),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var executeCount = 0;
        var faildCount = 0;

        var consumerInstance = new DelegateConsumer(
            execute: (_, _) =>
            {
                executeCount++;
                if (executeCount == 1)
                {
                    throw new InvalidOperationException("first execute failed");
                }

                return Task.CompletedTask;
            },
            faild: (_, _, _, _) =>
            {
                faildCount++;
                return Task.CompletedTask;
            },
            fallback: (_, _, _) => Task.FromResult(ConsumerState.Ack));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a"),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "application/json", body: new TestMessage { Value = 4 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        Assert.Equal(2, executeCount);
        Assert.Equal(1, faildCount);
        channel.Verify(
            x => x.BasicAckAsync(eventArgs.DeliveryTag, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConsumerAsync_WhenRetriesAreExhausted_ShouldFallbackOnceAndRespectExplicitRequeue()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(2),
            messageSerializers: [new FakeMessageSerializer("application/json")]);
        var channel = CreateAckNackChannel();
        var attempts = new List<int>();
        var fallbacks = new List<(TestMessage? Body, Exception? Error)>();
        var instance = new DelegateConsumer(
            execute: async (_, _) =>
            {
                await Task.Yield();
                throw new InvalidOperationException("execute failed");
            },
            faild: (_, _, attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.CompletedTask;
            },
            fallback: (_, body, error) =>
            {
                fallbacks.Add((body, error));
                return Task.FromResult(ConsumerState.NackAndRequeue);
            });
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("queue-a"), _ => instance);
        var delivery = CreateEventArgs("application/json", new TestMessage { Value = 7 });

        await consumer.ConsumerAsync(channel.Object, delivery);

        Assert.Equal(new[] { 1, 2, 3 }, attempts);
        var fallback = Assert.Single(fallbacks);
        Assert.Equal(7, fallback.Body?.Value);
        Assert.Null(fallback.Error);
        channel.Verify(x => x.BasicNackAsync(delivery.DeliveryTag, false, true, It.IsAny<CancellationToken>()), Times.Once);
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConsumerAsync_WhenPolicyCreationFails_ShouldPropagateWithoutFallbackOrAcknowledgement()
    {
        var delivery = CreateEventArgs("application/json", new TestMessage());
        var failure = new InvalidOperationException("policy unavailable");
        var factory = new Mock<IRetryPolicyFactory>(MockBehavior.Strict);
        factory.Setup(x => x.CreatePolicy("queue-a", delivery.BasicProperties.MessageId!)).ThrowsAsync(failure);
        var provider = CreateServiceProvider(factory.Object, [new FakeMessageSerializer("application/json")]);
        var instance = new DelegateConsumer(
            execute: (_, _) => throw new InvalidOperationException("unexpected execution"),
            faild: (_, _, _, _) => throw new InvalidOperationException("unexpected retry"),
            fallback: (_, _, _) => throw new InvalidOperationException("unexpected fallback"));
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("queue-a"), _ => instance);
        var channel = CreateAckNackChannel();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConsumerAsync(channel.Object, delivery));

        Assert.Same(failure, error);
        factory.VerifyAll();
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConsumerAsync_WhenPolicyIsNull_ShouldThrowWithoutExecutionFallbackOrAcknowledgement()
    {
        var delivery = CreateEventArgs("application/json", new TestMessage());
        var factory = new Mock<IRetryPolicyFactory>(MockBehavior.Strict);
        factory.Setup(x => x.CreatePolicy("queue-a", delivery.BasicProperties.MessageId!))
            .ReturnsAsync((AsyncRetryPolicy)null!);
        var provider = CreateServiceProvider(factory.Object, [new FakeMessageSerializer("application/json")]);
        var callbacks = new List<string>();
        var handler = new DelegateConsumer(
            execute: (_, _) =>
            {
                callbacks.Add("execute");
                return Task.CompletedTask;
            },
            faild: (_, _, _, _) =>
            {
                callbacks.Add("faild");
                return Task.CompletedTask;
            },
            fallback: (_, _, _) =>
            {
                callbacks.Add("fallback");
                return Task.FromResult(ConsumerState.Ack);
            });
        var consumer = new MessageConsumer<TestMessage>(provider, CreateOptions("queue-a"), _ => handler);
        var channel = CreateAckNackChannel();

        var error = await Assert.ThrowsAsync<ArgumentNullException>(() => consumer.ConsumerAsync(channel.Object, delivery));

        Assert.Equal("innerPolicy", error.ParamName);
        factory.VerifyAll();
        Assert.Empty(callbacks);
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConsumerAsync_WhenFaildThrows_ShouldFallbackAndNack()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var consumerInstance = new DelegateConsumer(
            execute: (_, _) => throw new InvalidOperationException("execute failed"),
            faild: (_, _, _, _) => throw new InvalidOperationException("faild failed"),
            fallback: (_, _, _) => Task.FromResult(ConsumerState.NackAndRequeue));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a", retryFaildRequeue: false),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "application/json", body: new TestMessage { Value = 5 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        channel.Verify(
            x => x.BasicNackAsync(eventArgs.DeliveryTag, false, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConsumerAsync_WhenFallbackThrows_ShouldUseDefaultNackBranch()
    {
        var provider = CreateServiceProvider(
            retryFactory: new FixedRetryPolicyFactory(0),
            messageSerializers: [new FakeMessageSerializer("application/json")]);

        var channel = CreateAckNackChannel();
        var consumerInstance = new DelegateConsumer(
            execute: (_, _) => Task.CompletedTask,
            faild: (_, _, _, _) => Task.CompletedTask,
            fallback: (_, _, _) => throw new InvalidOperationException("fallback failed"));

        var consumer = new MessageConsumer<TestMessage>(
            provider,
            CreateOptions("queue-a", retryFaildRequeue: false),
            _ => consumerInstance);

        var eventArgs = CreateEventArgs(contentType: "unknown/format", body: new TestMessage { Value = 6 });

        await consumer.ConsumerAsync(channel.Object, eventArgs);

        channel.Verify(
            x => x.BasicNackAsync(eventArgs.DeliveryTag, false, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static IServiceProvider CreateServiceProvider(
        IRetryPolicyFactory retryFactory,
        IReadOnlyCollection<IMessageSerializer> messageSerializers,
        IBreakdown? breakdown = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new MqOptions
        {
            AppName = "ut-app",
            WorkId = 1,
            AutoQueueDeclare = true,
            ConnectionFactory = new Mock<IConnectionFactory>().Object,
            MessageSerializers = messageSerializers,
        });
        services.AddSingleton(retryFactory);
        services.AddSingleton<IIdProvider>(new DefaultIdProvider(1));
        services.AddSingleton(Mock.Of<IConsumerDiagnostics>());
        services.AddSingleton<IBreakdown>(breakdown ?? Mock.Of<IBreakdown>());
        services.AddSingleton<ServiceFactory>();
        return services.BuildServiceProvider();
    }

    private static ConsumerOptions CreateOptions(string queue, bool retryFaildRequeue = false)
    {
        return new ConsumerOptions
        {
            Queue = queue,
            AutoQueueDeclare = AutoQueueDeclare.Enable,
            RetryFaildRequeue = retryFaildRequeue,
            Qos = 5,
        };
    }

    private static Mock<IChannel> CreateAckNackChannel()
    {
        var channel = new Mock<IChannel>(MockBehavior.Strict);
        channel
            .Setup(x => x.BasicAckAsync(
                It.IsAny<ulong>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        channel
            .Setup(x => x.BasicNackAsync(
                It.IsAny<ulong>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        return channel;
    }

    private static BasicDeliverEventArgs CreateEventArgs(string contentType, TestMessage body, ulong deliveryTag = 1)
    {
        var properties = new BasicProperties
        {
            MessageId = Guid.NewGuid().ToString("N"),
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ContentType = contentType,
            Type = nameof(TestMessage),
            AppId = "ut-app",
        };

        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(body);
        return new BasicDeliverEventArgs(
            "ctag",
            deliveryTag,
            false,
            "ex",
            "route",
            properties,
            payload,
            CancellationToken.None);
    }

    private sealed class FixedRetryPolicyFactory : IRetryPolicyFactory
    {
        private readonly AsyncRetryPolicy _policy;

        public FixedRetryPolicyFactory(int retryCount)
        {
            _policy = Policy
                .Handle<Exception>()
                .RetryAsync(retryCount);
        }

        public Task<AsyncRetryPolicy> CreatePolicy(string queue, string id)
        {
            return Task.FromResult(_policy);
        }
    }

    private sealed class DelegateConsumer : IConsumer<TestMessage>
    {
        private readonly Func<MessageHeader, TestMessage, Task> _execute;
        private readonly Func<MessageHeader, Exception, int, TestMessage, Task> _faild;
        private readonly Func<MessageHeader, TestMessage?, Exception?, Task<ConsumerState>> _fallback;

        public DelegateConsumer(
            Func<MessageHeader, TestMessage, Task> execute,
            Func<MessageHeader, Exception, int, TestMessage, Task> faild,
            Func<MessageHeader, TestMessage?, Exception?, Task<ConsumerState>> fallback)
        {
            _execute = execute;
            _faild = faild;
            _fallback = fallback;
        }

        public Task ExecuteAsync(MessageHeader messageHeader, TestMessage message)
            => _execute(messageHeader, message);

        public Task FaildAsync(MessageHeader messageHeader, Exception ex, int retryCount, TestMessage message)
            => _faild(messageHeader, ex, retryCount, message);

        public Task<ConsumerState> FallbackAsync(MessageHeader messageHeader, TestMessage? message, Exception? ex)
            => _fallback(messageHeader, message, ex);
    }

    private sealed class TestMessage
    {
        public int Value { get; set; }
    }
}
