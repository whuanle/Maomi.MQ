#if NET8_0
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.EFCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    [LiveFact]
    public async Task SqlServerClaimRollbackLeavesMessageAvailableForNextWorker()
    {
        await Register(101);
        await using var db = Connect();
        await db.OpenAsync();
        var provider = Assert.IsAssignableFrom<IOutboxClaimProvider>(Get<IDatabaseProvider>());
        foreach (var lease in new[] { "rollback", "commit" })
        {
            await using var tx = await db.BeginTransactionAsync();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var rows = await provider.ClaimOutboxBatchAsync(cmd, lease, DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(1), 3, 10);
            var message = Assert.Single(rows);
            Assert.Equal(101, message.MessageId);
            Assert.Equal(lease, message.LockId);
            if (lease == "rollback") await tx.RollbackAsync();
            else await tx.CommitAsync();
        }

        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM {Outbox} WHERE status=1 AND lock_id='commit'"));
    }

    [LiveFact]
    public async Task SqlServerDuplicateWithXactAbortKeepsCallerTransactionCommittable()
    {
        await Barrier.ExecuteInBarrierAsync("stock", _header, Debit);
        await using var db = Connect();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SET XACT_ABORT ON; UPDATE {Stock} SET qty=qty+1 WHERE id=1";
        await cmd.ExecuteNonQueryAsync();
        var duplicate = await Barrier.EnterAsync(db, tx, "stock", _header);
        Assert.Equal(InboxBarrierEnterResult.AlreadyCompleted, duplicate.EnterResult);
        cmd.CommandText = "SELECT XACT_STATE() WHERE @@OPTIONS & 16384 = 16384";
        Assert.Equal(1, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        await tx.CommitAsync();
        Assert.Equal(96, await Sql($"SELECT qty FROM {Stock}"));
    }

    [LiveFact]
    public async Task SqlServerEfDeadlockPreservesOriginalErrorInOuterTransaction()
    {
        await Sql($"INSERT INTO {Stock} VALUES (2,100)");
        await using var other = Connect();
        await other.OpenAsync();
        await using var otherTx = await other.BeginTransactionAsync();
        using var cmd = other.CreateCommand();
        cmd.Transaction = otherTx;
        cmd.CommandText = $"UPDATE {Stock} SET qty=qty-1 WHERE id=2";
        await cmd.ExecuteNonQueryAsync();

        var db = Get<MaomiMQTransactionDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var first = $"SET DEADLOCK_PRIORITY LOW; UPDATE {Stock} SET qty=qty-1 WHERE id=1";
        var second = $"UPDATE {Stock} SET qty=qty-1 WHERE id=2";
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var victim = Get<IEfCoreTransactionService>().ExecuteInBarrierAsync(db, "stock", _header, async (ctx, ct) =>
        {
            await ctx.Database.ExecuteSqlRawAsync(first, ct);
            ready.SetResult();
            await ctx.Database.ExecuteSqlRawAsync(second, ct);
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cmd.CommandText = $"UPDATE {Stock} SET qty=qty-1 WHERE id=1";
        await cmd.ExecuteNonQueryAsync();
        await otherTx.CommitAsync();
        var error = await Record.ExceptionAsync(() => victim);
        Assert.Equal(1205, Assert.IsType<SqlException>(error?.GetBaseException()).Number);
        Assert.Equal(198, await Sql($"SELECT SUM(qty) FROM {Stock}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Inbox}"));
    }
}
#endif
