// <copyright file="PulsarStore.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data;
using System.Data.Common;

namespace Maomi.MQ.Pulsar.Transaction.Database;

/// <summary>
/// Persists Pulsar deliveries using the application's open ADO.NET connections.<br />
/// 使用应用已打开的 ADO.NET 连接持久化 Pulsar 消息.
/// </summary>
/// <remarks>Outbox status values are 0 pending, 1 leased, 2 published and 3 terminal failure. All timestamps are Unix milliseconds.<br />发件状态 0 表示待发送，1 表示租用中，2 表示已发布，3 表示终止重试，所有时间均为 Unix 毫秒时间戳.</remarks>
internal sealed class PulsarStore(PulsarDatabase database)
{
    /// <summary>
    /// Create missing Pulsar tables before opening any business transaction.<br />
    /// 在开启业务事务之前创建缺失的 Pulsar 消息表.
    /// </summary>
    /// <param name="connection">Open setup connection.<br />已打开的初始化连接.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>A task that completes after schema initialization.<br />表结构初始化完成时结束的任务.</returns>
    internal async Task EnsureAsync(DbConnection connection, CancellationToken token)
    {
        if (database == PulsarDatabase.MySql)
        {
            // MySQL DDL implicitly commits. Keep each table and its indexes in a single statement.
            // MySQL 的 DDL 会隐式提交，每张表及其索引均在同一条语句中创建.
            await using var command = Create(connection, null, PulsarSchema.MySqlOutbox);
            await command.ExecuteNonQueryAsync(token);
            command.CommandText = PulsarSchema.MySqlInbox;
            await command.ExecuteNonQueryAsync(token);
            return;
        }

        string sql = database switch
        {
            PulsarDatabase.PostgreSql => PulsarSchema.PostgreSql,
            PulsarDatabase.SqlServer => PulsarSchema.SqlServer,
            _ => throw new NotSupportedException($"Unsupported Pulsar database: {database}."),
        };
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var setup = Create(connection, transaction, sql);
        await setup.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    /// <summary>
    /// Enqueue the complete message in the caller's business transaction.<br />
    /// 在调用方的业务事务中写入完整消息.
    /// </summary>
    /// <param name="transaction">Active business transaction.<br />当前业务事务.</param>
    /// <param name="id">Stable message ID.<br />固定的消息 ID.</param>
    /// <param name="route">Publishing route.<br />发布路由.</param>
    /// <param name="body">Complete serialized message.<br />完整的序列化消息.</param>
    /// <param name="now">Creation time and first eligible publication time.<br />创建时间和首次可发布时间.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>A task that completes after insertion without committing the transaction.<br />写入完成时结束的任务，事务仍由调用方提交.</returns>
    internal async Task InsertAsync(DbTransaction transaction, string id, string route, string body, long now, CancellationToken token)
    {
        const string sql = """
            INSERT INTO maomi_pulsar_outbox (id, route, body, status, attempts, created_at, retry_at)
            VALUES (@id, @route, @body, 0, 0, @now, @now);
            """;
        await using var command = Create(Owner(transaction), transaction, sql);
        BindKey(command, "@id", id);
        BindText(command, "@route", route);
        BindText(command, "@body", body);
        Bind(command, "@now", DbType.Int64, now);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// Lock and lease the oldest eligible unlocked row in one short transaction.<br />
    /// 在短事务中按自增序号锁定并租用最早到期且未被其他事务锁定的消息.
    /// </summary>
    /// <param name="connection">Open dispatcher connection.<br />已打开的投递连接.</param>
    /// <param name="lease">Unique token for this claim.<br />本次抢占使用的唯一租约令牌.</param>
    /// <param name="now">Eligibility cutoff, inclusive.<br />判断是否到期的时间，包含该时刻.</param>
    /// <param name="until">Lease expiration time.<br />租约到期时间.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>The leased message, or null when no row is available.<br />已租用的消息，没有可用消息时返回空值.</returns>
    internal async Task<OutboxRow?> ClaimAsync(DbConnection connection, string lease, long now, long until, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lease);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lease.Length, 128);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(until, now);

        // READCOMMITTEDLOCK keeps READPAST valid when SQL Server uses read-committed snapshot isolation.
        // SQL Server 启用读已提交快照隔离时，使用 READCOMMITTEDLOCK 让 READPAST 仍能跳过锁定行.
        string sql = database == PulsarDatabase.SqlServer
            ? """
                SELECT TOP (1) id, route, body, attempts
                FROM maomi_pulsar_outbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                WHERE status < 2 AND ((status = 0 AND retry_at <= @now) OR (status = 1 AND lease_until <= @now))
                ORDER BY seq;
                """
            : """
                SELECT id, route, body, attempts
                FROM maomi_pulsar_outbox
                WHERE status < 2 AND ((status = 0 AND retry_at <= @now) OR (status = 1 AND lease_until <= @now))
                ORDER BY seq LIMIT 1 FOR UPDATE SKIP LOCKED;
                """;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        OutboxRow? row = null;
        await using (var select = Create(connection, transaction, sql))
        {
            Bind(select, "@now", DbType.Int64, now);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                row = new OutboxRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
            }
        }

        if (row != null)
        {
            const string update = """
                UPDATE maomi_pulsar_outbox
                SET status = 1, lease = @lease, lease_until = @until, retry_at = NULL
                WHERE id = @id;
                """;
            await using var claim = Create(connection, transaction, update);
            BindKey(claim, "@id", row.Id);
            BindKey(claim, "@lease", lease);
            Bind(claim, "@until", DbType.Int64, until);
            if (await AffectedAsync(claim, token) != 1)
            {
                throw new DBConcurrencyException("The locked Pulsar outbox row could not be leased.");
            }
        }

        await transaction.CommitAsync(token);
        return row;
    }

    /// <summary>
    /// Record a successful publication only while the caller still owns the row.<br />
    /// 仅在租约仍属于调用方时记录发布成功.
    /// </summary>
    /// <param name="connection">Open dispatcher connection.<br />已打开的投递连接.</param>
    /// <param name="id">Message ID.<br />消息 ID.</param>
    /// <param name="lease">Token returned to the dispatcher for this claim.<br />本次抢占使用的租约令牌.</param>
    /// <param name="brokerId">Pulsar message ID assigned by the broker.<br />Broker 分配的 Pulsar 消息 ID.</param>
    /// <param name="now">Publication completion time.<br />发布完成时间.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>True when this lease completed the row.<br />使用本次租约成功更新记录时返回 true.</returns>
    internal async Task<bool> CompleteAsync(DbConnection connection, string id, string lease, string brokerId, long now, CancellationToken token)
    {
        const string sql = """
            UPDATE maomi_pulsar_outbox
            SET status = 2, broker_id = @broker, completed_at = @now, last_error = NULL,
                lease = NULL, lease_until = NULL, retry_at = NULL
            WHERE id = @id AND status = 1 AND lease = @lease;
            """;
        await using var command = Create(connection, null, sql);
        BindKey(command, "@id", id);
        BindKey(command, "@lease", lease);
        BindText(command, "@broker", brokerId);
        Bind(command, "@now", DbType.Int64, now);
        return await AffectedAsync(command, token) == 1;
    }

    /// <summary>
    /// Count one failed publication and release the row for retry or manual replay.<br />
    /// 记录一次发布失败并释放租约，供后续重试或手动重放.
    /// </summary>
    /// <param name="connection">Open dispatcher connection.<br />已打开的投递连接.</param>
    /// <param name="id">Message ID.<br />消息 ID.</param>
    /// <param name="lease">Current lease token.<br />当前租约令牌.</param>
    /// <param name="error">Failure description.<br />失败说明.</param>
    /// <param name="retryAt">Next attempt time, or null to stop automatic retries.<br />下次重试时间，传入空值表示终止自动重试.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>True when this lease recorded the failure.<br />使用本次租约成功记录失败时返回 true.</returns>
    internal async Task<bool> FailAsync(DbConnection connection, string id, string lease, string error, long? retryAt, CancellationToken token)
    {
        const string sql = """
            UPDATE maomi_pulsar_outbox
            SET status = @status, attempts = attempts + 1, last_error = @error,
                retry_at = @retry, lease = NULL, lease_until = NULL
            WHERE id = @id AND status = 1 AND lease = @lease;
            """;
        await using var command = Create(connection, null, sql);
        BindKey(command, "@id", id);
        BindKey(command, "@lease", lease);
        BindText(command, "@error", error);
        Bind(command, "@status", DbType.Int16, (short)(retryAt.HasValue ? 0 : 3));
        Bind(command, "@retry", DbType.Int64, retryAt);
        return await AffectedAsync(command, token) == 1;
    }

    /// <summary>
    /// Return a terminal failure to the pending state with a fresh retry budget.<br />
    /// 将终止重试的消息恢复为待发送状态，并重置失败次数.
    /// </summary>
    /// <param name="connection">Open administrative connection.<br />已打开的管理连接.</param>
    /// <param name="id">Message ID.<br />消息 ID.</param>
    /// <param name="now">Earliest replay time.<br />最早可重放时间.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>True when the message was in the terminal state and was reset.<br />消息原先处于终止状态且已成功重置时返回 true.</returns>
    internal async Task<bool> ReplayAsync(DbConnection connection, string id, long now, CancellationToken token)
    {
        const string sql = """
            UPDATE maomi_pulsar_outbox
            SET status = 0, attempts = 0, retry_at = @now, last_error = NULL
            WHERE id = @id AND status = 3;
            """;
        await using var command = Create(connection, null, sql);
        BindKey(command, "@id", id);
        Bind(command, "@now", DbType.Int64, now);
        return await AffectedAsync(command, token) == 1;
    }

    /// <summary>
    /// Register the delivery once per scope in the caller's business transaction.<br />
    /// 在调用方的业务事务中按消费范围登记消息，避免重复消费.
    /// </summary>
    /// <param name="transaction">Active business transaction.<br />当前业务事务.</param>
    /// <param name="scope">Consumer scope hash.<br />消费范围的哈希值.</param>
    /// <param name="id">Message ID.<br />消息 ID.</param>
    /// <param name="now">Consumption time used for retention.<br />计算保留期限所用的消费时间.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>True for a new delivery. Rolling back the transaction also rolls back this registration.<br />首次登记返回 true，回滚业务事务时该登记也一并回滚.</returns>
    internal async Task<bool> EnterAsync(DbTransaction transaction, string scope, string id, long now, CancellationToken token)
    {
        // Reject oversized keys before MySQL INSERT IGNORE can truncate them.
        // 写入前拒绝过长的键，避免 MySQL 的 INSERT IGNORE 静默截断键值.
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scope.Length, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(id.Length, 32);

        string sql = database switch
        {
            PulsarDatabase.PostgreSql => """
                INSERT INTO maomi_pulsar_inbox (scope_id, id, consumed_at)
                VALUES (@scope, @id, @now)
                ON CONFLICT (scope_id, id) DO NOTHING;
                """,
            PulsarDatabase.MySql => """
                INSERT IGNORE INTO maomi_pulsar_inbox (scope_id, id, consumed_at)
                VALUES (@scope, @id, @now);
                """,
            PulsarDatabase.SqlServer => """
                INSERT INTO maomi_pulsar_inbox (scope_id, id, consumed_at)
                SELECT @scope, @id, @now
                WHERE NOT EXISTS (
                    SELECT 1 FROM maomi_pulsar_inbox WITH (UPDLOCK, HOLDLOCK)
                    WHERE scope_id = @scope AND id = @id
                );
                """,
            _ => throw new NotSupportedException($"Unsupported Pulsar database: {database}."),
        };
        await using var command = Create(Owner(transaction), transaction, sql);
        BindKey(command, "@scope", scope);
        BindKey(command, "@id", id);
        Bind(command, "@now", DbType.Int64, now);
        return await AffectedAsync(command, token) == 1;
    }

    /// <summary>
    /// Remove bounded batches of published outbox rows and committed inbox entries.<br />
    /// 分批清理已发布的发件记录及已提交的收件记录.
    /// </summary>
    /// <param name="connection">Open maintenance connection.<br />已打开的维护连接.</param>
    /// <param name="cutoff">Exclusive completion or consumption time cutoff.<br />仅删除完成时间或消费时间早于该时刻的记录.</param>
    /// <param name="take">Maximum rows to delete from each table.<br />每张表最多删除的记录数.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>Total number of rows removed from both tables.<br />两张表合计删除的记录数.</returns>
    internal async Task<int> CleanupAsync(DbConnection connection, long cutoff, int take, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(take);
        if (take == 0)
        {
            return 0;
        }

        var (outbox, inbox) = database switch
        {
            PulsarDatabase.PostgreSql => (
                """
                DELETE FROM maomi_pulsar_outbox WHERE seq IN (
                    SELECT seq FROM maomi_pulsar_outbox
                    WHERE status = 2 AND completed_at < @cutoff
                    ORDER BY completed_at, seq LIMIT @take FOR UPDATE SKIP LOCKED
                );
                """,
                """
                DELETE FROM maomi_pulsar_inbox WHERE (scope_id, id) IN (
                    SELECT scope_id, id FROM maomi_pulsar_inbox
                    WHERE consumed_at < @cutoff
                    ORDER BY consumed_at, scope_id, id LIMIT @take FOR UPDATE SKIP LOCKED
                );
                """),
            PulsarDatabase.MySql => (
                """
                DELETE FROM maomi_pulsar_outbox WHERE status = 2 AND completed_at < @cutoff
                ORDER BY completed_at, seq LIMIT @take;
                """,
                """
                DELETE FROM maomi_pulsar_inbox WHERE consumed_at < @cutoff
                ORDER BY consumed_at, scope_id, id LIMIT @take;
                """),
            PulsarDatabase.SqlServer => (
                """
                WITH expired AS (
                    SELECT TOP (@take) * FROM maomi_pulsar_outbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                    WHERE status = 2 AND completed_at < @cutoff
                    ORDER BY completed_at, seq
                )
                DELETE FROM expired;
                """,
                """
                WITH expired AS (
                    SELECT TOP (@take) * FROM maomi_pulsar_inbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                    WHERE consumed_at < @cutoff
                    ORDER BY consumed_at, scope_id, id
                )
                DELETE FROM expired;
                """),
            _ => throw new NotSupportedException($"Unsupported Pulsar database: {database}."),
        };

        int published = await DeleteAsync(outbox);
        int consumed = await DeleteAsync(inbox);
        return checked(published + consumed);

        async Task<int> DeleteAsync(string sql)
        {
            await using var command = Create(connection, null, sql);
            Bind(command, "@cutoff", DbType.Int64, cutoff);
            Bind(command, "@take", DbType.Int32, take);
            return await AffectedAsync(command, token);
        }
    }

    private static DbConnection Owner(DbTransaction transaction)
        => transaction.Connection ?? throw new InvalidOperationException("An active business transaction is required.");

    private static DbCommand Create(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static DbParameter Bind(DbCommand command, string name, DbType type, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    private void BindKey(DbCommand command, string name, string value)
        => Bind(command, name, database == PulsarDatabase.SqlServer ? DbType.AnsiString : DbType.String, value);

    private void BindText(DbCommand command, string name, string value)
    {
        var parameter = Bind(command, name, DbType.String, value);
        if (database == PulsarDatabase.SqlServer)
        {
            // Explicitly bind NVARCHAR(MAX) so large serialized payloads are never limited to 4,000 characters.
            // 显式使用 NVARCHAR(MAX)，避免序列化消息受到 4000 个字符的长度限制.
            parameter.Size = -1;
        }
    }

    private async Task<int> AffectedAsync(DbCommand command, CancellationToken token)
    {
        if (database != PulsarDatabase.SqlServer)
        {
            return await command.ExecuteNonQueryAsync(token);
        }

        // Read the statement's own row count even when the connection uses SET NOCOUNT ON.
        // 即使连接启用了 SET NOCOUNT ON，也能准确取得上一条语句影响的记录数.
        command.CommandText += " SELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(token))!;
    }
}
