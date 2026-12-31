using Maomi.MQ.Transaction.Backgroud;
using Maomi.MQ.Transaction.EFCore;
using Maomi.MQ.Transaction.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    [LiveFact]
    public async Task OfflineRegistrationAndFirstConnectionFailureRecoverInSameProcess()
    {
        await Declare();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaomiMQ(o =>
        {
            o.AppName = "offline";
            o.WorkId = 8;
            o.Rabbit = factory => { factory.HostName = "127.0.0.1"; factory.Port = 1; };
        }, []);
        services.AddMaomiMQTransactionMySql();
        services.AddMaomiMQTransactionPostgres();
        services.AddMaomiMQTransactionSqlServer();
        services.AddMaomiMQTransaction(o =>
        {
            o.ProviderName = Provider;
            o.Connection = _ => Connect();
            o.AutoCreateTable = true;
            o.Publisher = Get<IMQTransactionOptions>().Publisher;
            o.Consumer = Get<IMQTransactionOptions>().Consumer;
        });
        await using var root = services.BuildServiceProvider(validateScopes: true);
        await using var scope = root.CreateAsyncScope();
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>().CreateDBTransaction(db, tx);
        await Debit(db, tx, default);
        await publisher.PublishAsync("", Queue, new Order(101, "offline"), p => p.MessageId = "101");
        await tx.CommitAsync();
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=0"));

        using var worker = ActivatorUtilities.CreateInstance<PublisherBackgroundService>(root);
        await worker.StartAsync(default);
        try
        {
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=3 AND retry_count>0", 1);
            var factory = (ConnectionFactory)root.GetRequiredService<MqOptions>().ConnectionFactory;
            factory.Uri = new Uri(Environment.GetEnvironmentVariable("MQ_TEST_RABBIT")!);
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2", 1);
            Assert.Equal("101", (await _channel.BasicGetAsync(Queue, true))?.BasicProperties.MessageId);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [LiveFact]
    public async Task ChainedOutboxAndStockRollbackTogetherOnCancellation()
    {
        await Declare();
        using var source = new CancellationTokenSource();
        async Task Reserve(bool cancel)
        {
            await Barrier.ExecuteInBarrierAsync("stock", _header, async (db, tx, ct) =>
            {
                await Debit(db, tx, ct);
                await Publisher.RegisterAsync(db, tx, "", Queue, new Order(201, "reserved"),
                    new BasicProperties { MessageId = "201", Persistent = true }, ct);
                if (cancel) source.Cancel();
                ct.ThrowIfCancellationRequested();
            }, cancel ? source.Token : default);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reserve(true));
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
        await Reserve(false);
        await Reserve(false);
        await WithWorkers<PublisherBackgroundService>(1, () => WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2", 1));
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal("201", (await _channel.BasicGetAsync(Queue, true))?.BasicProperties.MessageId);
        Assert.Null(await _channel.BasicGetAsync(Queue, true));
    }

    [LiveFact]
    public async Task ImmediateDeliveryUsesSnapshotEvenIfCallerReusesProperties()
    {
        await Declare();
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var data = new byte[] { 1, 2, 3 };
        var properties = new BasicProperties
        {
            MessageId = "101",
            Headers = new Dictionary<string, object?> { ["tenant"] = data }
        };
        var pending = await Publisher.RegisterAsync(db, tx, "", Queue, new Order(101, "original"), properties);
        data[0] = 9;
        properties.MessageId = "102";
        await tx.CommitAsync();
        await pending.PublishAsync();
        var delivery = await _channel.BasicGetAsync(Queue, true);
        Assert.NotNull(delivery);
        Assert.Equal("101", delivery.BasicProperties.MessageId);
        Assert.True(delivery.BasicProperties.Persistent);
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])delivery.BasicProperties.Headers!["tenant"]!);
    }

    [LiveFact]
    public async Task EfCoreDuplicateRegistrationRollsBackBusinessSql()
    {
        await Register(101);
        var db = Get<MaomiMQTransactionDbContext>();
        var ef = Get<IEfCoreTransactionService>();
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => ef.ExecuteAndRegisterAsync(
            db, (ctx, ct) => SetStockAsync(ctx, 0, ct),
            "", Queue, new Order(101, "duplicate"), new BasicProperties { MessageId = "101" }));
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
    }

    [LiveFact]
    public async Task EfCoreFailureInsideOuterTransactionPreservesOnlyEarlierWork()
    {
        var db = Get<MaomiMQTransactionDbContext>();
        var ef = Get<IEfCoreTransactionService>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await SetStockAsync(db, 80);
        await Assert.ThrowsAsync<ApplicationException>(() => ef.ExecuteInBarrierAsync(db, "stock", _header, async (ctx, ct) =>
        {
            await SetStockAsync(ctx, 0, ct);
            throw new ApplicationException();
        }));
        await tx.CommitAsync();
        Assert.Equal(80, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
    }

    [LiveFact]
    public async Task TimeRetentionOnlyDeletesExpiredSuccesses()
    {
        var options = (MQTransactionOptions)Get<IMQTransactionOptions>();
        options.Cleanup = new MQTransactionCleanupOptions { Enabled = true, KeepCompletedDays = 2, DeleteBatchSize = 1 };
        for (var id = 1; id <= 4; id++)
        {
            await Register(id);
            await Barrier.ExecuteInBarrierAsync("stock", _header with { Id = id.ToString() }, Debit);
            if (id != 1) Assert.True(await Publisher.MarkAsSucceededAsync(id));
        }

        await Sql($"UPDATE {Inbox} SET status=3 WHERE message_id=1");
        foreach (var table in new[] { Inbox, Outbox })
            await Sql($"UPDATE {table} SET update_time='2020-01-01' WHERE message_id<4");

        await WithWorkers<CleanupBackgroundService>(1, () => WaitFor($"SELECT COUNT(*) FROM {Inbox}", 2));
        foreach (var table in new[] { Inbox, Outbox })
            Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {table} WHERE message_id IN (1,4)"));
    }

    [LiveFact]
    public async Task CustomTablesAreReadyWhenStartReturns()
    {
        await Sql($"DROP TABLE {Outbox}, {Inbox}");
        var options = (MQTransactionOptions)Get<IMQTransactionOptions>();
        options.AutoCreateTable = true;
        await WithWorkers<PublisherBackgroundService>(1, async () =>
        {
            Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
            Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
            if (Provider == "postgres")
            {
                Assert.Equal(5, await Sql($"SELECT COUNT(*) FROM pg_indexes WHERE tablename IN ('{Outbox}', '{Inbox}')"));
            }
        });
    }
}
