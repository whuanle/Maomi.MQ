using Maomi.MQ;
using Maomi.MQ.Diagnostics;
using Maomi.MQ.RabbitMQ.UnitTests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;

namespace Maomi.MQ.RabbitMQ.UnitTests.Publisher;

public class DefaultMessagePublisherTests
{
    [Fact]
    public async Task PublishAsync_ShouldPublishUsingDefaultChannel()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();

        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await publisher.PublishAsync("ex", "route", new MessageA { Value = 1 });

        harness.SharedChannelMock.Verify(x => x.BasicPublishAsync(
            "ex",
            "route",
            true,
            It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishChannelAsync_ShouldUseTheSameMetadataForDiagnosticsAndDelivery()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(provider);
        var properties = new BasicProperties { MessageId = "caller-id" };

        await publisher.PublishChannelAsync(harness.SharedChannelMock.Object, "ex", "route", new MessageA(), properties);

        var diagnostics = Mock.Get(provider.GetRequiredService<IPublisherDiagnostics>());
        var start = Assert.Single(diagnostics.Invocations, i => i.Method.Name == nameof(IPublisherDiagnostics.Start));
        var header = Assert.IsType<MessageHeader>(start.Arguments[0]);
        Assert.Equal("caller-id", header.Id);
        Assert.Equal(properties.MessageId, header.Id);
        Assert.Same(properties, header.Properties);
        Assert.Equal(harness.MqOptions.AppName, header.AppId);
        Assert.Equal(typeof(MessageA).FullName, header.Type);
        Assert.Equal("application/json", header.ContentType);
        Assert.Equal("ex", header.Exchange);
        Assert.Equal("route", header.RoutingKey);
        Assert.NotEqual(default, header.Timestamp);
        Assert.Equal(properties.Timestamp.UnixTime, header.Timestamp.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task PublishChannelAsync_RawBodyWithMissingId_ShouldOnlyFillDiagnosticsId()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(provider);
        var properties = new BasicProperties { MessageId = "property-id" };
        var header = new MessageHeader { Id = "", AppId = "original", Exchange = "source", RoutingKey = "key" };

        await publisher.PublishChannelAsync(harness.SharedChannelMock.Object, "ex", "route", header, [1], properties);

        var diagnostics = Mock.Get(provider.GetRequiredService<IPublisherDiagnostics>());
        var start = Assert.Single(diagnostics.Invocations, i => i.Method.Name == nameof(IPublisherDiagnostics.Start));
        Assert.Equal(header with { Id = "property-id" }, Assert.IsType<MessageHeader>(start.Arguments[0]));
    }

    [Fact]
    public async Task AutoPublishAsync_WithQueueNameAttribute_ShouldResolveRouteAndPublish()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();

        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await publisher.AutoPublishAsync(new MessageWithQueueName { Value = 2 });

        harness.SharedChannelMock.Verify(x => x.BasicPublishAsync(
            "exchange-a",
            "route-a",
            true,
            It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AutoPublishAsync_WithoutQueueNameAttribute_ShouldThrow()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();

        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.AutoPublishAsync(new MessageWithoutQueueName()));
    }

    [Theory]
    [InlineData(0, 1, "application/json", "application/x-special")]
    [InlineData(1, 0, "application/x-special", "application/json")]
    public async Task PublishAsync_ShouldMatchEachMessageInRegistrationOrder(
        int firstValue, int secondValue, string firstFormat, string secondFormat)
    {
        var harness = new RabbitMqTestHarness();
        harness.ServiceCollection.AddSingleton(new MqOptions
        {
            AppName = harness.MqOptions.AppName,
            MessageSerializers =
            [
                new FakeMessageSerializer("application/x-special", message => message is MessageA { Value: 1 }),
                new FakeMessageSerializer("application/json")
            ]
        });
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var first = new BasicProperties();
        var second = new BasicProperties();

        await publisher.PublishAsync("ex", "route", new MessageA { Value = firstValue }, first);
        await publisher.PublishAsync("ex", "route", new MessageA { Value = secondValue }, second);

        Assert.Equal(firstFormat, first.ContentType);
        Assert.Equal(secondFormat, second.ContentType);
    }

    [Fact]
    public async Task InitializeMessageProperties_ShouldMatchByTypeIndependentlyOfPreviousMessage()
    {
        var harness = new RabbitMqTestHarness();
        harness.ServiceCollection.AddSingleton(new MqOptions
        {
            AppName = harness.MqOptions.AppName,
            MessageSerializers =
            [
                new FakeMessageSerializer("application/x-special", message => message is MessageA),
                new FakeMessageSerializer("application/json")
            ]
        });
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var properties = new BasicProperties();

        await publisher.PublishAsync("ex", "route", new MessageA(), properties);

        Assert.Equal("application/x-special", properties.ContentType);
        Assert.Equal("application/json", new TestPublisher(publisher).GetContentType<MessageA>());
    }

    [Fact]
    public async Task PublishAsync_WhenNoSuitableSerializer_ShouldThrow()
    {
        var harness = new RabbitMqTestHarness();

        var options = new MqOptions
        {
            AppName = harness.MqOptions.AppName,
            WorkId = harness.MqOptions.WorkId,
            AutoQueueDeclare = harness.MqOptions.AutoQueueDeclare,
            ConnectionFactory = harness.MqOptions.ConnectionFactory,
            MessageSerializers =
            [
                new FakeMessageSerializer("application/json", verify: _ => false)
            ]
        };

        harness.ServiceCollection.AddSingleton(options);
        var provider = harness.BuildProvider();

        var publisher = new DefaultMessagePublisher(
            provider,
            options,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync("ex", "route", new MessageA()));
    }

    [Fact]
    public async Task PublishChannelAsync_WithRawPayload_ShouldPublish()
    {
        var harness = new RabbitMqTestHarness();
        var provider = harness.BuildProvider();

        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var header = new MessageHeader
        {
            Id = "id-1",
            AppId = "app",
            ContentType = "application/json",
            Type = "message",
            Timestamp = DateTimeOffset.UtcNow,
            Exchange = "ex",
            RoutingKey = "route",
        };

        await publisher.PublishChannelAsync(
            harness.SharedChannelMock.Object,
            "ex",
            "route",
            header,
            [1, 2, 3],
            new BasicProperties());

        harness.SharedChannelMock.Verify(x => x.BasicPublishAsync(
            "ex",
            "route",
            true,
            It.IsAny<BasicProperties>(),
            It.Is<ReadOnlyMemory<byte>>(b => b.Length == 3),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishAsync_WhenCanceled_ShouldThrowOperationCanceledException()
    {
        var harness = new RabbitMqTestHarness();
        harness.SharedChannelMock
            .Setup(x => x.BasicPublishAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<BasicProperties>(),
                It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var provider = harness.BuildProvider();
        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await Assert.ThrowsAsync<OperationCanceledException>(() => publisher.PublishAsync("ex", "route", new MessageA()));
    }

    [Fact]
    public async Task PublishAsync_WhenChannelThrows_ShouldWrapThroughDiagnosticsAndRethrow()
    {
        var harness = new RabbitMqTestHarness();
        harness.SharedChannelMock
            .Setup(x => x.BasicPublishAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<BasicProperties>(),
                It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("publish failed"));

        var provider = harness.BuildProvider();
        var publisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync("ex", "route", new MessageA()));
    }

    private sealed class TestPublisher(DefaultMessagePublisher publisher) : DefaultMessagePublisher(publisher)
    {
        public string? GetContentType<TMessage>()
        {
            var properties = new BasicProperties();
            var header = default(MessageHeader);
            InitializeMessageProperties<TMessage>(properties, ref header);
            return properties.ContentType;
        }
    }

    [RouterKey("exchange-a", "route-a")]
    private sealed class MessageWithQueueName
    {
        public int Value { get; set; }
    }

    private sealed class MessageWithoutQueueName
    {
    }

    private sealed class MessageA
    {
        public int Value { get; set; }
    }
}
