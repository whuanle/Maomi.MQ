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

public class DefaultChannelReturnsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostOverrideTakesPrecedenceRegardlessOfStartupOrder(bool hostFirst)
    {
        using var fixture = new Fixture();
        using var host = new TestHost(fixture.Provider);
        if (hostFirst)
        {
            await host.StartAndWaitAsync();
        }

        await fixture.SubscribeAsync("one");
        if (!hostFirst)
        {
            await host.StartAndWaitAsync();
        }

        var tag = await fixture.SubscribeAsync("two");
        await fixture.Dynamic.StopConsumerAsync("one");
        await fixture.Dynamic.StopConsumerTagAsync(tag);
        await fixture.SubscribeAsync("one");
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.SubscribeAsync("one"));

        await fixture.ReturnAsync();
        Assert.Equal(1, host.Returns);
        Assert.Equal(0, fixture.Returns);
        await host.StopAsync(default);
        await fixture.ReturnAsync();
        Assert.Equal(1, host.Returns);
        Assert.Equal(1, fixture.Returns);

        await fixture.Dynamic.StopConsumerAsync("one");
        await fixture.ReturnAsync();
        Assert.Equal(2, fixture.Returns);
        fixture.Dynamic.Dispose();
        await fixture.ReturnAsync();
        Assert.Equal(2, fixture.Returns);
        fixture.VerifySubscriptions(1, 1);
    }

    [Fact]
    public async Task FailedHostStartupRestoresStandaloneHandler()
    {
        using var fixture = new Fixture();
        await fixture.SubscribeAsync("one");
        using var host = new TestHost(fixture.Provider, failStartup: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAsync());
        await fixture.ReturnAsync();
        Assert.Equal(0, host.Returns);
        Assert.Equal(1, fixture.Returns);
        fixture.VerifySubscriptions(1, 0);
    }

    [Fact]
    public async Task DisposingDynamicServiceKeepsRunningHostAttached()
    {
        using var fixture = new Fixture();
        await fixture.SubscribeAsync("one");
        using var host = new TestHost(fixture.Provider);
        await host.StartAndWaitAsync();
        fixture.Dynamic.Dispose();
        await fixture.ReturnAsync();
        Assert.Equal(1, host.Returns);
        Assert.Equal(0, fixture.Returns);
        await host.StopAsync(default);
        fixture.VerifySubscriptions(1, 1);
    }

    [Fact]
    public async Task ConcurrentStartsShareOneHandlerAndFailedStartDoesNotRemoveIt()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Consume = () => pending.Task;
        var first = fixture.SubscribeAsync("first");
        fixture.Consume = () => Task.FromResult("second-tag");
        await fixture.SubscribeAsync("second");
        pending.SetException(new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);

        await fixture.ReturnAsync();
        await fixture.ReturnAsync();
        Assert.Equal(2, fixture.Returns);
        fixture.VerifySubscriptions(1, 0);
    }

    [Fact]
    public async Task FailedFirstStartReleasesHandlerAndAllowsRetry()
    {
        using var fixture = new Fixture();
        fixture.Consume = () => Task.FromException<string>(new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.SubscribeAsync("one"));
        await fixture.ReturnAsync();
        Assert.Equal(0, fixture.Returns);
        fixture.VerifySubscriptions(1, 1);

        fixture.Consume = () => Task.FromResult("retry-tag");
        await fixture.SubscribeAsync("one");
        await fixture.ReturnAsync();
        Assert.Equal(1, fixture.Returns);
        fixture.VerifySubscriptions(2, 1);
    }

    [Fact]
    public async Task DisposeDuringStartDetachesImmediatelyAndCancelsLateConsumer()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Consume = () => pending.Task;
        var start = fixture.SubscribeAsync("one");
        fixture.Dynamic.Dispose();
        fixture.VerifySubscriptions(1, 1);
        pending.SetResult("late-tag");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => start);
        fixture.Channel.Verify(c => c.BasicCancelAsync("late-tag", true, default), Times.Once);
        await fixture.ReturnAsync();
        Assert.Equal(0, fixture.Returns);
        fixture.VerifySubscriptions(1, 1);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Mock<IChannel> Channel = new();
        public readonly ServiceProvider Provider;
        public readonly DynamicConsumerService Dynamic;
        public Func<Task<string>> Consume = () => Task.FromResult(Guid.NewGuid().ToString());
        public int Returns;

        public Fixture()
        {
            Channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), false, It.IsAny<string>(), false, false,
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), default))
                .Returns(() => Consume());
            var connection = Mock.Of<IConnectionObject>(c => c.DefaultChannel == Channel.Object);
            var pool = new Mock<ConnectionPool>(new MqOptions());
            pool.Setup(p => p.Get()).Returns(connection);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMaomiMQ(o => o.Rabbit = _ => { }, []);
            services.AddSingleton(pool.Object);
            services.AddScoped(_ =>
            {
                var breakdown = new Mock<IBreakdown>();
                breakdown.Setup(b => b.BasicReturnAsync(It.IsAny<object>(), It.IsAny<BasicReturnEventArgs>()))
                    .Callback(() => Returns++).Returns(Task.CompletedTask);
                return breakdown.Object;
            });
            Provider = services.BuildServiceProvider(validateScopes: true);
            Dynamic = (DynamicConsumerService)Provider.GetRequiredService<IDynamicConsumer>();
        }

        public Task<string> SubscribeAsync(string queue) =>
            Dynamic.ConsumerAsync<IConsumer<string>, string>(new ConsumerOptions { Queue = queue, AutoQueueDeclare = AutoQueueDeclare.Disable });

        public Task ReturnAsync() => Channel.RaiseAsync(c => c.BasicReturnAsync += null!, Channel.Object,
            new BasicReturnEventArgs(312, "NO_ROUTE", "", "missing", new BasicProperties { MessageId = "same-id" }, default, default))
            ?? Task.CompletedTask;

        public void VerifySubscriptions(int added, int removed)
        {
            Channel.VerifyAdd(c => c.BasicReturnAsync += It.IsAny<AsyncEventHandler<BasicReturnEventArgs>>(), Times.Exactly(added));
            Channel.VerifyRemove(c => c.BasicReturnAsync -= It.IsAny<AsyncEventHandler<BasicReturnEventArgs>>(), Times.Exactly(removed));
        }

        public void Dispose() => Provider.Dispose();
    }

    private sealed class TestHost(IServiceProvider provider, bool failStartup = false)
        : ConsumerHostedService(Mock.Of<IHostApplicationLifetime>(x => x.ApplicationStarted == new CancellationToken(true)),
            provider.GetRequiredService<ServiceFactory>(), provider.GetRequiredService<ConnectionPool>(), [])
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Returns;

        public Task RunAsync() => ExecuteAsync(default);

        public async Task StartAndWaitAsync()
        {
            await StartAsync(default);
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        protected override Task WaitReadyInitQueueAsync()
        {
            if (failStartup)
            {
                throw new InvalidOperationException("Queue initialization failed.");
            }

            _ready.SetResult();
            return Task.CompletedTask;
        }

        protected override Task BasicReturnAsync(object sender, BasicReturnEventArgs @event)
        {
            Returns++;
            return Task.CompletedTask;
        }
    }
}
