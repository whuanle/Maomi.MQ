using System.Data.Common;
using System.Text.Json;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.EFCore;
using Maomi.MQ.Transaction.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Npgsql;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests : IAsyncLifetime
{
#if NET8_0
    private const string DatabaseVariable = "MQ_TEST_SQLSERVER";
    private static readonly string Provider = "sqlserver";
    private DbConnection Connect() => new Microsoft.Data.SqlClient.SqlConnection(_connectionString);
#elif NET9_0
    private const string DatabaseVariable = "MQ_TEST_MYSQL";
    private static readonly string Provider = "mysql";
    private DbConnection Connect() => new MySqlConnection(_connectionString);
#else
    private const string DatabaseVariable = "MQ_TEST_POSTGRES";
    private static readonly string Provider = "postgres";
    private DbConnection Connect() => new NpgsqlConnection(_connectionString);
#endif
    private readonly string _connectionString = Environment.GetEnvironmentVariable(DatabaseVariable)!;
    private readonly string _prefix = "tx_" + Guid.NewGuid().ToString("N")[..14];
    private readonly MessageHeader _header = new() { Id = "101", RoutingKey = "orders" };
    private string Inbox => _prefix + "_inbox";
    private string Outbox => _prefix + "_outbox";
    private string Stock => _prefix + "_stock";
    private string Queue => _prefix + "_orders";
    private ServiceProvider _root = null!;
    private AsyncServiceScope _scope;
    private IChannel _channel = null!;
    private ITransactionBarrierService Barrier => Get<ITransactionBarrierService>();
    private ITransactionOutboxService Publisher => Get<ITransactionOutboxService>();
    private T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DatabaseVariable)) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MQ_TEST_RABBIT")))
                Skip = $"Set {DatabaseVariable} and MQ_TEST_RABBIT to run against isolated services.";
        }
    }

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaomiMQ(o =>
        {
            o.AppName = "transaction-tests";
            o.WorkId = 6;
            o.Rabbit = factory => factory.Uri = new Uri(Environment.GetEnvironmentVariable("MQ_TEST_RABBIT")!);
        }, []);
        services.AddMaomiMQTransaction(o =>
        {
            o.ProviderName = Provider;
            o.Connection = _ => Connect();
            o.Publisher = new MQPublisherTransactionOptions
            {
                TableName = Outbox, MaxRetry = 3, MaxErrorLength = 128, MaxFetchCountPerLoop = 8,
                ScanDbInterval = TimeSpan.FromMilliseconds(50), LockTimeout = TimeSpan.FromSeconds(10),
                RetryInterval = (_, _, _, _) => TimeSpan.FromMilliseconds(250)
            };
            o.Consumer = new MQConsumerTransactionOptions
            {
                TableName = Inbox, MaxErrorLength = 128, ProcessingTimeout = TimeSpan.FromSeconds(10)
            };
            o.Cleanup = new MQTransactionCleanupOptions { Enabled = true, MaxCompletedCount = 2, DeleteBatchSize = 2 };
        });
#if NET8_0
        services.AddMaomiMQTransactionEFCore((_, o) => o.UseSqlServer(_connectionString));
#elif NET9_0
        services.AddMaomiMQTransactionEFCore((_, o) => o.UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0))));
#else
        services.AddMaomiMQTransactionEFCore((_, o) => o.UseNpgsql(_connectionString));
#endif
        _root = services.BuildServiceProvider(validateScopes: true);
        _scope = _root.CreateAsyncScope();
        await using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        await Get<IDatabaseProvider>().EnsureTablesExistAsync(cmd);
        await Sql($"CREATE TABLE {Stock} (id int PRIMARY KEY, qty int NOT NULL)");
        await Sql($"INSERT INTO {Stock} VALUES (1, 100)");
        _channel = await Get<Pool.ConnectionPool>().Get().Connection.CreateChannelAsync();
    }

    public async Task DisposeAsync()
    {
        if (_channel != null) await _channel.DisposeAsync();
        await _scope.DisposeAsync();
        await _root.DisposeAsync();
        await Sql($"DROP TABLE IF EXISTS {Stock}, {Outbox}, {Inbox}");
    }

    private async Task<int> Sql(string sql)
    {
        await using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private Task SetStockAsync(DbContext db, int qty, CancellationToken token = default)
    {
        // Only the generated table identifier is interpolated. EF binds the quantity.
        var sql = $"UPDATE {Stock} SET qty={{0}} WHERE id=1";
        return db.Database.ExecuteSqlRawAsync(sql, new object[] { qty }, token);
    }

    private async Task Debit(DbConnection db, DbTransaction tx, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE {Stock} SET qty = qty - 5 WHERE id = 1";
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(token));
    }

    private async Task<ITransactionOutboxPublisher> Register(int id, bool rollback = false)
    {
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Debit(db, tx, default);
        var pending = await Publisher.RegisterAsync(db, tx, "", Queue, new Order(id, "猫咪 🐱"),
            new BasicProperties { MessageId = id.ToString(), Persistent = true, CorrelationId = "order-" + id,
                Headers = new Dictionary<string, object?> { ["tenant"] = new byte[] { 1, 2, 3 } } });
        if (rollback) await tx.RollbackAsync();
        else await tx.CommitAsync();
        return pending;
    }

    private Task Declare() => _channel.QueueDeclareAsync(Queue, durable: false, exclusive: true, autoDelete: true);
    private sealed record Order(int Id, string Label);

    [LiveFact]
    public async Task FailedDebitRollsBackAndCanBeRetried()
    {
        await Assert.ThrowsAsync<ApplicationException>(() => Barrier.ExecuteInBarrierAsync("stock", _header, async (db, tx, ct) =>
        {
            await Debit(db, tx, ct);
            throw new ApplicationException("库存服务失败");
        }));
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        var pattern = Provider == "sqlserver" ? "N'%库存%'" : "'%库存%'";
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=3 AND last_error LIKE {pattern}"));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Barrier.ExecuteInBarrierAsync("stock", _header, Debit)));
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
    }

    [LiveFact]
    public async Task ConcurrentRedeliveryDebitsOncePerConsumer()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Barrier.ExecuteInBarrierAsync("stock", _header, Debit)));
        await Barrier.ExecuteInBarrierAsync("audit", _header, Debit);
        Assert.Equal(90, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2"));
    }

    [LiveFact]
    public async Task UnroutableMessageMustNotBeMarkedDelivered()
    {
        var pending = await Register(101);
        await Assert.ThrowsAsync<RabbitMQ.Client.Exceptions.PublishReturnException>(() => pending.PublishAsync());
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=3 AND retry_count=1 AND lock_id=''"));
    }

    [LiveFact]
    public async Task CommitAndRollbackControlRealDelivery()
    {
        await Declare();
        await (await Register(100, rollback: true)).PublishAsync();
        var pending = await Register(101);
        await Task.WhenAll(pending.PublishAsync(), pending.PublishAsync());
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=2"));
        var delivery = await _channel.BasicGetAsync(Queue, autoAck: false);
        Assert.NotNull(delivery);
        Assert.Equal(new Order(101, "猫咪 🐱"), JsonSerializer.Deserialize<Order>(delivery.Body.Span));
        Assert.Equal("101", delivery.BasicProperties.MessageId);
        await Barrier.ExecuteInBarrierAsync("stock", delivery.BasicProperties.GetMessageHeader(), Debit);
        await _channel.BasicNackAsync(delivery.DeliveryTag, false, requeue: true);
        var repeat = await _channel.BasicGetAsync(Queue, autoAck: false);
        Assert.NotNull(repeat);
        Assert.True(repeat.Redelivered);
        await Barrier.ExecuteInBarrierAsync("stock", new MessageHeader { Id = repeat.BasicProperties.MessageId! }, Debit);
        await _channel.BasicAckAsync(repeat.DeliveryTag, false);
        Assert.Equal(90, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Null(await _channel.BasicGetAsync(Queue, true));
    }
}
