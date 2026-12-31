// <copyright file="DispatchTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;
using DotPulsar;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MySqlConnector;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.IntegrationTests;

public sealed class DispatchTests
{
    [DatabaseFact("MAOMI_PULSAR_TX_POSTGRES")]
    public Task PostgreSqlReplay() => TestReplay(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(Environment.GetEnvironmentVariable("MAOMI_PULSAR_TX_POSTGRES")));

    [DatabaseFact("MAOMI_PULSAR_TX_MYSQL")]
    public Task MySqlReplay() => TestReplay(PulsarDatabase.MySql, () => new MySqlConnection(Environment.GetEnvironmentVariable("MAOMI_PULSAR_TX_MYSQL")));

    [DatabaseFact("MAOMI_PULSAR_TX_SQLSERVER")]
    public Task SqlServerReplay() => TestReplay(PulsarDatabase.SqlServer, () => new SqlConnection(Environment.GetEnvironmentVariable("MAOMI_PULSAR_TX_SQLSERVER")));

    private static async Task TestReplay(PulsarDatabase database, Func<DbConnection> factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var services = new ServiceCollection();
        services.AddMaomiPulsar("orders", o => o.Producer("v1", "orders", Schema.ByteArray));
        var connection = new Mock<IPulsarConnection>();
        var producer = new Mock<IPulsarProducer<byte[]>>();
        var sent = new List<(byte[] Value, MessageMetadata Metadata)>();
        producer.Setup(p => p.SendAsync(It.IsAny<byte[]>(), It.IsAny<MessageMetadata>(), It.IsAny<CancellationToken>()))
            .Returns((byte[] value, MessageMetadata m, CancellationToken _) =>
            {
                sent.Add((value, m));
                return sent.Count <= 2 ? ValueTask.FromException<MessageId>(new TimeoutException()) : ValueTask.FromResult(MessageId.Latest);
            });
        connection.Setup(c => c.GetProducer<byte[]>("v1")).Returns(producer.Object);
        services.AddKeyedSingleton("orders", connection.Object);
        services.AddMaomiPulsarTransactions(database, factory, o =>
        {
            o.Route<byte[]>("v1", "orders", "v1");
            o.EnableDispatcher = false;
            o.MaxAttempts = 2;
            o.RetryDelay = TimeSpan.FromMilliseconds(1);
        });

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IPulsarOutboxDispatcher>();
        await dispatcher.EnsureCreatedAsync(token);
        var id = Guid.NewGuid();
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        var original = payload.ToArray();
        var due = DateTimeOffset.FromUnixTimeMilliseconds(1900000000000);
        await using var db = factory();
        await db.OpenAsync(token);
        try
        {
            await using (var tx = await db.BeginTransactionAsync(token))
            {
                Assert.Equal(id, await provider.GetRequiredService<IPulsarOutbox>().EnqueueAsync(tx, "v1", payload,
                    new PulsarOutboxMetadata { EventId = id, KeyBytes = [0, 255], DeliverAt = due }, token));
                payload[0] ^= 1;
                await tx.CommitAsync(token);
            }

            Assert.True(await dispatcher.DispatchOnceAsync(token));
            await Task.Delay(10, token);
            Assert.True(await dispatcher.DispatchOnceAsync(token));
            Assert.False(await dispatcher.DispatchOnceAsync(token));
            Assert.True(await dispatcher.ReplayAsync(id, token));
            Assert.False(await dispatcher.ReplayAsync(id, token));
            Assert.True(await dispatcher.DispatchOnceAsync(token));
            Assert.False(await dispatcher.ReplayAsync(id, token));
            Assert.False(await dispatcher.DispatchOnceAsync(token));
            Assert.Equal(3, sent.Count);
            Assert.All(sent, delivery =>
            {
                Assert.Equal(original, delivery.Value);
                Assert.Equal(id.ToString("N"), delivery.Metadata[PulsarTransactionExtensions.EventIdProperty]);
                Assert.Equal(new byte[] { 0, 255 }, delivery.Metadata.KeyBytes);
                Assert.Equal(due, delivery.Metadata.DeliverAtTimeAsDateTimeOffset);
            });
        }
        finally
        {
            await using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM maomi_pulsar_outbox WHERE id = @id";
            var key = command.CreateParameter();
            key.ParameterName = "@id";
            key.Value = id.ToString("N");
            command.Parameters.Add(key);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class DatabaseFactAttribute : FactAttribute
    {
        public DatabaseFactAttribute(string variable)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            {
                Skip = $"Set {variable} to a dedicated empty database.";
            }
        }
    }
}
