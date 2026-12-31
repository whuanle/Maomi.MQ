// <copyright file="PulsarEfCoreTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests;

/// <summary>
/// Check transaction ownership and inbox/outbox atomicity without connecting to Pulsar.<br />
/// 验证事务归属以及收发记录与业务数据的原子性，无需连接 Pulsar.
/// </summary>
public sealed class PulsarEfCoreTests
{
    private const string Scope = "orders/billing";

    [Fact]
    public async Task ExplicitOperationsRejectMissingTransactionsWithoutOpeningAConnection()
    {
        await using var connection = new NpgsqlConnection();
        await using var db = new BusinessContext(connection);
        await using var store = new TransactionProbe();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Outbox.EnqueueAsync(db, "orders", "body"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Inbox.TryEnterAsync(db, Scope, Guid.NewGuid()));
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task FactoryCannotSubmitUnrelatedTrackedEntities()
    {
        await using var connection = new NpgsqlConnection();
        await using var store = new TransactionProbe();
        var factory = new DirtyFactory(connection);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.Inbox.ConsumeOnceAsync(factory, Scope, Guid.NewGuid(), (_, _) => Task.CompletedTask));
        Assert.Contains("tracked entities", error.Message);
    }

    [Fact]
    public async Task PreCancelledCallsNeverOpenTransactions()
    {
        await using var connection = new NpgsqlConnection();
        await using var db = new BusinessContext(connection);
        await using var store = new TransactionProbe();
        var token = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.Outbox.EnqueueAsync(db, "orders", "body", cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.Inbox.TryEnterAsync(db, Scope, Guid.NewGuid(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.Inbox.ConsumeOnceAsync(new DirtyFactory(connection), Scope, Guid.NewGuid(), (_, _) => Task.CompletedTask, token));
    }

    [PostgresFact]
    public async Task ExplicitOperationsUseOnlyTheBusinessTransactionAndRespectCallerRollback()
    {
        await using var session = new PostgresSession();
        await session.OpenAsync();
        await using var db = session.CreateDbContext();
        await using var store = new TransactionProbe(session.ConnectionString);
        var id = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var metadata = new PulsarOutboxMetadata { EventId = id };
        Assert.Equal(id, await store.Outbox.EnqueueAsync(db, "orders", "created", metadata));
        Assert.True(await store.Inbox.TryEnterAsync(db, Scope, id));
        Assert.False(await store.Inbox.TryEnterAsync(db, Scope, id));
        db.Add(new Effect(id));
        await db.SaveChangesAsync();
        await transaction.RollbackAsync();
        Assert.Equal((0L, 0L, 0L), await session.CountsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Outbox.EnqueueAsync(db, "orders", "cancelled"));
    }

    [PostgresFact]
    public async Task ForeignConnectionCannotSupplyTheTransaction()
    {
        await using var first = new PostgresSession();
        await using var second = new PostgresSession();
        await first.OpenAsync();
        await second.OpenAsync();
        await using var db = first.CreateDbContext();
        await using var other = second.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.Database.UseTransactionAsync(transaction.GetDbTransaction()));
        var foreign = new NpgsqlConnectionStringBuilder(first.ConnectionString) { Database = $"maomi_foreign_{Guid.NewGuid():N}" };
        await using var store = new TransactionProbe(foreign.ConnectionString);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Inbox.TryEnterAsync(other, Scope, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Inbox.TryEnterAsync(db, Scope, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Outbox.EnqueueAsync(db, "orders", "not sent"));
        await transaction.RollbackAsync();
        Assert.Equal((0L, 0L, 0L), await first.CountsAsync());
    }

    [PostgresFact]
    public async Task ConsumptionCommitsAnEffectAndOutgoingEventOnlyOncePerScope()
    {
        await using var session = new PostgresSession();
        await session.OpenAsync();
        await using var store = new TransactionProbe(session.ConnectionString);
        var id = Guid.NewGuid();
        int calls = 0;
        BusinessContext? used = null;
        async Task Apply(BusinessContext db, CancellationToken token)
        {
            calls++;
            used = db;
            Assert.NotNull(db.Database.CurrentTransaction);
            db.Add(new Effect(Guid.NewGuid()));
            await store.Outbox.EnqueueAsync(db, "receipts", "paid", cancellationToken: token);
        }

        Assert.True(await store.Inbox.ConsumeOnceAsync(session, Scope, id, Apply));
        Assert.Throws<ObjectDisposedException>(() => used!.Set<Effect>());
        Assert.False(await store.Inbox.ConsumeOnceAsync(session, Scope, id, Apply));
        Assert.Equal(1, calls);
        Assert.Equal((1L, 1L, 1L), await session.CountsAsync());
        Assert.True(await store.Inbox.ConsumeOnceAsync(session, "orders/reporting", id, Apply));
        Assert.Equal((2L, 2L, 2L), await session.CountsAsync());
    }

    [PostgresFact]
    public async Task FailedAutomaticSaveReleasesTheInboxMarkerAndOutgoingEvent()
    {
        await using var session = new PostgresSession();
        await session.OpenAsync();
        await using var store = new TransactionProbe(session.ConnectionString);
        var existing = Guid.NewGuid();
        await using (var seed = session.CreateDbContext())
        {
            seed.Add(new Effect(existing));
            await seed.SaveChangesAsync();
        }

        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<DbUpdateException>(() => store.Inbox.ConsumeOnceAsync(session, Scope, id, async (db, token) =>
        {
            db.Add(new Effect(existing));
            await store.Outbox.EnqueueAsync(db, "receipts", "duplicate key", cancellationToken: token);
        }));
        Assert.Equal((1L, 0L, 0L), await session.CountsAsync());
        Assert.True(await store.Inbox.ConsumeOnceAsync(session, Scope, id, (_, _) => Task.CompletedTask));
        Assert.Equal((1L, 0L, 1L), await session.CountsAsync());
    }

    [PostgresFact]
    public async Task FailureAndCancellationRollbackFlushedWritesAndAllowRedelivery()
    {
        await using var session = new PostgresSession();
        await session.OpenAsync();
        await using var store = new TransactionProbe(session.ConnectionString);
        var id = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        async Task Flush(BusinessContext db, CancellationToken token)
        {
            db.Add(new Effect(id));
            await db.SaveChangesAsync(token);
            await store.Outbox.EnqueueAsync(db, "receipts", "paid", cancellationToken: token);
        }

        await Assert.ThrowsAsync<ApplicationException>(() => store.Inbox.ConsumeOnceAsync(session, Scope, id, async (db, token) =>
        {
            await Flush(db, token);
            throw new ApplicationException("Handler failed after flushing.");
        }));
        Assert.Equal((0L, 0L, 0L), await session.CountsAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.Inbox.ConsumeOnceAsync(session, Scope, id, async (db, token) =>
        {
            await Flush(db, token);
            await cancellation.CancelAsync();
        }, cancellation.Token));
        Assert.Equal((0L, 0L, 0L), await session.CountsAsync());
        Assert.True(await store.Inbox.ConsumeOnceAsync(session, Scope, id, Flush));
        Assert.Equal((1L, 1L, 1L), await session.CountsAsync());
    }

    private sealed class DirtyFactory(NpgsqlConnection connection) : IDbContextFactory<BusinessContext>
    {
        public BusinessContext CreateDbContext()
        {
            var db = new BusinessContext(connection);
            db.Add(new Effect(Guid.NewGuid()));
            return db;
        }
    }
}
