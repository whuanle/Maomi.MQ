// <copyright file="BrokerTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using DotPulsar;
using DotPulsar.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Maomi.MQ.Pulsar.Transaction.IntegrationTests;

public sealed class BrokerTests
{
    [PulsarFact]
    public async Task LostReceiptIsReplayedAndBusinessRollbackIsRedeliveredOncePerSubscription()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        var unique = "pt" + Guid.NewGuid().ToString("N");
        var topic = $"persistent://public/default/{unique}";
        var path = $"admin/v2/persistent/public/default/{unique}";
        using var admin = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")!),
            Timeout = TimeSpan.FromSeconds(8),
        };
        var cs = Environment.GetEnvironmentVariable("MAOMI_PULSAR_TX_POSTGRES");
        await using var root = new NpgsqlConnection(cs);
        await root.OpenAsync(token);
        await using var create = new NpgsqlCommand($"CREATE SCHEMA {unique}", root);
        await create.ExecuteNonQueryAsync(token);
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(cs) { SearchPath = unique, Pooling = false }.ConnectionString;
            await Exercise(connectionString, topic, token);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"DROP SCHEMA {unique} CASCADE", root);
            await cleanup.ExecuteNonQueryAsync();
            using var delete = await admin.DeleteAsync(path + "?force=true");
            if (delete.StatusCode != HttpStatusCode.NotFound)
            {
                delete.EnsureSuccessStatusCode();
            }
        }
    }

    private static async Task Exercise(string cs, string topic, CancellationToken token)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Maomi.MQ.Pulsar",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        var counts = new ConcurrentDictionary<string, long>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, monitor) =>
        {
            if (instrument.Meter.Name == "Maomi.MQ.Pulsar" && instrument.Name.StartsWith("maomi.mq.pulsar.", StringComparison.Ordinal))
            {
                monitor.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "maomi.mq.outcome")
                {
                    counts.AddOrUpdate($"{instrument.Name}/{tag.Value}", value, (_, n) => n + value);
                }
            }
        });
        metrics.Start();
        var observations = new ConcurrentBag<(string Subscription, bool Entered, string Id)>();
        var firstFailure = 0;
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventId = Guid.NewGuid();
        var eventTime = DateTimeOffset.FromUnixTimeMilliseconds(1735689600000);
        var services = new ServiceCollection();
        var trace = default(ActivityTraceId);
        services.AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(cs), o =>
        {
            o.Route<string>("orders-v1", "events", "orders");
            o.PollInterval = TimeSpan.FromMilliseconds(50);
            o.SendTimeout = TimeSpan.FromSeconds(4);
            o.LeaseDuration = TimeSpan.FromSeconds(5);
        });
        services.AddMaomiPulsar("events", o =>
        {
            o.Client.ServiceUrl(new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")!));
            o.Producer("orders", topic, Schema.String);
            o.Subscribe<string, Handler>(topic, "billing", Schema.String, c => c.SubscriptionType = SubscriptionType.KeyShared, failureDelay: TimeSpan.Zero);
            o.Subscribe<string, Handler>(topic, "archive", Schema.String, failureDelay: TimeSpan.Zero);
        });
        services.AddScoped(sp => new Handler(async context =>
        {
            try
            {
                var message = context.Message;
                Assert.Equal(eventId, message.GetPulsarEventId());
                Assert.Equal("订单已付款", message.Value());
                Assert.Equal("order-42", message.Key);
                Assert.Equal(new byte[] { 2, 4 }, message.OrderingKey);
                Assert.Equal(eventTime, message.EventTimeAsDateTimeOffset);
                Assert.Equal("red", message.Properties["tenant"]);
                var entered = await sp.GetRequiredService<IPulsarInbox>().ConsumeOnceAsync(context, topic, async (tx, ct) =>
                {
                    await using var cmd = tx.Connection!.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE totals SET count = count + 1";
                    await cmd.ExecuteNonQueryAsync(ct);
                    if (context.Subscription == "billing" && Interlocked.Increment(ref firstFailure) == 1)
                    {
                        throw new RetryTestException();
                    }
                });
                Assert.Contains(trace.ToString(), message.Properties["traceparent"]);
                observations.Add((context.Subscription, entered, message.MessageId.ToString()));
            }
            catch (Exception e) when (e is not RetryTestException)
            {
                failure.TrySetResult(e);
                throw;
            }
        }));

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IPulsarOutboxDispatcher>();
        await dispatcher.EnsureCreatedAsync(token);
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync(token);
        await using var setup = new NpgsqlCommand("CREATE TABLE totals(count int); INSERT INTO totals VALUES(0)", db);
        await setup.ExecuteNonQueryAsync(token);
        var outbox = provider.GetRequiredService<IPulsarOutbox>();
        await using (var rollback = await db.BeginTransactionAsync(token))
        {
            await outbox.EnqueueAsync(rollback, "orders-v1", "must never be sent", cancellationToken: token);
            Assert.False(await dispatcher.DispatchOnceAsync(token));
            await rollback.RollbackAsync(token);
        }

        Assert.False(await dispatcher.DispatchOnceAsync(token));
        using (var parent = new Activity("order").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            trace = parent.TraceId;
            await using var tx = await db.BeginTransactionAsync(token);
            await outbox.EnqueueAsync(tx, "orders-v1", "订单已付款", new PulsarOutboxMetadata
            {
                Key = "order-42",
                OrderingKey = [2, 4],
                EventId = eventId,
                EventTime = eventTime,
                Properties = new Dictionary<string, string> { ["tenant"] = "red" },
            }, token);
            await tx.CommitAsync(token);
        }

        var hosts = provider.GetServices<IHostedService>().ToArray();
        try
        {
            // Reject the first receipt update only. The sequence survives the failed SQL transaction.
            // 使用不会随事务回滚的序列，仅让首次收到回执后的落库失败.
            await using var trigger = new NpgsqlCommand("""
                CREATE SEQUENCE receipts;
                CREATE FUNCTION fail_first() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.status = 2 THEN
                        IF nextval('receipts') = 1 THEN
                            RAISE EXCEPTION 'simulated lost receipt';
                        END IF;
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER lose_receipt BEFORE UPDATE ON maomi_pulsar_outbox
                FOR EACH ROW EXECUTE FUNCTION fail_first();
                """, db);
            await trigger.ExecuteNonQueryAsync(token);
            foreach (var host in hosts.Skip(1))
            {
                await host.StartAsync(token);
            }

            var error = await Assert.ThrowsAsync<PostgresException>(() => dispatcher.DispatchOnceAsync(token));
            Assert.Equal("simulated lost receipt", error.MessageText);
            await hosts[0].StartAsync(token);
            while (observations.Count < 4)
            {
                if (failure.Task.IsCompleted)
                {
                    throw await failure.Task;
                }

                await Task.Delay(50, token);
            }

            foreach (var sub in new[] { "billing", "archive" })
            {
                var deliveries = observations.Where(x => x.Subscription == sub).ToArray();
                Assert.Single(deliveries, x => x.Entered);
                Assert.Equal(2, deliveries.Select(x => x.Id).Distinct().Count());
            }

            Assert.Equal(2, firstFailure);
            await using var result = new NpgsqlCommand("SELECT count FROM totals", db);
            Assert.Equal(2, await result.ExecuteScalarAsync(token));
            result.CommandText = "SELECT count(*) FROM maomi_pulsar_outbox WHERE status = 2 AND broker_id IS NOT NULL";
            while (!Equals(1L, await result.ExecuteScalarAsync(token)))
            {
                await Task.Delay(30, token);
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

        Assert.Equal(1, counts["maomi.mq.pulsar.outbox.attempts/published"]);
        Assert.Equal(2, counts["maomi.mq.pulsar.inbox.checks/duplicate"]);
    }

    private sealed class RetryTestException : Exception;

    private sealed class Handler(Func<PulsarConsumeContext<string>, Task> run) : IPulsarConsumer<string>
    {
        public Task ConsumeAsync(PulsarConsumeContext<string> context) => run(context);
    }

    private sealed class PulsarFactAttribute : FactAttribute
    {
        public PulsarFactAttribute()
        {
            if (new[] { "MAOMI_PULSAR_TX_POSTGRES", "MAOMI_PULSAR_URL", "MAOMI_PULSAR_ADMIN_URL" }.Any(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))))
            {
                Skip = "Set a dedicated PostgreSQL database, Pulsar URL and admin URL.";
            }
        }
    }
}
