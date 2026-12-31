// <copyright file="AdapterBrokerTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotPulsar;
using DotPulsar.Abstractions;
using DotPulsar.Extensions;
using FastEndpoints;
using Maomi.MQ.Pulsar.FastEndpoints;
using Maomi.MQ.Pulsar.MediatR;
using MediatR;
using MediatR.Registration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.IntegrationTests;

/// <summary>
/// Exercise all six handler paths with a real broker and a dedicated database.<br />
/// 使用真实 Broker 和专用数据库验证六条处理路径.
/// </summary>
public sealed class AdapterBrokerTests
{
    private const string Postgres = "MAOMI_PULSAR_TX_POSTGRES";
    private const string MySql = "MAOMI_PULSAR_TX_MYSQL";
    private const string SqlServer = "MAOMI_PULSAR_TX_SQLSERVER";
    private static readonly string[] Names = ["command", "notification", "request-meta", "notification-meta", "fe-command", "fe-event"];
    private readonly string _table = "pt_" + Guid.NewGuid().ToString("N");
    private readonly Order[] _orders = Enumerable.Range(1, 12).Select(i => new Order(i, Guid.NewGuid(), $"订单-{i}")).ToArray();
    private readonly ConcurrentDictionary<string, int> _attempts = new();
    private readonly TaskCompletionSource<Exception> _error = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<DbConnection> _open = null!;
    private int _committed;
    private int _duplicates;

    [LiveFact(Postgres)]
    public Task PostgreSqlHandlers() => Run(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(Environment.GetEnvironmentVariable(Postgres)));

    [LiveFact(MySql)]
    public Task MySqlHandlers() => Run(PulsarDatabase.MySql, () => new MySqlConnection(Environment.GetEnvironmentVariable(MySql)));

    [LiveFact(SqlServer)]
    public Task SqlServerHandlers() => Run(PulsarDatabase.SqlServer, () => new SqlConnection(Environment.GetEnvironmentVariable(SqlServer)));

    private async Task Run(PulsarDatabase database, Func<DbConnection> factory)
    {
        _open = factory;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var path = $"admin/v2/persistent/public/default/{_table}";
        using var admin = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")!),
            Timeout = TimeSpan.FromSeconds(8),
        };
        await using var db = factory();
        await db.OpenAsync(token);
        await using var sql = db.CreateCommand();
        sql.CommandText = $"CREATE TABLE {_table} (consumer_name VARCHAR(40), order_no INT, PRIMARY KEY(consumer_name,order_no))";
        await sql.ExecuteNonQueryAsync(token);
        try
        {
            await using var provider = Register(database);
            var dispatcher = provider.GetRequiredService<IPulsarOutboxDispatcher>();
            await dispatcher.EnsureCreatedAsync(token);
            sql.CommandText = "SELECT COUNT(*) FROM maomi_pulsar_outbox WHERE status IN (0, 1)";
            Assert.Equal(0, Convert.ToInt32(await sql.ExecuteScalarAsync(token)));
            var hosts = provider.GetServices<IHostedService>().ToArray();
            try
            {
                foreach (var host in hosts)
                {
                    await host.StartAsync(token);
                }

                await WaitForSubscriptions(admin, path, token);
                var outbox = provider.GetRequiredService<IPulsarOutbox>();
                await using (var tx = await db.BeginTransactionAsync(token))
                {
                    foreach (var order in _orders)
                    {
                        await outbox.EnqueueAsync(tx, "orders", order, new PulsarOutboxMetadata
                        {
                            EventId = order.Id,
                            Key = order.Text,
                            Properties = new Dictionary<string, string> { ["origin"] = "shop" },
                        }, token);
                    }

                    await tx.CommitAsync(token);
                }

                // Two send loops compete for the same rows without holding connections across sends.
                // 两个发送任务竞争同一组记录，等待回执时不占用数据库连接.
                await Task.WhenAll(Drain(), Drain());
                async Task Drain()
                {
                    while (await dispatcher.DispatchOnceAsync(token))
                    {
                        token.ThrowIfCancellationRequested();
                    }
                }

                await WaitForSubscriptions(admin, path, token, _orders.Length * Names.Length);
                var first = _orders[0];
                var producer = provider.GetRequiredKeyedService<IPulsarConnection>("shop").GetProducer<Order>("orders");
                await producer.SendAsync(first, new MessageMetadata
                {
                    Key = first.Text,
                    ["origin"] = "shop",
                    [PulsarTransactionExtensions.EventIdProperty] = first.Id.ToString("N"),
                }, token);
                await WaitForSubscriptions(admin, path, token, _orders.Length * Names.Length, Names.Length);
                Assert.Equal(_orders.Length * Names.Length, _committed);
                Assert.Equal(Names.Length, _duplicates);
                foreach (var name in Names)
                {
                    Assert.Equal(3, _attempts[name]);
                }

                sql.CommandText = $"SELECT COUNT(*) FROM {_table}";
                Assert.Equal(_committed, Convert.ToInt32(await sql.ExecuteScalarAsync(token)));
                sql.CommandText = $"SELECT COUNT(DISTINCT broker_id) FROM maomi_pulsar_outbox WHERE status=2 AND route='orders' AND id IN ({Ids()})";
                Assert.Equal(_orders.Length, Convert.ToInt32(await sql.ExecuteScalarAsync(token)));
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                foreach (var host in hosts.Reverse())
                {
                    await host.StopAsync(stop.Token);
                }
            }
        }
        finally
        {
            using var response = await admin.DeleteAsync(path + "?force=true");
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
            }

            sql.CommandText = $"DROP TABLE {_table}";
            await sql.ExecuteNonQueryAsync();
            foreach (var table in new[] { "maomi_pulsar_inbox", "maomi_pulsar_outbox" })
            {
                sql.CommandText = $"DELETE FROM {table} WHERE id IN ({Ids()})";
                await sql.ExecuteNonQueryAsync();
            }
        }
    }

    private string Ids() => string.Join(",", _orders.Select(order => $"'{order.Id:N}'"));

    private ServiceProvider Register(PulsarDatabase database)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ServiceRegistrar.AddRequiredServices(services, new MediatRServiceConfiguration());
        services.AddPulsarFastEndpoints();
        services.AddSingleton(this);
        services.AddScoped<IRequestHandler<Order>, DirectHandler>();
        services.AddScoped<INotificationHandler<Order>, DirectHandler>();
        services.AddScoped<IRequestHandler<PulsarRequest<Order>>, ContextHandler>();
        services.AddScoped<INotificationHandler<PulsarNotification<Order>>, ContextHandler>();
        services.AddScoped<ICommandHandler<Order>, EndpointHandler>();
        services.AddScoped<IEventHandler<Order>, EndpointHandler>();
        services.AddMaomiPulsarTransactions(database, _open, o =>
        {
            o.AutoCreateTables = false;
            o.EnableDispatcher = false;
            o.Route<Order>("orders", "shop", "orders");
        });
        services.AddMaomiPulsar("shop", o =>
        {
            var topic = $"persistent://public/default/{_table}";
            o.Client.ServiceUrl(new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")!));
            var schema = Schema.Json<Order>();
            o.Producer("orders", topic, schema);
            o.Subscribe<Order, PulsarCommandConsumer<Order>>(topic, Names[0], schema);
            o.Subscribe<Order, PulsarNotificationConsumer<Order>>(topic, Names[1], schema);
            o.Subscribe<Order, PulsarContextCommandConsumer<Order>>(topic, Names[2], schema, 2, c => c.SubscriptionType = SubscriptionType.KeyShared);
            o.SubscribeAdaptive<Order, PulsarContextNotificationConsumer<Order>>(topic, Names[3], schema, 3, new PulsarAutoTuneOptions());
            o.Subscribe<Order, PulsarFastEndpointsCommandConsumer<Order>>(topic, Names[4], schema, 2, c => c.SubscriptionType = SubscriptionType.KeyShared);
            o.SubscribeAdaptive<Order, PulsarFastEndpointsEventConsumer<Order>>(topic, Names[5], schema, 3, new PulsarAutoTuneOptions());
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task WaitForSubscriptions(HttpClient admin, string path, CancellationToken token, int committed = 0, int duplicates = 0)
    {
        while (true)
        {
            if (_error.Task.IsCompleted)
            {
                throw await _error.Task;
            }

            using var response = await admin.GetAsync(path + "/stats?getPreciseBacklog=true", token);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                using var stats = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
                var subscriptions = stats!.RootElement.GetProperty("subscriptions");
                if (_committed >= committed && _duplicates >= duplicates && Names.All(name =>
                    subscriptions.TryGetProperty(name, out var sub) && sub.GetProperty("consumers").GetArrayLength() > 0 &&
                    sub.GetProperty("msgBacklog").GetInt64() == 0 && sub.GetProperty("unackedMessages").GetInt64() == 0))
                {
                    return;
                }
            }

            await Task.Delay(100, token);
        }
    }

    private async Task Handle(IPulsarInbox inbox, string name, Order order, CancellationToken token, IMessage<Order>? message = null)
    {
        try
        {
            Assert.Equal(_orders[order.Number - 1], order);
            if (message != null)
            {
                Assert.Equal(order.Id, message.GetPulsarEventId());
                Assert.Equal(order.Text, message.Key);
                Assert.Equal("shop", message.Properties["origin"]);
            }

            var attempt = order.Number == 1 ? _attempts.AddOrUpdate(name, 1, (_, previous) => previous + 1) : 1;
            await using var db = _open();
            await db.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (!await inbox.TryEnterAsync(tx, $"{_table}/{name}", order.Id, token))
            {
                await tx.RollbackAsync(token);
                Interlocked.Increment(ref _duplicates);
                return;
            }

            await using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"INSERT INTO {_table} (consumer_name, order_no) VALUES (@name, @number)";
            var consumer = command.CreateParameter();
            consumer.ParameterName = "@name";
            consumer.Value = name;
            command.Parameters.Add(consumer);
            var number = command.CreateParameter();
            number.ParameterName = "@number";
            number.Value = order.Number;
            command.Parameters.Add(number);
            await command.ExecuteNonQueryAsync(token);
            if (order.Number == 1 && attempt == 1)
            {
                throw new RollbackException();
            }

            await tx.CommitAsync(token);
            Interlocked.Increment(ref _committed);
        }
        catch (Exception ex) when (ex is not RollbackException)
        {
            _error.TrySetResult(ex);
            throw;
        }
    }

    public sealed record Order(int Number, Guid Id, string Text) : ICommand, IEvent, IRequest, INotification;

    private sealed class RollbackException : Exception;

    private sealed class DirectHandler(AdapterBrokerTests test, IPulsarInbox inbox) : IRequestHandler<Order>, INotificationHandler<Order>
    {
        Task IRequestHandler<Order>.Handle(Order order, CancellationToken ct) => test.Handle(inbox, Names[0], order, ct);
        Task INotificationHandler<Order>.Handle(Order order, CancellationToken ct) => test.Handle(inbox, Names[1], order, ct);
    }

    private sealed class ContextHandler(AdapterBrokerTests test, IPulsarInbox inbox)
        : IRequestHandler<PulsarRequest<Order>>, INotificationHandler<PulsarNotification<Order>>
    {
        public Task Handle(PulsarRequest<Order> request, CancellationToken ct) =>
            test.Handle(inbox, request.Subscription, request.Message.Value(), ct, request.Message);

        public Task Handle(PulsarNotification<Order> notice, CancellationToken ct) =>
            test.Handle(inbox, notice.Subscription, notice.Message.Value(), ct, notice.Message);
    }

    private sealed class EndpointHandler(AdapterBrokerTests test, IPulsarInbox inbox, PulsarFastEndpointsContext<Order> delivery)
        : ICommandHandler<Order>, IEventHandler<Order>
    {
        public Task ExecuteAsync(Order order, CancellationToken ct) => test.Handle(inbox, delivery.Subscription, order, ct, delivery.Message);
        public Task HandleAsync(Order order, CancellationToken ct) => test.Handle(inbox, delivery.Subscription, order, ct, delivery.Message);
    }

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute(string connection)
        {
            if (new[] { connection, "MAOMI_PULSAR_URL", "MAOMI_PULSAR_ADMIN_URL" }.Any(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))))
            {
                Skip = "Requires Pulsar, its admin endpoint and a dedicated test database.";
            }
        }
    }
}
