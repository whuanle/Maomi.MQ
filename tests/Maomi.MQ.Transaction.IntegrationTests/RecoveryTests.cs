using System.Transactions;
using Maomi.MQ.Transaction.Backgroud;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.EFCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    private async Task WithWorkers<T>(int count, Func<Task> check) where T : BackgroundService
    {
        var workers = Enumerable.Range(0, count).Select(_ => ActivatorUtilities.CreateInstance<T>(_root)).ToArray();
        try
        {
            await Task.WhenAll(workers.Select(w => w.StartAsync(default)));
            await check();
        }
        finally
        {
            await Task.WhenAll(workers.Select(w => w.StopAsync(default)));
            foreach (var worker in workers) worker.Dispose();
        }
    }

    private async Task WaitFor(string query, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!timeout.IsCancellationRequested)
        {
            if (await Sql(query) == expected) return;
            await Task.Delay(40);
        }

        Assert.Equal(expected, await Sql(query));
    }

    [LiveFact]
    public async Task TwoWorkersRecoverCommittedOrdersAndExpiredLeaseWithoutStealingActiveLease()
    {
        await Declare();
        var count = int.TryParse(Environment.GetEnvironmentVariable("MQ_TEST_BATCH"), out var size)
            ? Math.Clamp(size, 8, 1000) : 64;
        await Sql($"UPDATE {Stock} SET qty={count * 5}");
        for (int i = 1; i <= count; ++i)
        {
            await Register(i);
        }

        Assert.Equal(0, await Sql($"SELECT qty FROM {Stock}"));
        await Sql($"UPDATE {Outbox} SET status=1, lock_id='dead', lock_time='2020-01-01' WHERE message_id=1");
        await Sql($"UPDATE {Outbox} SET status=1, lock_id='active', lock_time='2099-01-01' WHERE message_id=2");
        await WithWorkers<PublisherBackgroundService>(2, () => WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2", count - 1));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE lock_id='active' AND status=1"));
        var received = new HashSet<int>();
        while (await _channel.BasicGetAsync(Queue, true) is { } delivery)
        {
            var id = int.Parse(delivery.BasicProperties.MessageId!);
            Assert.True(received.Add(id), $"Duplicate order {id}");
            Assert.Equal("order-" + id, delivery.BasicProperties.CorrelationId);
            Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])delivery.BasicProperties.Headers!["tenant"]!);
            Assert.True(delivery.BasicProperties.Persistent);
        }
        Assert.Equal(Enumerable.Range(1, count).Except([2]), received.Order());
    }

    [LiveFact]
    public async Task MissingQueueRecoversAndMalformedRowsStopAtRetryLimit()
    {
        await Register(1);
        await Register(2);
        await Register(3);
        await Sql($"UPDATE {Outbox} SET message_header='broken' WHERE message_id=1");
        await Sql($"UPDATE {Outbox} SET message_body='!' WHERE message_id=2");
        await WithWorkers<PublisherBackgroundService>(1, async () =>
        {
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=3 AND message_id=3", 1);
            await Declare();
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=2 AND message_id=3 AND retry_count>0 AND last_error=''", 1);
            var length = Provider == "sqlserver" ? "DATALENGTH(last_error)/2" : "length(last_error)";
            await WaitFor($"SELECT COUNT(*) FROM {Outbox} WHERE status=3 AND retry_count=3 AND {length}=128 AND lock_id=''", 2);
            await Task.Delay(400);
            Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE retry_count=3 AND status=3"));
        });
        Assert.Equal("3", (await _channel.BasicGetAsync(Queue, true))?.BasicProperties.MessageId);
        Assert.Null(await _channel.BasicGetAsync(Queue, true));
    }

    [LiveFact]
    public async Task CleanupKeepsNewestAndDoesNotTouchPendingOrFailedRows()
    {
        for (int i = 1; i <= 7; ++i)
        {
            await Register(i);
            await Barrier.ExecuteInBarrierAsync("stock", _header with { Id = i.ToString() }, Debit);
            if (i < 7) Assert.True(await Publisher.MarkAsSucceededAsync(i));
        }
        await Sql($"UPDATE {Inbox} SET status=3 WHERE message_id=7");
        await WithWorkers<CleanupBackgroundService>(1, () => WaitFor($"SELECT COUNT(*) FROM {Inbox} WHERE status=2", 2));
        Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=2 AND message_id IN (5,6)"));
        Assert.Equal(2, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2 AND message_id IN (5,6)"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=0"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=3"));
    }

    [LiveFact]
    public async Task BusyBarrierIsNotAcknowledgedAndOldOwnerCannotFinishAfterTakeover()
    {
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var first = await Barrier.EnterAsync(db, tx, "stock", _header);
        await tx.CommitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Barrier.ExecuteInBarrierAsync("stock", _header, Debit));
        await Sql($"UPDATE {Inbox} SET lock_time='2020-01-01'");
        await using var secondTx = await db.BeginTransactionAsync();
        var second = await Barrier.EnterAsync(db, secondTx, "stock", _header);
        Assert.Equal(InboxBarrierEnterResult.Entered, second.EnterResult);
        Assert.False(await Barrier.MarkSucceededAsync(db, secondTx, first));
        Assert.True(await Barrier.MarkSucceededAsync(db, secondTx, second));
        await secondTx.CommitAsync();
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
    }

    [LiveFact]
    public async Task ConstraintViolationRollsBackDebitWithoutMaskingOriginalError()
    {
        var ex = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            Barrier.ExecuteInBarrierAsync("stock", _header, async (db, tx, ct) =>
            {
                await Debit(db, tx, ct);
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"INSERT INTO {Stock} VALUES (1, 2)";
                await cmd.ExecuteNonQueryAsync(ct);
            }));
        Assert.DoesNotContain("25P02", ex.Message);
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=3"));
    }

    [LiveFact]
    public async Task AmbientPublisherFollowsCallerCommitAndRollback()
    {
        var publisher = Get<IMessagePublisher>().CreateDBTransaction();
        foreach (var commit in new[] { false, true })
        {
            using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                await Sql($"UPDATE {Stock} SET qty=qty-5");
                await publisher.PublishAsync("", Queue, new Order(1, "订单"));
                if (commit) scope.Complete();
            }
            Assert.Equal(commit ? 95 : 100, await Sql($"SELECT qty FROM {Stock}"));
            Assert.Equal(commit ? 1 : 0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        }
    }

    [LiveFact]
    public async Task EfCoreUsesCallerTransactionAndOwnsStandaloneOperations()
    {
        await Declare();
        var db = Get<MaomiMQTransactionDbContext>();
        var ef = Get<IEfCoreTransactionService>();
        var debitSql = $"UPDATE {Stock} SET qty=qty-5 WHERE id=1";
        Task DebitEf(DbContext context, CancellationToken ct) => context.Database.ExecuteSqlRawAsync(debitSql, ct);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await ef.ExecuteAndRegisterAsync(db, DebitEf, "", Queue, new Order(1, "rollback"));
            await tx.RollbackAsync();
        }
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        var pending = await ef.ExecuteAndRegisterAsync(db, DebitEf, "", Queue, new Order(2, "commit"));
        await pending.PublishAsync();
        var delivery = await _channel.BasicGetAsync(Queue, true);
        Assert.NotNull(delivery);
        var header = _header with { Id = delivery.BasicProperties.MessageId! };
        await Assert.ThrowsAsync<ApplicationException>(() => ef.ExecuteInBarrierAsync(db, "stock", header, async (ctx, ct) =>
        {
            await DebitEf(ctx, ct);
            throw new ApplicationException();
        }));
        Assert.Equal(95, await Sql($"SELECT qty FROM {Stock}"));
        await ef.ExecuteInBarrierAsync(db, "stock", header, DebitEf);
        await ef.ExecuteInBarrierAsync(db, "stock", header, DebitEf);
        Assert.Equal(90, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Inbox} WHERE status=2"));
    }
}
