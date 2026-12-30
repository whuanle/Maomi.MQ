using Maomi.MQ.Consumer;
using Maomi.MQ.Default;
using Maomi.MQ.Hosts;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Maomi.MQ.RabbitMQ.UnitTests.Hosts;

public class ConsumerLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothSubscriptionOverloadsReserveTheSameQueueBeforeCallingTheBroker(bool proxyFirst)
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owned = fixture.AddChannel("proxy", pending.Task);
        fixture.Shared.Setup(c => c.BasicConsumeAsync("q", false, It.IsAny<string>(), false, false,
            It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), default)).Returns(pending.Task);
        Task<string> Start(bool proxy) => proxy ? fixture.SubscribeAsync()
            : fixture.Dynamic.ConsumerAsync<IConsumer<string>, string>(fixture.Options);

        var first = Start(proxyFirst);
        await Assert.ThrowsAsync<ArgumentException>(() => Start(!proxyFirst));
        fixture.Connection.Verify(c => c.CreateChannelAsync(null, default), proxyFirst ? Times.Once() : Times.Never());
        fixture.Shared.Verify(c => c.BasicQosAsync(0, 100, false, default), proxyFirst ? Times.Never() : Times.Once());
        pending.SetResult("first");
        await fixture.Dynamic.StopConsumerTagAsync(await first);
        await Start(!proxyFirst);
        await fixture.Dynamic.StopConsumerAsync("q");

        owned.Verify(c => c.DisposeAsync(), Times.Once);
        fixture.Shared.Verify(c => c.DisposeAsync(), Times.Never);
        fixture.Shared.Verify(c => c.Dispose(), Times.Never);
    }

    [Fact]
    public async Task DuplicateTagCancelsOnlyNewChannelAndKeepsOriginalRegistration()
    {
        using var fixture = new Fixture();
        var original = fixture.AddChannel("same");
        await fixture.SubscribeAsync();
        var conflicting = fixture.AddChannel("same");
        var other = new ConsumerOptions { Queue = "other", AutoQueueDeclare = AutoQueueDeclare.Disable };
        Task<string> StartOther() => fixture.Dynamic.ConsumerAsync<string>(other, (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<ArgumentException>(StartOther);
        conflicting.Verify(c => c.BasicCancelAsync("same", true, default), Times.Once);
        conflicting.Verify(c => c.DisposeAsync(), Times.Once);
        original.Verify(c => c.DisposeAsync(), Times.Never);

        fixture.AddChannel("replacement");
        Assert.Equal("replacement", await StartOther());
        await fixture.Dynamic.StopConsumerTagAsync("same");
        original.Verify(c => c.BasicCancelAsync("same", true, default), Times.Once);
        original.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task FailedChannelCreationReleasesReservationForNextSubscription()
    {
        using var fixture = new Fixture();
        fixture.Connection.Setup(c => c.CreateChannelAsync(null, default)).ThrowsAsync(new IOException());
        await Assert.ThrowsAsync<IOException>(fixture.SubscribeAsync);
        fixture.AddChannel("retry");
        Assert.Equal("retry", await fixture.SubscribeAsync());
    }

    [Fact]
    public async Task CancellingOneQueueDoesNotBlockUnrelatedSubscriptionsOrDisposeTwice()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = fixture.AddChannel("one");
        first.Setup(c => c.BasicCancelAsync("one", true, default)).Returns(pending.Task);
        await fixture.SubscribeAsync();
        var stop = fixture.Dynamic.StopConsumerAsync("q");
        try
        {
            Assert.False(stop.IsCompleted);
            fixture.AddChannel("two");
            var other = new ConsumerOptions { Queue = "Q", AutoQueueDeclare = AutoQueueDeclare.Disable };
            Assert.Equal("two", await fixture.Dynamic.ConsumerAsync<string>(other, (_, _) => Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5)));
            await fixture.Dynamic.StopConsumerAsync("q");
            first.Verify(c => c.DisposeAsync(), Times.Never);
        }
        finally
        {
            pending.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
        }

        first.Verify(c => c.BasicCancelAsync("one", true, default), Times.Once);
        first.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomPolicyFactoryKeepsItsCachedPolicyWhenSubscriptionEnds(bool dispose)
    {
        using var fixture = new Fixture(s => s.AddSingleton<IRetryPolicyFactory, CustomFactory>());
        fixture.AddChannel("tag");
        await fixture.SubscribeAsync();
        var policies = fixture.Provider.GetRequiredService<IRetryPolicyFactory>();
        var policy = await policies.CreatePolicy("q", "first");
        if (dispose)
        {
            fixture.Dynamic.Dispose();
        }
        else
        {
            await fixture.Dynamic.StopConsumerTagAsync("tag");
        }

        Assert.Same(policy, await policies.CreatePolicy("q", "second"));
    }

    private sealed class CustomFactory(Microsoft.Extensions.Logging.ILogger<DefaultRetryPolicyFactory> logger)
        : DefaultRetryPolicyFactory(logger);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProxyStartupAndCancelFailuresReleaseChannelAndPreserveOriginalError(bool cancel)
    {
        using var fixture = new Fixture();
        var channel = fixture.AddChannel("tag");
        var failure = new IOException("broker");
        channel.Setup(c => c.DisposeAsync()).ThrowsAsync(new IOException("cleanup"));
        if (cancel)
        {
            await fixture.SubscribeAsync();
            channel.Setup(c => c.BasicCancelAsync("tag", true, default)).ThrowsAsync(failure);
        }
        else
        {
            channel.Setup(c => c.BasicQosAsync(0, 100, false, default)).ThrowsAsync(failure);
        }

        var error = await Assert.ThrowsAsync<IOException>(() =>
            cancel ? fixture.Dynamic.StopConsumerAsync("q") : fixture.SubscribeAsync());
        Assert.Same(failure, error);
        channel.Verify(c => c.DisposeAsync(), Times.Once);
        fixture.AddChannel("next");
        Assert.Equal("next", await fixture.SubscribeAsync());
    }

    [Fact]
    public async Task DuplicateStartIsRejectedBeforeConsumingAndDisposeRollsBackLateStart()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = fixture.AddChannel("late", pending.Task);
        var first = fixture.SubscribeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.SubscribeAsync());
        fixture.Dynamic.Dispose();
        pending.SetResult("late");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.SubscribeAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Dynamic.ConsumerAsync<IConsumer<string>, string>(fixture.Options));
        fixture.Connection.Verify(c => c.CreateChannelAsync(null, default), Times.Once);
        channel.Verify(c => c.BasicCancelAsync("late", true, default), Times.Once);
        channel.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingProxyReleasesItsPolicyAndBothIndexes(bool byTag)
    {
        using var fixture = new Fixture();
        var channel = fixture.AddChannel("tag");
        var policies = fixture.Provider.GetRequiredService<IRetryPolicyFactory>();
        var fixedPolicy = await policies.CreatePolicy("fixed", "1");
        await fixture.SubscribeAsync();
        var previous = await policies.CreatePolicy("q", "1");
        if (byTag)
        {
            await fixture.Dynamic.StopConsumerTagAsync("tag");
        }
        else
        {
            await fixture.Dynamic.StopConsumerAsync("q");
        }

        channel.Verify(c => c.DisposeAsync(), Times.Once);
        Assert.NotSame(previous, await policies.CreatePolicy("q", "2"));
        Assert.Same(fixedPolicy, await policies.CreatePolicy("fixed", "2"));
        fixture.AddChannel("tag");
        Assert.Equal("tag", await fixture.SubscribeAsync());
    }

    [Fact]
    public async Task SharedChannelReturnAwaitsAsyncOnlyScopeDisposal()
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new Mock<IAsyncDisposable>();
        resource.Setup(r => r.DisposeAsync()).Returns(new ValueTask(cleanup.Task));
        using var fixture = new Fixture(services =>
        {
            services.AddScoped(_ => resource.Object);
            services.AddScoped(sp =>
            {
                sp.GetRequiredService<IAsyncDisposable>();
                return Mock.Of<IBreakdown>();
            });
        });
        await fixture.Dynamic.ConsumerAsync<IConsumer<string>, string>(fixture.Options);
        var callback = fixture.Shared.RaiseAsync(c => c.BasicReturnAsync += null!, fixture.Shared.Object,
            new BasicReturnEventArgs(312, "NO_ROUTE", "", "missing", new BasicProperties(), default, default));
        resource.Verify(r => r.DisposeAsync(), Times.Once);
        Assert.False(callback.IsCompleted);
        cleanup.SetResult();
        await callback.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProxyDeliveryDisposesAsyncOnlyScopedDependenciesAfterAcknowledgement()
    {
        var resource = new Mock<IAsyncDisposable>();
        using var fixture = new Fixture(services =>
        {
            services.AddScoped(_ => resource.Object);
            services.AddScoped(sp =>
            {
                sp.GetRequiredService<IAsyncDisposable>();
                return Mock.Of<Microsoft.Extensions.Logging.ILogger<MessageConsumer<string>>>();
            });
        });
        var channel = fixture.AddChannel("proxy");
        await fixture.SubscribeAsync();
        var call = Assert.Single(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));
        var consumer = Assert.IsAssignableFrom<IAsyncBasicConsumer>(call.Arguments[6]);
        var properties = new BasicProperties { MessageId = "id", ContentType = "application/json" };
        await consumer.HandleBasicDeliverAsync("proxy", 1, false, "", "q", properties, "\"hello\""u8.ToArray());
        channel.Verify(c => c.BasicAckAsync(1, false, default), Times.Once);
        resource.Verify(r => r.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task StopWhileOpeningChannelSkipsSubscription()
    {
        using var fixture = new Fixture();
        var channel = fixture.AddChannel("late");
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Connection.Setup(c => c.CreateChannelAsync(null, default))
            .Callback(() => opening.SetResult()).Returns(pending.Task);
        using var host = new TestHost(fixture.Provider);
        await host.StartAsync(default);
        await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = host.StopAsync(default);
        pending.SetResult(channel.Object);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        channel.Verify(c => c.DisposeAsync(), Times.Once);
        Assert.DoesNotContain(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));
    }

    [Fact]
    public async Task StopDuringStartupReclaimsLateSubscriptionAndSkipsRemainingQueues()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = fixture.AddChannel("one", pending.Task);
        first.Setup(c => c.BasicConsumeAsync("a", false, It.IsAny<string>(), false, false,
            It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), default))
            .Callback(() => started.SetResult()).Returns(pending.Task);
        using var host = new TestHost(fixture.Provider);
        await host.StartAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = host.StopAsync(default);
        pending.SetResult("one");
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Connection.Verify(c => c.CreateChannelAsync(null, default), Times.Once);
        first.Verify(c => c.BasicCancelAsync("one", true, default), Times.Once);
        first.Verify(c => c.Dispose(), Times.Once);
    }

    [Fact]
    public async Task HostStartupFailureCleansUpEarlierConsumers()
    {
        var resolutions = 0;
        using var fixture = new Fixture(services => services.AddTransient<IRoutingProvider>(_ =>
        {
            resolutions++;
            return new Maomi.MQ.Models.RoutingProvider();
        }));
        var first = fixture.AddChannel("one");
        var second = fixture.AddChannel("two");
        var failure = new IOException("second");
        second.Setup(c => c.BasicQosAsync(0, 100, false, default)).ThrowsAsync(failure);
        fixture.Connection.SetupSequence(c => c.CreateChannelAsync(null, default))
            .ReturnsAsync(first.Object).ReturnsAsync(second.Object);
        using var host = new TestHost(fixture.Provider);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(host.RunAsync));
        Assert.Equal(2, resolutions);
        await host.StopAsync(default);
        first.Verify(c => c.BasicCancelAsync("one", true, default), Times.Once);
        first.Verify(c => c.Dispose(), Times.Once);
        second.Verify(c => c.DisposeAsync(), Times.Once);
        fixture.Shared.Verify(c => c.Dispose(), Times.Never);
    }

    private sealed class TestHost(IServiceProvider provider)
        : ConsumerHostedService(Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStarted == new CancellationToken(true)),
            provider.GetRequiredService<ServiceFactory>(), provider.GetRequiredService<ConnectionPool>(),
            new[] { "a", "b" }.Select(q => new ConsumerType
            {
                Queue = q, Consumer = typeof(IConsumer<string>), Event = typeof(string),
                ConsumerOptions = new ConsumerOptions { Queue = q, AutoQueueDeclare = AutoQueueDeclare.Disable }
            }).ToArray())
    {
        public Task RunAsync() => ExecuteAsync(default);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Mock<IConnection> Connection = new();
        public readonly Mock<IChannel> Shared;
        public readonly ServiceProvider Provider;
        public readonly DynamicConsumerService Dynamic;
        public readonly ConsumerOptions Options = new() { Queue = "q", AutoQueueDeclare = AutoQueueDeclare.Disable };

        public Fixture(Action<IServiceCollection>? configure = null)
        {
            Shared = AddChannel("shared");
            var connection = new Mock<IConnectionObject>();
            connection.SetupGet(x => x.Connection).Returns(Connection.Object);
            connection.SetupGet(x => x.DefaultChannel).Returns(Shared.Object);
            var pool = new Mock<ConnectionPool>(new MqOptions());
            pool.Setup(x => x.Get()).Returns(connection.Object);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMaomiMQ(o => o.Rabbit = _ => { }, []);
            services.AddSingleton(pool.Object);
            configure?.Invoke(services);
            Provider = services.BuildServiceProvider(true);
            Dynamic = (DynamicConsumerService)Provider.GetRequiredService<IDynamicConsumer>();
        }

        public Mock<IChannel> AddChannel(string tag, Task<string>? pending = null)
        {
            var channel = new Mock<IChannel>();
            channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), false, It.IsAny<string>(), false, false,
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), default))
                .Returns(pending ?? Task.FromResult(tag));
            Connection.Setup(c => c.CreateChannelAsync(null, default)).ReturnsAsync(channel.Object);
            return channel;
        }

        public Task<string> SubscribeAsync() => Dynamic.ConsumerAsync<string>(Options, (_, _) => Task.CompletedTask);

        public void Dispose() => Provider.Dispose();
    }
}
