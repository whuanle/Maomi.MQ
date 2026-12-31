using System.Transactions;
using Maomi.MQ.Attributes;
using Maomi.MQ.Consumer;
using Maomi.MQ.Transaction.Default;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    private int _attempts;

    [Consumer("orders")]
    private sealed class StockConsumer(TransactionTests test) : IDbTransactionConsumer<Order>
    {
        public async Task ExecuteAsync(MessageHeader header, Order message)
        {
            Assert.Equal(message.Id.ToString(), header.Id);
            await test.Sql($"UPDATE {test.Stock} SET qty = qty - 5");
            if (Interlocked.Increment(ref test._attempts) == 1)
                throw new ApplicationException("First delivery fails after the stock update");
        }

        public Task FaildAsync(MessageHeader header, Exception ex, int count, Order message) => Task.CompletedTask;

        public Task<ConsumerState> FallbackAsync(MessageHeader header, Order? message, Exception? ex)
            => Task.FromResult(ConsumerState.NackAndNoRequeue);
    }

    [LiveFact]
    public async Task HostedConsumerRetriesThenDeduplicatesRealDeliveries()
    {
        await _channel.QueueDeclareAsync(Queue, false, false, false,
            new Dictionary<string, object?> { ["x-expires"] = 60000 });
        try
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(this);
            builder.Services.AddMaomiMQ(o =>
            {
                o.AppName = "stock-tests";
                o.WorkId = 7;
                o.AutoQueueDeclare = false;
                o.Rabbit = f => f.Uri = new Uri(Environment.GetEnvironmentVariable("MQ_TEST_RABBIT")!);
            }, [typeof(StockConsumer).Assembly], [new DbTransactionTypeFilter((_, _) =>
                (true, new ConsumerOptions { Queue = Queue, Qos = 1 }))]);
            builder.Services.AddMaomiMQTransactionMySql();
            builder.Services.AddMaomiMQTransactionPostgres();
            builder.Services.AddMaomiMQTransactionSqlServer();
            builder.Services.AddMaomiMQTransaction(o =>
            {
                o.ProviderName = Provider;
                o.Connection = _ => Connect();
                o.AutoCreateTable = true;
                o.Publisher = Get<Models.IMQTransactionOptions>().Publisher;
                o.Consumer = Get<Models.IMQTransactionOptions>().Consumer;
            });

            await Register(101);
            using var host = builder.Build();
            await host.StartAsync();
            try
            {
                await WaitFor($"SELECT COUNT(*) FROM {Inbox} WHERE status=2 AND message_id=101", 1);
                await Get<IMessagePublisher>().PublishAsync("", Queue, new Order(101, "duplicate"), p => p.MessageId = "101");
                await Get<IMessagePublisher>().PublishAsync("", Queue, new Order(102, "next"), p => p.MessageId = "102");
                await WaitFor($"SELECT COUNT(*) FROM {Inbox} WHERE status=2", 2);
                Assert.Equal(3, _attempts);
                Assert.Equal(85, await Sql($"SELECT qty FROM {Stock}"));
                Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=2"));
            }
            finally
            {
                await host.StopAsync();
            }
            Assert.Null(await _channel.BasicGetAsync(Queue, true));
        }
        finally
        {
            await _channel.QueueDeleteAsync(Queue, ifUnused: false, ifEmpty: false);
        }
    }

    [LiveFact]
    public async Task EventMiddlewareJoinsAmbientRollbackAndRedelivery()
    {
        var middleware = ActivatorUtilities.CreateInstance<TransactionEventMiddleware<Order>>(_scope.ServiceProvider);
        Task Handle() => middleware.ExecuteAsync(_header, new Order(101, "event"),
            (_, _, _) => Sql($"UPDATE {Stock} SET qty=qty-5"));

        using (var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.Serializable }, TransactionScopeAsyncFlowOption.Enabled))
        {
            await Handle();
        }

        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
        await Handle();
        await Handle();
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
    }
}
