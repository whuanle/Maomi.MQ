// <copyright file="StoreTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;
using Maomi.MQ.Pulsar.Transaction.Database;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.IntegrationTests;

/// <summary>
/// Exercise the same transaction boundaries on dedicated, empty databases without a broker.<br />
/// 使用专用空测试库验证三种数据库的事务边界，无需启动消息服务。
/// </summary>
public sealed class StoreTests
{
    private const PulsarDatabase Pg = PulsarDatabase.PostgreSql;
    private const PulsarDatabase My = PulsarDatabase.MySql;
    private const PulsarDatabase Sql = PulsarDatabase.SqlServer;
    private const long Now = 946684800000L; // Synthetic UTC time, well before ordinary application data. 使用固定的历史时间。
    private const string Body = """{"name":"订单","items":2}""";
    private const string Route = "orders";
    private readonly List<string> _ids = [];
    private readonly string _scope = Token() + Token();
    private PulsarStore _store = null!;
    private DbConnection _writer = null!;
    private DbConnection _peer = null!;
    private CancellationToken _ct;

    [StoreFact(Pg)] public Task PostgreSqlExclusiveLease() => Run(Pg, ExclusiveLease);
    [StoreFact(My)] public Task MySqlExclusiveLease() => Run(My, ExclusiveLease);
    [StoreFact(Sql)] public Task SqlServerExclusiveLease() => Run(Sql, ExclusiveLease);

    [StoreFact(Pg)] public Task PostgreSqlRetryAndReplay() => Run(Pg, RetryAndReplay);
    [StoreFact(My)] public Task MySqlRetryAndReplay() => Run(My, RetryAndReplay);
    [StoreFact(Sql)] public Task SqlServerRetryAndReplay() => Run(Sql, RetryAndReplay);

    [StoreFact(Pg)] public Task PostgreSqlInboxContention() => Run(Pg, InboxContention);
    [StoreFact(My)] public Task MySqlInboxContention() => Run(My, InboxContention);
    [StoreFact(Sql)] public Task SqlServerInboxContention() => Run(Sql, InboxContention);

    [StoreFact(Pg)] public Task PostgreSqlCleanupBoundaries() => Run(Pg, CleanupBoundaries);
    [StoreFact(My)] public Task MySqlCleanupBoundaries() => Run(My, CleanupBoundaries);
    [StoreFact(Sql)] public Task SqlServerCleanupBoundaries() => Run(Sql, CleanupBoundaries);

    private async Task ExclusiveLease()
    {
        string id = NewId();
        await using (var tx = await _writer.BeginTransactionAsync(_ct))
        {
            await _store.InsertAsync(tx, id, Route, Body, Now, _ct);
            // A dispatcher skips the uncommitted business transaction. 发布者应跳过尚未提交的业务事务。
            Assert.Null(await _store.ClaimAsync(_peer, Token(), Now, Now + 10, _ct));
            await tx.CommitAsync(_ct);
        }

        string first = Token(), second = Token();
        var claims = await Task.WhenAll(
            _store.ClaimAsync(_writer, first, Now, Now + 10, _ct),
            _store.ClaimAsync(_peer, second, Now, Now + 10, _ct));
        Assert.Equal(new OutboxRow(id, Route, Body, 0), Assert.Single(claims, row => row != null));
        var old = claims[0] != null ? first : second;
        var next = Token();
        Assert.Null(await _store.ClaimAsync(_peer, next, Now + 9, Now + 20, _ct));
        Assert.Equal(id, (await _store.ClaimAsync(_peer, next, Now + 10, Now + 20, _ct))?.Id);
        // A stale worker cannot overwrite the new owner's result. 旧租约持有者迟到的回执不能覆盖新租约的结果。
        Assert.False(await _store.CompleteAsync(_writer, id, old, "late", Now + 11, _ct));
        Assert.False(await _store.FailAsync(_writer, id, old, "late", null, _ct));
        Assert.True(await _store.CompleteAsync(_peer, id, next, "published", Now + 12, _ct));
        Assert.Null(await _store.ClaimAsync(_writer, Token(), Now + 20, Now + 30, _ct));
    }

    private async Task RetryAndReplay()
    {
        var id = await Insert();
        var lease = Token();
        Assert.Equal(id, (await _store.ClaimAsync(_peer, lease, Now, Now + 100, _ct))?.Id);
        Assert.True(await _store.FailAsync(_peer, id, lease, "temporary", Now + 20, _ct));
        Assert.False(await _store.ReplayAsync(_writer, id, Now + 1, _ct));
        Assert.Null(await _store.ClaimAsync(_writer, Token(), Now + 19, Now + 100, _ct));

        var retry = Token();
        Assert.Equal(new OutboxRow(id, Route, Body, 1), await _store.ClaimAsync(_writer, retry, Now + 20, Now + 100, _ct));
        Assert.True(await _store.FailAsync(_writer, id, retry, "terminal", null, _ct));
        Assert.Null(await _store.ClaimAsync(_peer, Token(), Now + 101, Now + 200, _ct));

        // Only a terminal failure can be replayed, once. 仅终止失败可以重放，同一次失败只能重置一次。
        Assert.True(await _store.ReplayAsync(_writer, id, Now + 102, _ct));
        Assert.False(await _store.ReplayAsync(_peer, id, Now + 102, _ct));
        var replay = Token();
        Assert.Equal(new OutboxRow(id, Route, Body, 0), await _store.ClaimAsync(_peer, replay, Now + 102, Now + 200, _ct));
        Assert.True(await _store.CompleteAsync(_peer, id, replay, "sent", Now + 103, _ct));
        Assert.False(await _store.ReplayAsync(_writer, id, Now + 104, _ct));
    }

    private async Task InboxContention()
    {
        // The competing transaction must see the outcome of the first one. 另一事务须根据首个事务的提交或回滚结果判重。
        foreach (bool commit in new[] { true, false })
        {
            var id = NewId();
            await using var first = await _writer.BeginTransactionAsync(_ct);
            await using var second = await _peer.BeginTransactionAsync(_ct);
            Assert.True(await _store.EnterAsync(first, _scope, id, Now, _ct));
            var contender = _store.EnterAsync(second, _scope, id, Now, _ct);
            if (commit) await first.CommitAsync(_ct);
            else await first.RollbackAsync(_ct);
            Assert.Equal(!commit, await contender);
            // Check the transaction remains usable even after a duplicate. 判重后仍可在同一事务中写入另一业务域。
            Assert.True(await _store.EnterAsync(second, Token() + Token(), id, Now, _ct));
            await second.CommitAsync(_ct);

            await using var check = await _writer.BeginTransactionAsync(_ct);
            Assert.False(await _store.EnterAsync(check, _scope, id, Now, _ct));
            await check.RollbackAsync(_ct);
        }
    }

    private async Task CleanupBoundaries()
    {
        const long cutoff = Now + 100;
        foreach (long finished in new[] { cutoff - 2, cutoff - 1, cutoff })
        {
            var id = await Insert();
            var lease = Token();
            Assert.Equal(id, (await _store.ClaimAsync(_peer, lease, Now, cutoff + 1, _ct))?.Id);
            Assert.True(await _store.CompleteAsync(_peer, id, lease, "sent", finished, _ct));
            await using var tx = await _writer.BeginTransactionAsync(_ct);
            Assert.True(await _store.EnterAsync(tx, _scope, id, finished, _ct));
            await tx.CommitAsync(_ct);
        }

        var failed = await Insert();
        var owner = Token();
        Assert.Equal(failed, (await _store.ClaimAsync(_writer, owner, Now, cutoff, _ct))?.Id);
        Assert.True(await _store.FailAsync(_writer, failed, owner, "terminal", null, _ct));
        var leased = await Insert();
        var leaseId = Token();
        Assert.Equal(leased, (await _store.ClaimAsync(_writer, leaseId, Now, cutoff + 50, _ct))?.Id);
        var pending = await Insert();

        // One row per table per call. Records exactly at the cutoff survive. 每表限删一条，恰好位于边界的记录须保留。
        Assert.Equal(2, await _store.CleanupAsync(_peer, cutoff, 1, _ct));
        await using var remaining = OwnedRows(_writer, "SELECT COUNT(*) FROM maomi_pulsar_inbox");
        Assert.Equal(2L, Convert.ToInt64(await remaining.ExecuteScalarAsync(_ct)));
        Assert.Equal(2, await _store.CleanupAsync(_peer, cutoff, 10, _ct));
        Assert.Equal(0, await _store.CleanupAsync(_peer, cutoff, 10, _ct));
        Assert.Equal(2, await _store.CleanupAsync(_peer, cutoff + 1, 10, _ct));
        Assert.True(await _store.CompleteAsync(_writer, leased, leaseId, "ok", cutoff + 2, _ct));
        var last = Token();
        Assert.Equal(pending, (await _store.ClaimAsync(_writer, last, cutoff + 2, cutoff + 50, _ct))?.Id);
        Assert.True(await _store.CompleteAsync(_writer, pending, last, "ok", cutoff + 3, _ct));
        Assert.True(await _store.ReplayAsync(_writer, failed, cutoff + 4, _ct));
        var replay = Token();
        Assert.Equal(failed, (await _store.ClaimAsync(_writer, replay, cutoff + 4, cutoff + 50, _ct))?.Id);
        Assert.True(await _store.CompleteAsync(_writer, failed, replay, "replayed", cutoff + 5, _ct));
    }

    private static string Token() => Guid.NewGuid().ToString("N");

    private string NewId()
    {
        var id = Token();
        _ids.Add(id);
        return id;
    }

    private async Task<string> Insert()
    {
        var id = NewId();
        await using var tx = await _writer.BeginTransactionAsync(_ct);
        await _store.InsertAsync(tx, id, Route, Body, Now, _ct);
        await tx.CommitAsync(_ct);
        return id;
    }

    private async Task Run(PulsarDatabase database, Func<Task> scenario)
    {
        var connectionString = Environment.GetEnvironmentVariable(Variable(database))!;
        DbConnection Connect() => database switch
        {
            Pg => new NpgsqlConnection(connectionString),
            My => new MySqlConnection(connectionString),
            Sql => new SqlConnection(connectionString),
            _ => throw new ArgumentOutOfRangeException(nameof(database)),
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _ct = timeout.Token;
        _store = new PulsarStore(database);
        try
        {
            await using var writer = _writer = Connect();
            await using var peer = _peer = Connect();
            await writer.OpenAsync(_ct);
            await peer.OpenAsync(_ct);
            await _store.EnsureAsync(writer, _ct);
            await scenario();
        }
        finally
        {
            // Remove only this scenario's GUIDs, even on cancellation. 即使测试被取消，也只删除该场景使用的消息 ID。
            if (_ids.Count > 0)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var db = Connect();
                await db.OpenAsync(cleanup.Token);
                await using var outbox = OwnedRows(db, "DELETE FROM maomi_pulsar_outbox");
                await using var inbox = OwnedRows(db, "DELETE FROM maomi_pulsar_inbox");
                await outbox.ExecuteNonQueryAsync(cleanup.Token);
                await inbox.ExecuteNonQueryAsync(cleanup.Token);
            }
        }
    }

    private DbCommand OwnedRows(DbConnection db, string statement)
    {
        var command = db.CreateCommand();
        foreach (var id in _ids)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@id" + command.Parameters.Count;
            parameter.Value = id;
            command.Parameters.Add(parameter);
        }
        var names = command.Parameters.Cast<DbParameter>().Select(p => p.ParameterName);
        command.CommandText = $"{statement} WHERE id IN ({string.Join(",", names)})";
        return command;
    }

    private static string Variable(PulsarDatabase database) => database switch
    {
        Pg => "MAOMI_PULSAR_TX_POSTGRES",
        My => "MAOMI_PULSAR_TX_MYSQL",
        Sql => "MAOMI_PULSAR_TX_SQLSERVER",
        _ => throw new ArgumentOutOfRangeException(nameof(database)),
    };

    private sealed class StoreFactAttribute : FactAttribute
    {
        public StoreFactAttribute(PulsarDatabase database)
        {
            string variable = Variable(database);
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Skip = $"Set {variable} to run against a dedicated empty database.";
        }
    }
}
