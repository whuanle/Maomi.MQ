using Maomi.MQ.Attributes;
using Maomi.MQ.Consumer;
using Maomi.MQ.Default;
using Maomi.MQ.Diagnostics;
using Maomi.MQ.Filters;
using Maomi.MQ.Hosts;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Paramore.Fences;
using RabbitMQ.Client;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Maomi.MQ.RabbitMQ.UnitTests.Hosts;

public class StaticConsumerTests
{
    [Fact]
    public void ScanningAndManualBindings_ShareOneInstancePerRoot()
    {
        var services = new ServiceCollection();
        var scan = new ConsumerTypeFilter();
        scan.Filter(services, typeof(StaticHandler));
        Assert.Equal(typeof(Message), Assert.Single(scan.Build(services)).Event);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services).Lifetime);

        var manual = new CustomConsumerTypeFilter();
        manual.AddConsumer<StaticHandler>(new ConsumerOptions { Queue = "other" });
        Assert.Single(manual.Build(services));
        Assert.Single(services);
        using var first = services.BuildServiceProvider(true);
        using var second = services.BuildServiceProvider(true);
        using var scope = first.CreateScope();
        var instance = first.GetRequiredService<StaticHandler>();
        Assert.Same(instance, scope.ServiceProvider.GetRequiredService<StaticHandler>());
        Assert.NotSame(instance, second.GetRequiredService<StaticHandler>());
    }

    [Fact]
    public void ConflictingScopedRegistration_IsRejected()
    {
        var services = new ServiceCollection();
        services.AddScoped<StaticHandler>();
        var scan = new ConsumerTypeFilter();
        Assert.Throws<InvalidOperationException>(() => scan.Filter(services, typeof(StaticHandler)));
    }

    [Fact]
    public async Task ActivationFailure_DisposesChannelBeforeSubscribing()
    {
        var root = new Mock<IServiceProvider>();
        await using var provider = CreateProvider(root);
        var failure = new InvalidOperationException("activation failed");
        root.Setup(x => x.GetService(typeof(StaticHandler))).Throws(failure);
        var channel = new Mock<IChannel>();
        var connection = new Mock<IConnectionObject>();
        connection.SetupGet(x => x.DefaultChannel).Returns(Mock.Of<IChannel>());
        connection.Setup(x => x.Connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channel.Object);
        var pool = new Mock<ConnectionPool>(provider.GetRequiredService<MqOptions>());
        pool.Setup(x => x.Get()).Returns(connection.Object);
        using var host = new HostedService(provider, pool.Object);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => host.InitializeAsync()));
        channel.Verify(x => x.DisposeAsync(), Times.Once);
        Assert.DoesNotContain(channel.Invocations, x => x.Method.Name == nameof(IChannel.BasicConsumeAsync));
    }

    [Fact]
    public async Task Deliveries_ResolveOnceAndOnlyCreateExplicitScopes()
    {
        var root = new Mock<IServiceProvider>();
        var provider = CreateProvider(root);
        StaticHandler handler;
        await using (provider)
        {
            using var host = new TestHost(provider);
            var channel = new Mock<IChannel>();
            var subscription = await host.SubscribeAsync<StaticHandler>(channel);
            handler = provider.GetRequiredService<StaticHandler>();
            await DeliverAsync(subscription, 1);
            await DeliverAsync(subscription, 2, """{"UseScope":true}""");
            await DeliverAsync(subscription, 3, """{"UseScope":true}""");

            root.Verify(x => x.GetService(typeof(StaticHandler)), Times.Once);
            root.Verify(x => x.GetService(typeof(IServiceScopeFactory)), Times.Never);
            channel.Verify(x => x.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()), Times.Exactly(3));
            Assert.Equal(2, handler.Scopes.Distinct().Count());
            Assert.All(handler.Scopes, item => Assert.True(item.Disposed));
            Assert.False(handler.Disposed);
        }

        Assert.True(handler.Disposed);
    }

    [Fact]
    public async Task RegularConsumer_StillCreatesAndDisposesAScopePerDelivery()
    {
        var root = new Mock<IServiceProvider>();
        await using var provider = CreateProvider(root);
        using var host = new TestHost(provider);
        var channel = new Mock<IChannel>();
        var subscription = await host.SubscribeAsync<ScopedHandler>(channel);
        await DeliverAsync(subscription, 1);
        await DeliverAsync(subscription, 2);

        root.Verify(x => x.GetService(typeof(IServiceScopeFactory)), Times.Exactly(2));
        channel.Verify(x => x.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()), Times.Exactly(2));
        var instances = provider.GetRequiredService<List<ScopedHandler>>();
        Assert.Equal(2, instances.Distinct().Count());
        Assert.All(instances, instance => Assert.True(instance.Disposed));
    }

    [Fact]
    public async Task ConcurrentDeliveries_IsolateActivitiesAndAsyncLocalsAcrossRetriesAndFallback()
    {
        using var startup = new Activity("host").Start();
        StaticHandler.Local.Value = "startup";
        await using var provider = CreateProvider(new Mock<IServiceProvider>());
        using var host = new TestHost(provider);
        var channel = new Mock<IChannel>();
        var subscription = await host.SubscribeAsync<StaticHandler>(channel);
        var handler = provider.GetRequiredService<StaticHandler>();
        Assert.Null(handler.ConstructorActivity);
        Assert.Null(handler.ConstructorLocal);
        Assert.Same(startup, Activity.Current);
        Assert.Equal("startup", StaticHandler.Local.Value);
        StaticHandler.Local.Value = null;

        // Install after DI initialization to exercise late tracing activation.
        using var listener = Listen();
        handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = DeliverAsync(subscription, 1);
        var second = DeliverAsync(subscription, 2, """{"Fail":true}""");
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        handler.Gate.SetResult();
        await Task.WhenAll(first, second);
        await DeliverAsync(subscription, 3);

        Assert.Same(startup, Activity.Current);
        Assert.Null(StaticHandler.Local.Value);
        Assert.Equal(4, handler.Executions.Count);
        var groups = handler.Executions.GroupBy(x => x.Id).ToArray();
        Assert.Equal(3, groups.Length);
        var traces = new HashSet<ActivityTraceId> { startup.TraceId };
        foreach (var group in groups)
        {
            var consume = group.First().Activity!.Parent!;
            Assert.True(traces.Add(consume.TraceId));
            Assert.Equal(group.Key, consume.GetTagItem("messaging.message_id"));
            Assert.True(consume.IsStopped);
            Assert.All(group, item =>
            {
                Assert.Null(item.Before);
                Assert.Equal(group.Key, item.After);
                Assert.Same(consume, item.Activity!.Parent);
                Assert.True(item.Activity.IsStopped);
            });
        }

        Assert.Equal(new[] { 1, 2 }, handler.Retries.Select(x => x.Count));
        var failed = handler.Executions.First(x => x.Id == "2").Activity!.Parent;
        Assert.All(handler.Retries, x => Assert.Same(failed, x.Activity!.Parent));
        Assert.Same(failed, handler.Fallback!.Parent);
        Assert.True(handler.Fallback.IsStopped);
        Assert.Equal(ConsumerState.NackAndNoRequeue, handler.Fallback.GetTagItem("state"));
        channel.Verify(x => x.BasicNackAsync(2, false, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delivery_PreservesRabbitSpanOrIncomingHeader_AndEndsTraceOnAckFailure()
    {
        await using var provider = CreateProvider(new Mock<IServiceProvider>());
        using var host = new TestHost(provider);
        var channel = new Mock<IChannel>();
        channel.Setup(x => x.BasicAckAsync(1, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ack failed"));
        var subscription = await host.SubscribeAsync<StaticHandler>(channel);
        var handler = provider.GetRequiredService<StaticHandler>();
        using var listener = Listen();
        using var source = new ActivitySource(RabbitMQActivitySource.SubscriberSourceName);
        using (var delivery = source.StartActivity("deliver", ActivityKind.Consumer))
        {
            await DeliverAsync(subscription, 1);
            var consume = Assert.Single(handler.Executions).Activity!.Parent!;
            Assert.Same(delivery, consume.Parent);
            Assert.Same(delivery, Activity.Current);
            Assert.True(consume.IsStopped);
            Assert.Equal(ActivityStatusCode.Error, consume.Status);
        }

        using var publisher = new Activity("publisher").Start();
        await DeliverAsync(subscription, 2, traceparent: publisher.Id);
        var next = handler.Executions.Last().Activity!.Parent!;
        Assert.Equal(publisher.TraceId, next.TraceId);
        Assert.Equal(publisher.SpanId, next.ParentSpanId);
        Assert.Same(publisher, Activity.Current);
    }

    private static ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name.StartsWith("Maomi.MQ.") || s.Name == RabbitMQActivitySource.SubscriberSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static ServiceProvider CreateProvider(Mock<IServiceProvider> root)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<ScopedResource>();
        services.AddSingleton(new List<ScopedHandler>());
        var filter = new CustomConsumerTypeFilter();
        filter.AddConsumer<StaticHandler>(new ConsumerOptions { Queue = "static" });
        filter.AddConsumer<ScopedHandler>(new ConsumerOptions { Queue = "regular" });
        services.AddMaomiMQ(options => options.Rabbit = _ => { }, [], [filter]);
        var retry = new Mock<IRetryPolicyFactory>();
        retry.Setup(x => x.CreatePolicy(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(Policy.Handle<Exception>().RetryAsync(1));
        services.AddSingleton(sp => new ServiceFactory(root.Object, sp.GetRequiredService<MqOptions>(),
            retry.Object, sp.GetRequiredService<IIdProvider>(), sp.GetRequiredService<IConsumerDiagnostics>()));
        var provider = services.BuildServiceProvider(validateScopes: true);
        root.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type type) => provider.GetService(type));
        return provider;
    }

    private static Task DeliverAsync(IAsyncBasicConsumer subscription, ulong tag, string json = "{}", string? traceparent = null)
    {
        var properties = new BasicProperties { MessageId = tag.ToString(), ContentType = "application/json" };
        if (traceparent != null)
        {
            properties.Headers = new Dictionary<string, object?> { ["traceparent"] = Encoding.UTF8.GetBytes(traceparent) };
        }

        return subscription.HandleBasicDeliverAsync("tag", tag, false, "", "route", properties, Encoding.UTF8.GetBytes(json));
    }

    private sealed class HostedService(IServiceProvider provider, ConnectionPool pool)
        : ConsumerHostedService(Mock.Of<IHostApplicationLifetime>(), provider.GetRequiredService<ServiceFactory>(),
            pool, provider.GetRequiredService<IConsumerTypeProvider>())
    {
        public Task InitializeAsync() => WaitReadyInitQueueAsync();
    }

    private sealed class TestHost(IServiceProvider provider)
        : ConsumerBaseService(provider.GetRequiredService<ServiceFactory>(), provider.GetRequiredService<ILoggerFactory>())
    {
        public async Task<IAsyncBasicConsumer> SubscribeAsync<T>(Mock<IChannel> channel)
        {
            await CreateMessageConsumer<Message>(channel.Object, typeof(T), typeof(Message), new ConsumerOptions { Queue = "queue" });
            var call = Assert.Single(channel.Invocations, x => x.Method.Name == nameof(IChannel.BasicConsumeAsync));
            return Assert.IsAssignableFrom<IAsyncBasicConsumer>(call.Arguments[6]);
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    private sealed record Message(bool UseScope = false, bool Fail = false);

    private sealed class ScopedResource : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopedHandler(List<ScopedHandler> instances) : IConsumer<Message>, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
        public Task ExecuteAsync(MessageHeader header, Message message)
        {
            instances.Add(this);
            return Task.CompletedTask;
        }

        public Task FaildAsync(MessageHeader header, Exception ex, int count, Message message) => Task.CompletedTask;
        public Task<ConsumerState> FallbackAsync(MessageHeader header, Message? message, Exception? ex) => Task.FromResult(ConsumerState.Nack);
    }

    [Consumer("static")]
    private sealed class StaticHandler(IServiceScopeFactory factory) : IStaticConsumer<Message>, IDisposable
    {
        public static readonly AsyncLocal<string?> Local = new();
        public Activity? ConstructorActivity { get; } = Activity.Current;
        public string? ConstructorLocal { get; } = Local.Value;
        public ConcurrentQueue<ScopedResource> Scopes { get; } = new();
        public ConcurrentQueue<(string Id, Activity? Activity, string? Before, string? After)> Executions { get; } = new();
        public ConcurrentQueue<(int Count, Activity? Activity)> Retries { get; } = new();
        public TaskCompletionSource? Gate { get; set; }
        public Activity? Fallback { get; private set; }
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;

        public async Task ExecuteAsync(MessageHeader header, Message message)
        {
            var before = Local.Value;
            Local.Value = header.Id;
            if (Gate != null)
            {
                await Gate.Task;
            }

            Executions.Enqueue((header.Id, Activity.Current, before, Local.Value));
            if (message.UseScope)
            {
                await using var scope = factory.CreateAsyncScope();
                Scopes.Enqueue(scope.ServiceProvider.GetRequiredService<ScopedResource>());
            }

            if (message.Fail)
            {
                throw new InvalidOperationException("retry");
            }
        }

        public Task FaildAsync(MessageHeader header, Exception ex, int count, Message message)
        {
            Retries.Enqueue((count, Activity.Current));
            return Task.CompletedTask;
        }

        public Task<ConsumerState> FallbackAsync(MessageHeader header, Message? message, Exception? ex)
        {
            Fallback = Activity.Current;
            return Task.FromResult(ConsumerState.NackAndNoRequeue);
        }
    }
}
