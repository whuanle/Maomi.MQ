using Maomi.MQ;
using Maomi.MQ.RabbitMQ.UnitTests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Maomi.MQ.RabbitMQ.UnitTests.Publisher;

public class SingleChannelPublisherTests
{
    [Fact]
    public async Task ConcurrentFirstPublishesCreateOneChannelAndAttachOneReturnHandler()
    {
        var harness = new RabbitMqTestHarness();
        var channel = harness.CreateAdditionalChannel();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        using var single = publisher.CreateSingle();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 32).Select(async i =>
        {
            await start.Task;
            await single.PublishAsync("ex", $"route-{i}", new DemoMessage());
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        harness.ConnectionMock.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), default), Times.Once);
        channel.VerifyAdd(c => c.BasicReturnAsync += It.IsAny<AsyncEventHandler<BasicReturnEventArgs>>(), Times.Once);
        var routes = channel.Invocations.Where(i => i.Method.Name == nameof(IChannel.BasicPublishAsync))
            .Select(i => (string)i.Arguments[1]).Order();
        Assert.Equal(Enumerable.Range(0, 32).Select(i => $"route-{i}").Order(), routes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedPublishIsNeverReplayedOrMovedToAnotherChannel(bool cancelled)
    {
        var harness = new RabbitMqTestHarness();
        var channel = harness.CreateAdditionalChannel();
        using var source = new CancellationTokenSource();
        if (cancelled)
        {
            source.Cancel();
        }

        Exception failure = cancelled ? new OperationCanceledException(source.Token) : new IOException();
        channel.Setup(c => c.BasicPublishAsync("ex", "first", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), source.Token)).ThrowsAsync(failure);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        using var single = publisher.CreateSingle();
        var error = await Record.ExceptionAsync(() =>
            single.PublishAsync("ex", "first", new DemoMessage(), cancellationToken: source.Token));
        Assert.Same(failure, error);
        await single.PublishAsync("ex", "second", new DemoMessage());

        var routes = channel.Invocations.Where(i => i.Method.Name == nameof(IChannel.BasicPublishAsync))
            .Select(i => (string)i.Arguments[1]);
        Assert.Equal(new[] { "first", "second" }, routes);
        harness.ConnectionMock.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), default), Times.Once);
        harness.SharedChannelMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExplicitPublishCanRetryFailedInitializationWithoutReplayingFirstMessage()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel();
        harness.ConnectionMock.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), default))
            .Throws(new IOException()).ReturnsAsync(dedicated.Object);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        using var single = publisher.CreateSingle();

        await Assert.ThrowsAsync<IOException>(() => single.PublishAsync("ex", "first", new DemoMessage()));
        await single.PublishAsync("ex", "second", new DemoMessage());

        var call = Assert.Single(dedicated.Invocations, i => i.Method.Name == nameof(IChannel.BasicPublishAsync));
        Assert.Equal("second", call.Arguments[1]);
    }

    [Fact]
    public async Task CustomPublishAsync_ShouldUseDedicatedChannel()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel("single-ctag");

        var provider = harness.BuildProvider();
        var basePublisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        using var single = basePublisher.CreateSingle();

        await single.CustomPublishAsync("ex", "route", new DemoMessage());

        dedicated.Verify(x => x.BasicPublishAsync(
            "ex",
            "route",
            true,
            It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CustomPublishAsync_WithNullProperties_ShouldCreatePersistentDefaultProperties()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel("single-ctag");

        BasicProperties? captured = null;
        dedicated
            .Setup(x => x.BasicPublishAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<BasicProperties>(),
                It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, p, _, _) => captured = p)
            .Returns(ValueTask.CompletedTask);

        var provider = harness.BuildProvider();
        var basePublisher = new DefaultMessagePublisher(
            provider,
            harness.MqOptions,
            harness.ConnectionPool,
            provider.GetRequiredService<IIdProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        using var single = basePublisher.CreateSingle();
        await single.CustomPublishAsync("ex", "route", new DemoMessage(), properties: null);

        Assert.NotNull(captured);
        Assert.Equal(DeliveryModes.Persistent, captured!.DeliveryMode);
    }

    [Fact]
    public async Task Dispose_UnusedPublisher_ShouldNotOpenConnectionOrChannel()
    {
        var harness = new RabbitMqTestHarness();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var single = publisher.CreateSingle();

        single.Dispose();
        single.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => single.PublishAsync("ex", "route", new DemoMessage()));
        harness.ConnectionFactoryMock.VerifyNoOtherCalls();
        harness.ConnectionMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Dispose_ShouldDisposeReusedChannelOnlyOnce()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var single = publisher.CreateSingle();

        await single.PublishAsync("ex", "route", new DemoMessage());
        await single.PublishAsync("ex", "route", new DemoMessage());
        single.Dispose();
        single.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => single.PublishAsync("ex", "route", new DemoMessage()));
        harness.ConnectionMock.Verify(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
        dedicated.Verify(x => x.Dispose(), Times.Once);
    }

    [Fact]
    public async Task Dispose_AfterChannelCreationFailed_ShouldNotRethrow()
    {
        var harness = new RabbitMqTestHarness();
        var failure = new InvalidOperationException("Channel unavailable");
        harness.ConnectionMock.Setup(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>())).Throws(failure);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var single = publisher.CreateSingle();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => single.PublishAsync("ex", "route", new DemoMessage()));
        Assert.Same(failure, error);
        single.Dispose();

        harness.ConnectionMock.Verify(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TxSelectAsync_WhenBreakdownResolutionFails_ShouldReleaseChannelOnlyOnce()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel();
        var failure = new InvalidOperationException("Breakdown resolution failed");
        harness.ServiceCollection.AddScoped<IBreakdown>(_ => throw failure);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var transaction = publisher.CreateTransaction();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.TxSelectAsync());
        Assert.Same(failure, error);
        dedicated.Verify(x => x.Dispose(), Times.Once);

        var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.TxSelectAsync());
        Assert.Same(failure, repeated);
        transaction.Dispose();
        harness.ConnectionMock.Verify(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
        dedicated.Verify(x => x.Dispose(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishAsync_WhenReturnSubscriptionFails_ShouldCleanUpAndPreserveError(bool disposeFails)
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel();
        var failure = new InvalidOperationException("Return subscription failed");
        dedicated.SetupAdd(x => x.BasicReturnAsync += It.IsAny<AsyncEventHandler<BasicReturnEventArgs>>())
            .Throws(failure);
        if (disposeFails)
        {
            dedicated.Setup(x => x.Dispose()).Throws(new IOException("Channel cleanup failed"));
        }

        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var single = publisher.CreateSingle();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => single.PublishAsync("ex", "route", new DemoMessage()));
        Assert.Same(failure, error);
        single.Dispose();
        dedicated.Verify(x => x.Dispose(), Times.Once);
    }

    [Fact]
    public async Task Dispose_DuringFirstChannelCreation_ShouldReleaseChannelOnce()
    {
        var harness = new RabbitMqTestHarness();
        var dedicated = harness.CreateAdditionalChannel();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConnectionMock.Setup(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .Callback(() => started.SetResult())
            .Returns(channel.Task);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(harness.BuildProvider());
        var single = publisher.CreateSingle();

        var publish = Task.Run(() => single.PublishAsync("ex", "route", new DemoMessage()));
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task dispose;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispose = Task.Run(() =>
            {
                disposing.SetResult();
                single.Dispose();
            });
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            channel.SetResult(dedicated.Object);
        }

        await Task.WhenAll(publish, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        dedicated.Verify(x => x.Dispose(), Times.Once);
    }

    private sealed class DemoMessage
    {
    }
}
