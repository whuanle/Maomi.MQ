// <copyright file="TransactionTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data;
using System.Data.Common;
using System.Text.Json;
using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Transaction.Outbox;
using Maomi.MQ.Pulsar.Transaction.Hosts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Moq.Protected;

namespace Maomi.MQ.Pulsar.Transaction.UnitTests;

public sealed class TransactionTests
{
    [Fact]
    public void RegistrationValidatesBeforeAddingWorkers()
    {
        var services = new ServiceCollection();
        void Register(Action<PulsarTransactionOptions> configure) =>
            services.AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => Connection(), configure);
        Assert.Throws<InvalidOperationException>(() => Register(_ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(o => o.LeaseDuration = o.SendTimeout));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(o => o.Workers = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(o => o.MaxAttempts = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(o => o.Retention = TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Register(o => o.RetryDelay = o.MaxRetryDelay * 2));
        Assert.Throws<ArgumentException>(() => Register(o =>
        {
            o.Route<int>("x", "c", "a");
            o.Route<int>("x", "c", "b");
        }));
        Assert.Empty(services);
        Register(o => o.EnableDispatcher = o.AutoCreateTables = false);
        Assert.Throws<InvalidOperationException>(() => Register(o => o.EnableDispatcher = false));
        using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetServices<IHostedService>());
        Assert.NotNull(provider.GetRequiredService<IPulsarInbox>());
    }

    [Fact]
    public async Task CleanupOnlyWorkerHonorsConfiguredWindowAndBatchSize()
    {
        var run = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new Mock<IPulsarOutboxDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(x => x.CleanupAsync(It.IsAny<DateTimeOffset>(), 50, It.IsAny<CancellationToken>()))
            .Callback<DateTimeOffset, int, CancellationToken>((before, _, _) => run.TrySetResult(before))
            .ReturnsAsync(0);
        var options = new PulsarTransactionOptions
        {
            EnableDispatcher = false,
            AutoCreateTables = false,
            CleanupInterval = TimeSpan.FromSeconds(1),
            CleanupBatchSize = 50,
            Retention = TimeSpan.FromDays(7),
        };
        using var service = new PulsarPublisherService(dispatcher.Object, options);
        var start = DateTimeOffset.UtcNow;
        await service.StartAsync(default);
        var cutoff = await run.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await service.StopAsync(default);
        Assert.InRange(cutoff, start.AddDays(-7), DateTimeOffset.UtcNow.AddDays(-7));
        dispatcher.Verify(x => x.DispatchOnceAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RouteSchemaMustMatchBeforeOpeningBroker()
    {
        using var provider = new ServiceCollection()
            .AddMaomiPulsar("events", o => o.Producer("orders", "orders", Schema.String))
            .AddMaomiPulsarTransactions(PulsarDatabase.MySql, () => Connection(), o => o.Route<int>("v1", "events", "orders"))
            .BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IPulsarOutbox>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad-id")]
    [InlineData("00000000000000000000000000000000")]
    public void InboxRequiresStableEventIdentity(string? invalid)
    {
        var properties = new Dictionary<string, string>();
        var message = new Mock<IMessage>();
        message.SetupGet(m => m.Properties).Returns(properties);
        if (invalid != null)
        {
            properties[PulsarTransactionExtensions.EventIdProperty] = invalid;
        }

        Assert.Throws<InvalidOperationException>(() => message.Object.GetPulsarEventId());
        var expected = Guid.NewGuid();
        properties[PulsarTransactionExtensions.EventIdProperty] = expected.ToString("N");
        Assert.Equal(expected, message.Object.GetPulsarEventId());
    }

    [Fact]
    public async Task RefuseDestinationAndSchemaChangesBeforeSending()
    {
        using var provider = Build();
        var binding = Assert.IsType<OutboxRoute<string>>(provider.GetRequiredService<RouteTable>().Get("v1"));
        var body = binding.Encode("payload", new PulsarOutboxMetadata { EventId = Guid.NewGuid() });
        var envelope = JsonSerializer.Deserialize<Envelope>(body)!;
        foreach (var changed in new[]
        {
            envelope with { Connection = "other" },
            envelope with { Producer = "other" },
            envelope with { Topic = "other" },
            envelope with { Schema = "other" },
        })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await binding.PublishAsync(changed, default));
        }
    }

    [Fact]
    public async Task RefuseInvalidMetadataOrConnectionAndHonorCancellationBeforeSql()
    {
        using var provider = Build();
        var outbox = provider.GetRequiredService<IPulsarOutbox>();
        using var tx = Transaction(Connection());
        foreach (var metadata in new[]
        {
            new PulsarOutboxMetadata { Key = "abc", KeyBytes = [1] },
            new PulsarOutboxMetadata { EventId = Guid.Empty },
            new PulsarOutboxMetadata { EventTime = DateTimeOffset.MinValue },
            new PulsarOutboxMetadata { Properties = new Dictionary<string, string> { ["maomi.event.id"] = "override" } },
            new PulsarOutboxMetadata { Properties = new Dictionary<string, string> { ["traceparent"] = "override" } },
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => outbox.EnqueueAsync(tx, "v1", "x", metadata));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => outbox.EnqueueAsync(tx, "v1", 123));
        using var other = Transaction(Connection("other"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.EnqueueAsync(other, "v1", "x"));
        using var finished = Transaction(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.EnqueueAsync(finished, "v1", "x"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outbox.EnqueueAsync(tx, "v1", "x", cancellationToken: new CancellationToken(true)));
    }

    private static ServiceProvider Build() => new ServiceCollection()
        .AddMaomiPulsar("events", o => o.Producer("orders", "orders", Schema.String))
        .AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => Connection(), o => o.Route<string>("v1", "events", "orders"))
        .BuildServiceProvider();

    private static DbConnection Connection(string database = "shop")
    {
        var connection = new Mock<DbConnection>();
        connection.SetupGet(c => c.Database).Returns(database);
        connection.SetupGet(c => c.State).Returns(ConnectionState.Open);
        return connection.Object;
    }

    private static DbTransaction Transaction(DbConnection? connection)
    {
        var transaction = new Mock<DbTransaction>();
        transaction.Protected().SetupGet<DbConnection?>("DbConnection").Returns(connection);
        return transaction.Object;
    }
}
