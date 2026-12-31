// <copyright file="EfBrokerTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotPulsar;
using DotPulsar.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests;

/// <summary>
/// Recover a committed EF outbox after restart, then publish a follow-up from the inbox transaction.<br />
/// 验证 EF 发件箱重启恢复，以及收件事务内的下游事件发布.
/// </summary>
public sealed class EfBrokerTests
{
    private readonly string _name = "ef_" + Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid _created = Guid.NewGuid();
    private readonly Guid _paid = Guid.NewGuid();
    private int _attempts;

    [LiveFact]
    public async Task RestartThenRollbackAndRedeliverWithAtomicFollowUp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var path = $"admin/v2/persistent/public/default/{_name}";
        using var admin = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")!),
            Timeout = TimeSpan.FromSeconds(8),
        };
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable))
        {
            SearchPath = _name,
            Pooling = false,
        };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {_name}";
        await command.ExecuteNonQueryAsync(token);
        try
        {
            command.CommandText = "CREATE TABLE effects (id uuid PRIMARY KEY)";
            await command.ExecuteNonQueryAsync(token);
            // Dispose the first service provider before anything can be published.
            // 写入方提交后直接退出，交给全新的服务容器接管发布.
            await using (var writer = Services(settings.ConnectionString, false))
            {
                var dispatcher = writer.GetRequiredService<IPulsarOutboxDispatcher>();
                await dispatcher.EnsureCreatedAsync(token);
                await using var db = await writer.GetRequiredService<IDbContextFactory<Orders>>().CreateDbContextAsync(token);
                await using var tx = await db.Database.BeginTransactionAsync(token);
                db.Add(new Effect(_created));
                await db.SaveChangesAsync(token);
                await writer.GetRequiredService<IPulsarOutbox>().EnqueueAsync(db, "orders", "created",
                    new PulsarOutboxMetadata { EventId = _created, Key = _name }, token);
                await tx.CommitAsync(token);
            }

            await using var worker = Services(settings.ConnectionString, true);
            var hosts = worker.GetServices<IHostedService>().ToArray();
            try
            {
                foreach (var host in hosts)
                {
                    await host.StartAsync(token);
                }

                await _done.Task.WaitAsync(token);
                command.CommandText = "SELECT count(*) FROM maomi_pulsar_outbox WHERE status=2 AND broker_id IS NOT NULL";
                while (!Equals(2L, await command.ExecuteScalarAsync(token)))
                {
                    await Task.Delay(50, token);
                }

                while (true)
                {
                    using var stats = await admin.GetFromJsonAsync<JsonDocument>(path + "/stats?getPreciseBacklog=true", token);
                    var sub = stats!.RootElement.GetProperty("subscriptions").GetProperty("billing");
                    if (sub.GetProperty("unackedMessages").GetInt64() == 0 && sub.GetProperty("msgBacklog").GetInt64() == 0)
                    {
                        break;
                    }

                    await Task.Delay(100, token);
                }

                Assert.Equal(2, _attempts);
                foreach (var table in new[] { "effects", "maomi_pulsar_outbox", "maomi_pulsar_inbox" })
                {
                    command.CommandText = $"SELECT count(*) FROM {table}";
                    Assert.Equal(2L, await command.ExecuteScalarAsync(token));
                }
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
            command.CommandText = $"DROP SCHEMA {_name} CASCADE";
            await command.ExecuteNonQueryAsync();
            using var delete = await admin.DeleteAsync(path + "?force=true");
            if (delete.StatusCode != HttpStatusCode.NotFound)
            {
                delete.EnsureSuccessStatusCode();
            }
        }
    }

    private ServiceProvider Services(string cs, bool worker)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<Orders>(o => o.UseNpgsql(cs));
        services.AddSingleton(this);
        services.AddMaomiPulsar("shop", p =>
        {
            var topic = $"persistent://public/default/{_name}";
            p.Client.ServiceUrl(new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")!));
            p.Producer("orders", topic, Schema.String);
            if (worker)
            {
                p.Subscribe<string, Billing>(topic, "billing", Schema.String, failureDelay: TimeSpan.Zero);
            }
        });
        services.AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(cs), options =>
        {
            options.Route<string>("orders", "shop", "orders");
            options.EnableDispatcher = worker;
            options.AutoCreateTables = false;
            options.PollInterval = TimeSpan.FromMilliseconds(100);
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class Orders(DbContextOptions<Orders> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<Effect>().ToTable("effects").Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
    }

    private sealed class Billing(EfBrokerTests test, IDbContextFactory<Orders> factory, IPulsarInbox inbox, IPulsarOutbox outbox)
        : IPulsarConsumer<string>
    {
        public async Task ConsumeAsync(PulsarConsumeContext<string> context)
        {
            try
            {
                var id = context.Message.GetPulsarEventId();
                Assert.Equal(test._name, context.Message.Key);
                await inbox.ConsumeOnceAsync(factory, context.GetPulsarInboxScope(test._name), id, async (db, ct) =>
                {
                    if (id == test._created)
                    {
                        Assert.Equal("created", context.Message.Value());
                        db.Add(new Effect(test._paid));
                        await db.SaveChangesAsync(ct);
                        await outbox.EnqueueAsync(db, "orders", "paid", new PulsarOutboxMetadata { EventId = test._paid, Key = test._name }, ct);
                        if (Interlocked.Increment(ref test._attempts) == 1)
                        {
                            throw new RetryException();
                        }
                    }
                    else
                    {
                        Assert.Equal(test._paid, id);
                        Assert.Equal("paid", context.Message.Value());
                        Assert.True(await db.Set<Effect>().AnyAsync(e => e.Id == id, ct));
                    }
                }, context.CancellationToken);
                if (id == test._paid)
                {
                    test._done.TrySetResult();
                }
            }
            catch (Exception ex) when (ex is not RetryException)
            {
                test._done.TrySetException(ex);
                throw;
            }
        }
    }

    private sealed class RetryException : Exception;

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (new[] { PostgresFactAttribute.Variable, "MAOMI_PULSAR_URL", "MAOMI_PULSAR_ADMIN_URL" }.Any(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))))
            {
                Skip = "Requires a dedicated PostgreSQL database and Pulsar broker with admin endpoint.";
            }
        }
    }
}
