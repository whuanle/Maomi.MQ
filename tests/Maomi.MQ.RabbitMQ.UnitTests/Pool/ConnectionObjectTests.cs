using Maomi.MQ;
using Maomi.MQ.Pool;
using Moq;
using RabbitMQ.Client;

namespace Maomi.MQ.RabbitMQ.UnitTests.Pool;

public class ConnectionObjectTests
{
    [Fact]
    public void DisposedObjectCannotOpenResources()
    {
        var factory = new Mock<IConnectionFactory>(MockBehavior.Strict);
        var connection = new ConnectionObject(new MqOptions { ConnectionFactory = factory.Object });
        connection.Dispose();
        Assert.Throws<ObjectDisposedException>(() => connection.Connection);
        Assert.Throws<ObjectDisposedException>(() => connection.DefaultChannel);
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public void FailedConnectionAndChannelCreationRetryOnlyOnNextAccess()
    {
        var factory = new Mock<IConnectionFactory>();
        var connection = new Mock<IConnection>();
        var channel = Mock.Of<IChannel>();
        factory.SetupSequence(f => f.CreateConnectionAsync(default))
            .ThrowsAsync(new IOException("connection")).ReturnsAsync(connection.Object);
        connection.SetupSequence(c => c.CreateChannelAsync(null, default))
            .ThrowsAsync(new IOException("channel")).ReturnsAsync(channel);
        using var resource = new ConnectionObject(new MqOptions { ConnectionFactory = factory.Object });
        Assert.Equal("connection", Assert.Throws<IOException>(() => resource.DefaultChannel).Message);
        Assert.Equal("channel", Assert.Throws<IOException>(() => resource.DefaultChannel).Message);
        Assert.Same(channel, resource.DefaultChannel);
        Assert.Same(channel, resource.DefaultChannel);
        factory.Verify(f => f.CreateConnectionAsync(default), Times.Exactly(2));
        connection.Verify(c => c.CreateChannelAsync(null, default), Times.Exactly(2));
    }

    [Fact]
    public async Task DisposeDuringChannelInitializationReleasesBothResourcesOnce()
    {
        var factory = new Mock<IConnectionFactory>();
        var connection = new Mock<IConnection>();
        var channel = new Mock<IChannel>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Setup(f => f.CreateConnectionAsync(default)).ReturnsAsync(connection.Object);
        connection.Setup(c => c.CreateChannelAsync(null, default)).Callback(() => started.SetResult()).Returns(pending.Task);
        var resource = new ConnectionObject(new MqOptions { ConnectionFactory = factory.Object });
        var opening = Task.Run(() => resource.DefaultChannel);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var closing = Task.Run(resource.Dispose);
        pending.SetResult(channel.Object);
        await Task.WhenAll(opening, closing).WaitAsync(TimeSpan.FromSeconds(5));
        resource.Dispose();
        Assert.Throws<ObjectDisposedException>(() => resource.DefaultChannel);
        channel.Verify(c => c.Dispose(), Times.Once);
        connection.Verify(c => c.Dispose(), Times.Once);
    }

    [Fact]
    public void ChannelDisposalFailureStillClosesConnection()
    {
        var factory = new Mock<IConnectionFactory>();
        var connection = new Mock<IConnection>();
        var channel = new Mock<IChannel>();
        factory.Setup(f => f.CreateConnectionAsync(default)).ReturnsAsync(connection.Object);
        connection.Setup(c => c.CreateChannelAsync(null, default)).ReturnsAsync(channel.Object);
        channel.Setup(c => c.Dispose()).Throws(new IOException());
        var resource = new ConnectionObject(new MqOptions { ConnectionFactory = factory.Object });
        _ = resource.DefaultChannel;
        Assert.Throws<IOException>(resource.Dispose);
        resource.Dispose();
        connection.Verify(c => c.Dispose(), Times.Once);
    }

    [Fact]
    public void ConnectionAndDefaultChannel_ShouldBeLazilyCreated()
    {
        var connectionFactory = new Mock<IConnectionFactory>(MockBehavior.Strict);
        var connection = new Mock<IConnection>(MockBehavior.Strict);
        var channel = new Mock<IChannel>(MockBehavior.Strict);

        connectionFactory.Setup(x => x.CreateConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        connection.Setup(x => x.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        var options = new MqOptions
        {
            AppName = "app",
            WorkId = 1,
            AutoQueueDeclare = true,
            ConnectionFactory = connectionFactory.Object,
            MessageSerializers = Array.Empty<IMessageSerializer>(),
        };

        var obj = new ConnectionObject(options);

        var conn = obj.Connection;
        var ch = obj.DefaultChannel;

        Assert.Same(connection.Object, conn);
        Assert.Same(channel.Object, ch);
    }

    [Fact]
    public void Dispose_ShouldDisposeCreatedResources()
    {
        var connectionFactory = new Mock<IConnectionFactory>(MockBehavior.Strict);
        var connection = new Mock<IConnection>(MockBehavior.Strict);
        var channel = new Mock<IChannel>(MockBehavior.Strict);

        connectionFactory.Setup(x => x.CreateConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        connection.Setup(x => x.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        channel.Setup(x => x.Dispose());
        connection.Setup(x => x.Dispose());

        var options = new MqOptions
        {
            AppName = "app",
            WorkId = 1,
            AutoQueueDeclare = true,
            ConnectionFactory = connectionFactory.Object,
            MessageSerializers = Array.Empty<IMessageSerializer>(),
        };

        var obj = new ConnectionObject(options);
        _ = obj.Connection;
        _ = obj.DefaultChannel;

        obj.Dispose();

        channel.Verify(x => x.Dispose(), Times.Once);
        connection.Verify(x => x.Dispose(), Times.Once);
    }
}
