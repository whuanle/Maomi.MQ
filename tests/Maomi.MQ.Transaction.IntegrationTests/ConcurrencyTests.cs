using System.Data;
using System.Data.Common;
using Maomi.MQ.Transaction.Backgroud;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    [LiveFact]
    public async Task SlowUncommittedOwnerCannotBeStolenEvenPastProcessingTimeout()
    {
        var options = (MQTransactionOptions)Get<IMQTransactionOptions>();
        options.Consumer = new() { TableName = Inbox, ProcessingTimeout = TimeSpan.FromMilliseconds(100) };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var owner = Barrier.ExecuteInBarrierAsync("stock", _header, async (db, tx, ct) =>
        {
            Interlocked.Increment(ref calls);
            await Debit(db, tx, ct);
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        var contenders = Enumerable.Range(0, 32).Select(async _ =>
        {
            await using var scope = _root.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ITransactionBarrierService>()
                .ExecuteInBarrierAsync("stock", _header, async (db, tx, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    await Debit(db, tx, ct);
                });
        }).ToArray();
        await Task.Delay(150);
        release.SetResult();
        await Task.WhenAll(contenders.Append(owner));
        Assert.Equal(1, calls);
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2 AND lock_id=''"));
    }

    [LiveFact]
    public async Task ScannerSkipsHeadRowLockedByAnotherConnection()
    {
        await Declare();
        await Register(1);
        await Register(2);
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Provider == "sqlserver"
            ? $"SELECT message_id FROM {Outbox} WITH (UPDLOCK, ROWLOCK, INDEX(1)) WHERE message_id=1"
            : $"SELECT message_id FROM {Outbox} WHERE message_id=1 FOR UPDATE";
        await cmd.ExecuteScalarAsync();
        await WithWorkers<PublisherBackgroundService>(1, async () =>
        {
            try
            {
                await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE message_id=2 AND status=2", 1)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("2", (await _channel.BasicGetAsync(Queue, true))?.BasicProperties.MessageId);
            }
            finally
            {
                await tx.RollbackAsync();
            }
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2", 2);
        });
        Assert.Equal("1", (await _channel.BasicGetAsync(Queue, true))?.BasicProperties.MessageId);
        Assert.Null(await _channel.BasicGetAsync(Queue, true));
    }

    [LiveFact]
    public async Task LateBatchConfirmationDoesNotFinishReclaimedOrUnconfirmedRows()
    {
        await Register(1);
        await Register(2);
        await Register(3);
        await Sql($"UPDATE {Outbox} SET status=1,lock_id='old' WHERE message_id IN (1,3)");
        await Sql($"UPDATE {Outbox} SET status=1,lock_id='new' WHERE message_id=2");
        await using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        var batch = Assert.IsAssignableFrom<IOutboxBatchProvider>(Get<IDatabaseProvider>());
        Assert.Equal(1, await batch.MarkConfirmedAsync(cmd, "old", [1, 2], DateTimeOffset.UtcNow));
        Assert.Equal(0, await batch.MarkConfirmedAsync(cmd, "old", [1, 2], DateTimeOffset.UtcNow));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=2 AND message_id=1"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=1 AND lock_id='new' AND message_id=2"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=1 AND lock_id='old' AND message_id=3"));
    }

    [LiveFact]
    public async Task ImmediatePublishRacesParallelDispatchersWithoutDoubleDelivery()
    {
        await Declare();
        var options = (MQTransactionOptions)Get<IMQTransactionOptions>();
        options.Publisher = new()
        {
            TableName = Outbox, DispatchConcurrency = 4, MaxFetchCountPerLoop = 8,
            ScanDbInterval = TimeSpan.FromMilliseconds(20), ConfirmBatchSize = 4
        };
        const int count = 96;
        await Sql($"UPDATE {Stock} SET qty={count * 5}");
        var orders = new List<ITransactionOutboxPublisher>();
        for (int id = 1; id <= count; id++) orders.Add(await Register(id));
        await WithWorkers<PublisherBackgroundService>(2, async () =>
        {
            await Parallel.ForEachAsync(orders, new ParallelOptions { MaxDegreeOfParallelism = 12 },
                async (pending, ct) => await pending.PublishAsync(ct));
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2 AND lock_id='' AND retry_count=0", count);
        });
        var ids = new List<int>();
        while (await _channel.BasicGetAsync(Queue, true) is { } delivery)
            ids.Add(int.Parse(delivery.BasicProperties.MessageId!));
        Assert.Equal(Enumerable.Range(1, count), ids.Order());
        Assert.Equal(0, await Sql($"SELECT qty FROM {Stock}"));
    }

    [LiveFact]
    public async Task ConcurrentCleanupDoesNotShortenDeduplicationWindow()
    {
        for (var id = 1; id <= 10; id++)
        {
            await Register(id);
            Assert.True(await Publisher.MarkAsSucceededAsync(id));
            await Barrier.ExecuteInBarrierAsync("reserve", _header with { Id = id.ToString() }, Debit);
        }
        var options = (MQTransactionOptions)Get<IMQTransactionOptions>();
        options.Cleanup = new() { Enabled = true, MaxCompletedCount = 8, DeleteBatchSize = 1 };
        await WithWorkers<CleanupBackgroundService>(4, async () =>
        {
            await WaitFor($"SELECT COUNT(*) FROM {Inbox} WHERE message_id<=2", 0);
            await Task.Delay(300);
        });
        Assert.Equal(8, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        Assert.Equal(8, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
        await Barrier.ExecuteInBarrierAsync("reserve", _header with { Id = "3" }, Debit);
        Assert.Equal(0, await Sql($"SELECT qty FROM {Stock}"));
    }

    [LiveFact]
    public async Task BusinessDeadlockPreservesRetryableErrorAndRollsBackVictim()
    {
        await Sql($"INSERT INTO {Stock} VALUES (2,100)");
        var bothLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        async Task Transfer(int first, bool synchronize)
        {
            await Barrier.ExecuteInBarrierAsync("stock", _header with { Id = first.ToString() }, async (db, tx, ct) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"UPDATE {Stock} SET qty=qty-1 WHERE id={first}";
                await cmd.ExecuteNonQueryAsync(ct);
                if (synchronize)
                {
                    if (Interlocked.Increment(ref entered) == 2) bothLocked.SetResult();
                    await bothLocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                cmd.CommandText = $"UPDATE {Stock} SET qty=qty-1 WHERE id={3 - first}";
                await cmd.ExecuteNonQueryAsync(ct);
            });
        }

        var transfers = new[] { Transfer(1, true), Transfer(2, true) };
        var error = await Assert.ThrowsAnyAsync<DbException>(() => Task.WhenAll(transfers));
        if (Provider == "sqlserver")
            Assert.Equal(1205, Assert.IsType<Microsoft.Data.SqlClient.SqlException>(error).Number);
        else
            Assert.True(error.SqlState is "40001" or "40P01", error.Message);
        Assert.Equal(198, await Sql($"SELECT SUM(qty) FROM {Stock}"));
        var victim = Array.FindIndex(transfers, task => task.IsFaulted) + 1;
        await Transfer(victim, false);
        Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Stock} WHERE qty=98"));
        Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2"));
    }

    [LiveFact]
    public async Task ConcurrentInitializersCanStartWithEmptyTables()
    {
        await Sql($"DROP TABLE {Inbox}, {Outbox}");
        ((MQTransactionOptions)Get<IMQTransactionOptions>()).AutoCreateTable = true;
        await WithWorkers<PublisherBackgroundService>(4, async () =>
        {
            Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
            Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        });
    }

    [LiveFact]
    public async Task ReplayOfAnEntireConfirmedBatchOnlyAppliesStockOnce()
    {
        await Declare();
        for (int id = 1; id <= 8; id++) await Register(id);
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
            {
                // Model the durable state after broker confirmation but before the status write.
                await Sql($"UPDATE {Outbox} SET status=1,lock_id='lost',lock_time='2020-01-01'");
            }

            await WithWorkers<PublisherBackgroundService>(2,
                () => WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2 AND lock_id=''", 8));
            var headers = new List<MessageHeader>();
            while (await _channel.BasicGetAsync(Queue, true) is { } delivery)
                headers.Add(delivery.BasicProperties.GetMessageHeader());
            Assert.Equal(8, headers.Count);
            await Task.WhenAll(headers.Select(h => Barrier.ExecuteInBarrierAsync("stock", h, Debit)));
            Assert.Equal(20, await Sql($"SELECT qty FROM {Stock}"));
            Assert.Equal(8, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2"));
        }
    }
}
