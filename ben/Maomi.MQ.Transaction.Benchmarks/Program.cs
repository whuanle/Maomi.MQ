using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Maomi.MQ;
using Maomi.MQ.Pool;
using Maomi.MQ.Transaction;
using Maomi.MQ.Transaction.Backgroud;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 1 || args[0] is not ("mysql" or "postgres" or "sqlserver"))
    throw new ArgumentException("Specify mysql|postgres|sqlserver [orders] [dispatchers] [rounds] [mixed|backlog] [consumers]");

var provider = args[0];
int Number(int i, int fallback, int max) =>
    args.Length <= i ? fallback : Math.Clamp(int.Parse(args[i]), 1, max);
int orders = Number(1, 2000, 100000), workers = Number(2, 4, 32), rounds = Number(3, 3, 20);
var mode = args.ElementAtOrDefault(4) ?? "mixed";
if (mode is not ("mixed" or "backlog")) throw new ArgumentException("Expected mixed or backlog");
bool mixed = mode == "mixed";
int consumers = Number(5, 12, 64);
string Env(string key) => Environment.GetEnvironmentVariable(key) ?? throw new ArgumentException($"Missing {key}");
string cs = Env("MQ_TEST_" + provider.ToUpperInvariant());
var rabbit = new Uri(Env("MQ_TEST_RABBIT"));
DbConnection Connect() => provider switch
{
    "mysql" => new MySqlConnection(cs),
    "sqlserver" => new Microsoft.Data.SqlClient.SqlConnection(cs),
    _ => new NpgsqlConnection(cs)
};

for (int round = 0; round <= rounds; round++)
    await RunAsync(round, round == 0 ? Math.Min(orders, 200) : orders);

async Task RunAsync(int round, int count)
{
    string prefix = "load_" + Guid.NewGuid().ToString("N")[..16];
    string queue = prefix + "_q", inbox = prefix + "_in", outbox = prefix + "_out";
    string ledger = prefix + "_orders", stock = prefix + "_stock";
    const int skus = 64;
    var services = new ServiceCollection();
    services.AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
    services.AddMaomiMQ(o =>
    {
        o.AppName = "stock-load";
        o.WorkId = 9;
        o.Rabbit = factory => factory.Uri = rabbit;
    }, []);
    services.AddMaomiMQTransactionMySql();
    services.AddMaomiMQTransactionPostgres();
    services.AddMaomiMQTransactionSqlServer();
    services.AddMaomiMQTransaction(o =>
    {
        o.ProviderName = provider;
        o.Connection = _ => Connect();
        o.Publisher = new MQPublisherTransactionOptions
        {
            TableName = outbox,
            DispatchConcurrency = workers,
            MaxFetchCountPerLoop = 32,
            ScanDbInterval = TimeSpan.FromMilliseconds(20)
        };
        o.Consumer = new MQConsumerTransactionOptions { TableName = inbox };
    });

    await using var root = services.BuildServiceProvider(validateScopes: true);
    await using var admin = Connect();
    await admin.OpenAsync();
    await using var scope = root.CreateAsyncScope();
    using var schema = admin.CreateCommand();
    await scope.ServiceProvider.GetRequiredService<IDatabaseProvider>().EnsureTablesExistAsync(schema);
    async Task<int> Sql(string sql)
    {
        using var cmd = admin.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    var connection = root.GetRequiredService<ConnectionPool>().Get().Connection;
    await using var control = await connection.CreateChannelAsync();
    await control.QueueDeclareAsync(queue, true, false, false, new Dictionary<string,object?> { ["x-expires"] = 300000 });
    using var sender = ActivatorUtilities.CreateInstance<PublisherBackgroundService>(root);
    var stopped = false;
    var channels = new List<IChannel>();
    var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var attempts = new int[count + 1];
    var sentAt = new long[count + 1];
    var endToEnd = new double[count + 1];
    var handler = new double[count + 1];
    var registration = new double[count + 1];
    int deliveries = 0, acked = 0, rolledBack = 0, nacked = 0, active = 0, peak = 0;
    int expected = count + count / 10 + count / 20;
    var clock = new Stopwatch();
    try
    {
        await Sql($"CREATE TABLE {ledger} (id int PRIMARY KEY, hits int NOT NULL)");
        await Sql($"CREATE TABLE {stock} (id int PRIMARY KEY, qty int NOT NULL)");
        await Sql($"INSERT INTO {stock} VALUES " + string.Join(",", Enumerable.Range(0, skus).Select(i => $"({i},{count})")));
        for (int i = 0; i < consumers; i++)
        {
            var ch = await connection.CreateChannelAsync();
            channels.Add(ch);
            await ch.BasicQosAsync(0, 8, false);
            var consumer = new AsyncEventingBasicConsumer(ch);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                var start = Stopwatch.GetTimestamp();
                int running = Interlocked.Increment(ref active);
                while (true)
                {
                    int high = Volatile.Read(ref peak);
                    if (running <= high || Interlocked.CompareExchange(ref peak, running, high) == high) break;
                }

                try
                {
                    Interlocked.Increment(ref deliveries);
                    var msg = JsonSerializer.Deserialize<Order>(delivery.Body.Span)!;
                    var header = delivery.GetMessageHeader();
                    int id = msg.Id;
                    if (id.ToString() != header.Id || msg.Sku != id % skus)
                        throw new InvalidDataException("Order/header mismatch");
                    int attempt = Interlocked.Increment(ref attempts[id]);
                    await using var consume = root.CreateAsyncScope();
                    var barrier = consume.ServiceProvider.GetRequiredService<ITransactionBarrierService>();
                    try
                    {
                        await barrier.ExecuteInBarrierAsync("reserve", header, async (db, tx, token) =>
                        {
                            using var cmd = db.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = $"UPDATE {stock} SET qty=qty-1 WHERE id=@sku";
                            Add(cmd, "sku", msg.Sku);
                            if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Missing SKU");
                            cmd.CommandText = $"UPDATE {ledger} SET hits=hits+1 WHERE id=@id";
                            Add(cmd, "id", id);
                            if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Missing order");
                            if (id % 20 == 0 && attempt == 1) throw new InjectedFailure();
                        }, limit.Token);
                    }
                    catch (InjectedFailure)
                    {
                        Interlocked.Increment(ref rolledBack);
                        await ch.BasicNackAsync(delivery.DeliveryTag, false, true);
                        return;
                    }

                    if (id % 10 == 0 && attempt == (id % 20 == 0 ? 2 : 1))
                    {
                        Interlocked.Increment(ref nacked);
                        await ch.BasicNackAsync(delivery.DeliveryTag, false, true);
                        return;
                    }

                    await ch.BasicAckAsync(delivery.DeliveryTag, false);
                    endToEnd[id] = Stopwatch.GetElapsedTime(sentAt[id]).TotalMilliseconds;
                    handler[id] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Interlocked.Increment(ref acked);
                }
                catch (Exception ex)
                {
                    failed.TrySetException(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            };
            await ch.BasicConsumeAsync(queue, false, consumer);
        }

        if (mixed) await sender.StartAsync(default);
        clock.Start();
        await Parallel.ForEachAsync(Enumerable.Range(1, count),
            new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = limit.Token }, async (id, ct) =>
        {
            sentAt[id] = Stopwatch.GetTimestamp();
            await using var producer = root.CreateAsyncScope();
            await using var db = Connect();
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(ct);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO {ledger} VALUES (@id,0)";
            Add(cmd, "id", id);
            await cmd.ExecuteNonQueryAsync(ct);
            var pending = await producer.ServiceProvider.GetRequiredService<ITransactionOutboxService>()
                .RegisterAsync(db, tx, "", queue, new Order(id, id % skus), new BasicProperties { MessageId = id.ToString() }, ct);
            await tx.CommitAsync(ct);
            registration[id] = Stopwatch.GetElapsedTime(sentAt[id]).TotalMilliseconds;
            if (mixed && id % 4 == 0) await pending.PublishAsync(ct);
        });
        if (!mixed)
        {
            clock.Restart();
            await sender.StartAsync(default);
        }

        while (Volatile.Read(ref acked) < count || Volatile.Read(ref active) != 0 ||
               await Sql($"SELECT COUNT(*) FROM {outbox} WHERE status=2") != count)
        {
            if (failed.Task.IsCompleted) await failed.Task;
            await Task.Delay(5, limit.Token);
        }
        clock.Stop();
        await sender.StopAsync(default);
        stopped = true;
        foreach (var channel in channels) await channel.DisposeAsync();
        channels.Clear();
        if (failed.Task.IsCompleted) await failed.Task;
        int wrong = count - await Sql($"SELECT COUNT(*) FROM {ledger} WHERE hits=1");
        if (await Sql($"SELECT COUNT(*) FROM {stock}") != skus) throw new InvalidDataException("SKU count mismatch");
        int badSku = await Sql($"SELECT COUNT(*) FROM {stock} WHERE qty <> {count} - ({count / skus} + CASE WHEN id BETWEEN 1 AND {count % skus} THEN 1 ELSE 0 END)");
        int completed = await Sql($"SELECT COUNT(*) FROM {inbox} WHERE status=2 AND lock_id=''");
        int published = await Sql($"SELECT COUNT(*) FROM {outbox} WHERE status=2 AND retry_count=0 AND lock_id=''");
        uint remaining = await control.MessageCountAsync(queue);
        if (wrong != 0 || badSku != 0 || completed != count || published != count || remaining != 0 ||
            deliveries != expected || rolledBack != count / 20 || nacked != count / 10 || acked != count ||
            attempts.Skip(1).Where((a, i) => a != 1 + ((i + 1) % 10 == 0 ? 1 : 0) + ((i + 1) % 20 == 0 ? 1 : 0)).Any())
            throw new InvalidDataException($"wrong={wrong} badSku={badSku} completed={completed} published={published} remaining={remaining} deliveries={deliveries}/{expected} rolledBack={rolledBack} nacked={nacked} acked={acked}");

        double P(double[] a, double p) => Math.Round(a.Skip(1).Order().ElementAt((int)Math.Ceiling(count * p)-1), 2);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            provider, mode, round, count, workers, consumers, peak, deliveries, rolledBack,
            nacked, wrong, badSku, remaining, completed, published, ops = Math.Round(count / clock.Elapsed.TotalSeconds, 1),
            registerP95 = P(registration, 0.95), handlerP95 = P(handler, 0.95), handlerP99 = P(handler, 0.99),
            totalP95 = P(endToEnd, 0.95), totalP99 = P(endToEnd, 0.99)
        }));
    }
    finally
    {
        if (!stopped) await sender.StopAsync(default);
        foreach (var channel in channels) await channel.DisposeAsync();
        await control.QueueDeleteAsync(queue, false, false);
        await Sql($"DROP TABLE IF EXISTS {ledger}, {stock}, {inbox}, {outbox}");
    }
}

static void Add(DbCommand cmd, string key, int value)
{
    var parameter = cmd.CreateParameter();
    parameter.ParameterName = key;
    parameter.Value = value;
    cmd.Parameters.Add(parameter);
}

internal sealed record Order(int Id, int Sku);
internal sealed class InjectedFailure : Exception;
