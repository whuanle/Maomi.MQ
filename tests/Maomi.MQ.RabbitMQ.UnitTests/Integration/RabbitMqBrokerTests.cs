using Maomi.MQ.Consumer;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Maomi.MQ.RabbitMQ.UnitTests.Integration;

// Set MQ_TEST_RABBIT to an AMQP URI to opt in, as in the transaction integration suite.
[Trait("Category", "RabbitMQIntegration")]
public class RabbitMqBrokerTests
{
    private const string BrokerVariable = "MQ_TEST_RABBIT";

    [BrokerFact]
    public async Task RollbackDiscardsOnlyUncommittedMessages()
    {
        using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        await using var control = await OpenChannelAsync(provider);
        var queue = await DeclareQueueAsync(control);
        using var transaction = await publisher.TxSelectAsync();
        await transaction.PublishAsync("", queue, "discard", new BasicProperties { MessageId = "rolled-back" });
        await transaction.TxRollbackAsync();
        await transaction.PublishAsync("", queue, "keep", new BasicProperties { MessageId = "committed" });
        await transaction.TxCommitAsync();

        var delivery = await control.BasicGetAsync(queue, autoAck: true);
        Assert.NotNull(delivery);
        Assert.Equal("committed", delivery.BasicProperties.MessageId);
        Assert.Null(await control.BasicGetAsync(queue, autoAck: true));
    }

    [BrokerFact]
    public async Task StoppingAndResubscribingRoutesConfirmedMessageToReplacement()
    {
        using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var subscriptions = provider.GetRequiredService<IDynamicConsumer>();
        await using var control = await OpenChannelAsync(provider);
        var queue = await DeclareQueueAsync(control);
        var options = new ConsumerOptions { Queue = queue, AutoQueueDeclare = AutoQueueDeclare.Disable };
        var first = await subscriptions.ConsumerAsync<string>(options, (_, _) => Task.CompletedTask);
        await subscriptions.StopConsumerTagAsync(first);
        Assert.Equal(0u, await control.ConsumerCountAsync(queue));

        var received = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscriptions.ConsumerAsync<string>(options, (header, body) =>
        {
            received.TrySetResult((header.Id, body));
            return Task.CompletedTask;
        });
        Assert.Equal(1u, await control.ConsumerCountAsync(queue));
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        using var confirmed = publisher.CreateSingle(new CreateChannelOptions(true, true));
        await confirmed.PublishAsync("", queue, "订单-42", new BasicProperties { MessageId = "order-42" });
        Assert.Equal(("order-42", "订单-42"), await received.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        await subscriptions.StopConsumerAsync(queue);
        Assert.Equal(0u, await control.ConsumerCountAsync(queue));
    }

    [BrokerFact]
    public async Task UnsupportedContentTypeCanBeRequeuedOnceThenDeadLetteredWithOriginalBody()
    {
        using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var subscriptions = provider.GetRequiredService<IDynamicConsumer>();
        await using var control = await OpenChannelAsync(provider);
        var dead = await DeclareQueueAsync(control);
        var queue = await DeclareQueueAsync(control, new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = dead
        });
        var options = new ConsumerOptions { Queue = queue, AutoQueueDeclare = AutoQueueDeclare.Disable, Qos = 1 };
        var attempts = 0;
        var executions = 0;
        await subscriptions.ConsumerAsync<string>(options, (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.CompletedTask;
        }, fallback: (_, _, _) => Task.FromResult(Interlocked.Increment(ref attempts) == 1
            ? ConsumerState.NackAndRequeue : ConsumerState.NackAndNoRequeue));

        byte[] payload = [0, 1, 255];
        var publisher = scope.ServiceProvider.GetRequiredService<IChannelMessagePublisher>();
        await publisher.PublishChannelAsync(control, "", queue, new MessageHeader { Id = "bad" }, payload,
            new BasicProperties { ContentType = "application/unsupported" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        BasicGetResult? delivery;
        while ((delivery = await control.BasicGetAsync(dead, autoAck: true, timeout.Token)) == null)
        {
            await Task.Delay(25, timeout.Token);
        }

        await subscriptions.StopConsumerAsync(queue);
        Assert.Equal(0, executions);
        Assert.Equal(2, attempts);
        Assert.Equal("bad", delivery.BasicProperties.MessageId);
        Assert.Equal(payload, delivery.Body.ToArray());
        Assert.Equal(0u, await control.MessageCountAsync(queue));
        Assert.Equal(0u, await control.MessageCountAsync(dead));
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaomiMQ(o => o.Rabbit = factory =>
        {
            factory.Uri = new Uri(Environment.GetEnvironmentVariable(BrokerVariable)!);
            factory.AutomaticRecoveryEnabled = false;
        }, []);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static Task<IChannel> OpenChannelAsync(IServiceProvider provider) =>
        provider.GetRequiredService<ConnectionPool>().Get().Connection.CreateChannelAsync();

    // Each test owns the connection. Closing it also removes its queues on assertion failures.
    private static async Task<string> DeclareQueueAsync(IChannel channel, IDictionary<string, object?>? arguments = null)
    {
        var result = await channel.QueueDeclareAsync("", durable: false, exclusive: true,
            autoDelete: false, arguments: arguments);
        return result.QueueName;
    }

    private sealed class BrokerFactAttribute : FactAttribute
    {
        public BrokerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrokerVariable)))
            {
                Skip = $"Set {BrokerVariable} to run against RabbitMQ.";
            }
        }
    }
}
