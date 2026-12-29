// <copyright file="PostgresTransactionDatabaseProvider.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using System.Data.Common;
using System.Globalization;

namespace Maomi.MQ.Transaction.Postgres;

/// <summary>
/// PostgreSQL transaction database provider.
/// </summary>
public sealed class PostgresTransactionDatabaseProvider : IDatabaseProvider, IDatabaseProviderNamed, IOutboxBatchProvider, ITransactionCleanupLock
{
    private readonly string _outboxTable;
    private readonly string _inboxTable;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresTransactionDatabaseProvider"/> class.
    /// </summary>
    /// <param name="options">Transaction options.</param>
    public PostgresTransactionDatabaseProvider(IMQTransactionOptions options)
    {
        _outboxTable = Quote(options.Publisher.TableName);
        _inboxTable = Quote(options.Consumer.TableName);
    }

    /// <inheritdoc/>
    public string ProviderName => TransactionProviderNames.Postgres;

    /// <inheritdoc/>
    public async Task EnsureTablesExistAsync(DbCommand command, CancellationToken cancellationToken = default)
    {
        // Concurrent CREATE TABLE IF NOT EXISTS statements can still race in pg_type.
        // Serialize the schema setup only, and release the advisory lock on transaction end.
        await using var owned = command.Transaction == null
            ? await command.Connection!.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
            : null;
        if (owned != null)
        {
            command.Transaction = owned;
        }

        try
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@resource, 0));";
            AddParameter(command, "@resource", $"maomi-schema:{_outboxTable}:{_inboxTable}");
            await command.ExecuteNonQueryAsync(cancellationToken);
            await CreateTablesAsync(command, cancellationToken);
            if (owned != null)
            {
                await owned.CommitAsync(cancellationToken);
            }
        }
        finally
        {
            if (owned != null)
            {
                command.Transaction = null;
            }
        }
    }

    /// <inheritdoc/>
    public async Task InsertOutboxAsync(DbCommand command, OutboxMessageEntity message, CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            INSERT INTO {_outboxTable}
            (message_id,exchange,routing_key,message_header,message_body,message_text,status,retry_count,next_retry_time,lock_id,lock_time,last_error,create_time,update_time)
            VALUES
            (@message_id,@exchange,@routing_key,@message_header,@message_body,@message_text,@status,@retry_count,@next_retry_time,@lock_id,@lock_time,@last_error,@create_time,@update_time);
            """;

        AddParameter(command, "@message_id", message.MessageId);
        AddParameter(command, "@exchange", message.Exchange);
        AddParameter(command, "@routing_key", message.RoutingKey);
        AddParameter(command, "@message_header", message.MessageHeader);
        AddParameter(command, "@message_body", message.MessageBody);
        AddParameter(command, "@message_text", message.MessageText ?? "{}");
        AddParameter(command, "@status", message.Status);
        AddParameter(command, "@retry_count", message.RetryCount);
        AddParameter(command, "@next_retry_time", message.NextRetryTime.UtcDateTime);
        AddParameter(command, "@lock_id", message.LockId ?? string.Empty);
        AddParameter(command, "@lock_time", message.LockTime.HasValue ? message.LockTime.Value.UtcDateTime : DBNull.Value);
        AddParameter(command, "@last_error", message.LastError ?? string.Empty);
        AddParameter(command, "@create_time", message.CreateTime.UtcDateTime);
        AddParameter(command, "@update_time", message.UpdateTime.UtcDateTime);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> TryLockOutboxAsync(
        DbCommand command,
        long messageId,
        string lockId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_outboxTable}
            SET
                status = @processing,
                lock_id = @lock_id,
                lock_time = @now,
                update_time = @now
            WHERE
                message_id = @message_id
                AND status IN (@pending, @failed)
                AND (lock_id = '' OR lock_id IS NULL);
            """;

        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@pending", (int)MessageStatus.Pending);
        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@lock_id", lockId);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@message_id", messageId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<int> TryLockOutboxBatchAsync(
        DbCommand command,
        string lockId,
        DateTimeOffset now,
        TimeSpan lockTimeout,
        int maxRetry,
        int take,
        CancellationToken cancellationToken = default)
    {
        var expireTime = now.Add(-lockTimeout);

        command.Parameters.Clear();
        command.CommandText =
            $"""
            WITH cte AS (
                SELECT message_id
                FROM {_outboxTable}
                WHERE
                    retry_count < @max_retry
                    AND next_retry_time <= @now
                    AND (
                        status IN (@pending, @failed)
                        OR (status = @processing AND (lock_time IS NULL OR lock_time < @expire_time))
                    )
                ORDER BY create_time ASC
                LIMIT @take
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_outboxTable} AS o
            SET
                status = @processing,
                lock_id = @lock_id,
                lock_time = @now,
                update_time = @now
            FROM cte
            WHERE o.message_id = cte.message_id;
            """;

        AddParameter(command, "@max_retry", maxRetry);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@pending", (int)MessageStatus.Pending);
        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@expire_time", expireTime.UtcDateTime);
        AddParameter(command, "@take", take);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OutboxMessageEntity>> GetLockedOutboxBatchAsync(
        DbCommand command,
        string lockId,
        int take,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            SELECT
                message_id,exchange,routing_key,message_header,message_body,message_text,status,retry_count,next_retry_time,lock_id,lock_time,last_error,create_time,update_time
            FROM {_outboxTable}
            WHERE lock_id = @lock_id AND status = @processing
            ORDER BY update_time ASC
            LIMIT @take;
            """;

        AddParameter(command, "@lock_id", lockId);
        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@take", take);

        List<OutboxMessageEntity> rows = new();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadOutbox(reader));
        }

        return rows;
    }

    /// <inheritdoc/>
    public Task<int> MarkConfirmedAsync(
        DbCommand command,
        string lockId,
        IReadOnlyList<long> messageIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockId);
        if (messageIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_outboxTable}
            SET status = @succeeded, lock_id = '', lock_time = NULL, last_error = '', update_time = @now
            WHERE message_id = ANY(@ids) AND status = @processing AND lock_id = @lock_id;
            """;
        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@lock_id", lockId);
        AddParameter(command, "@ids", messageIds.ToArray());
        return command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> MarkOutboxSucceededAsync(
        DbCommand command,
        long messageId,
        string lockId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_outboxTable}
            SET
                status = @succeeded,
                lock_id = '',
                lock_time = NULL,
                last_error = '',
                update_time = @now
            WHERE message_id = @message_id AND lock_id = @lock_id;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@message_id", messageId);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> MarkOutboxFailedAsync(
        DbCommand command,
        long messageId,
        string lockId,
        DateTimeOffset now,
        DateTimeOffset nextRetryTime,
        string errorMessage,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_outboxTable}
            SET
                status = @failed,
                retry_count = retry_count + 1,
                next_retry_time = @next_retry_time,
                last_error = @last_error,
                lock_id = '',
                lock_time = NULL,
                update_time = @now
            WHERE message_id = @message_id AND lock_id = @lock_id;
            """;

        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@next_retry_time", nextRetryTime.UtcDateTime);
        AddParameter(command, "@last_error", errorMessage ?? string.Empty);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@message_id", messageId);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<InboxBarrierEnterResult> TryEnterInboxBarrierAsync(
        DbCommand command,
        InboxBarrierEntity barrier,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            INSERT INTO {_inboxTable}
            (consumer_name,message_id,message_header,exchange,routing_key,status,lock_id,lock_time,last_error,create_time,update_time)
            VALUES
            (@consumer_name,@message_id,@message_header,@exchange,@routing_key,@status,@lock_id,@lock_time,@last_error,@create_time,@update_time)
            ON CONFLICT (consumer_name, message_id) DO NOTHING;
            """;

        AddParameter(command, "@consumer_name", barrier.ConsumerName);
        AddParameter(command, "@message_id", barrier.MessageId);
        AddParameter(command, "@message_header", barrier.MessageHeader);
        AddParameter(command, "@exchange", barrier.Exchange);
        AddParameter(command, "@routing_key", barrier.RoutingKey);
        AddParameter(command, "@status", (int)MessageStatus.Processing);
        AddParameter(command, "@lock_id", barrier.LockId);
        AddParameter(command, "@lock_time", (barrier.LockTime ?? DateTimeOffset.UtcNow).UtcDateTime);
        AddParameter(command, "@last_error", barrier.LastError ?? string.Empty);
        AddParameter(command, "@create_time", barrier.CreateTime.UtcDateTime);
        AddParameter(command, "@update_time", barrier.UpdateTime.UtcDateTime);

        // Catching a unique violation would leave the caller's PostgreSQL transaction aborted.
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1
            ? InboxBarrierEnterResult.Entered
            : await TryUpdateInboxBarrierAsync(command, barrier, lockTimeout, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> MarkInboxBarrierSucceededAsync(
        DbCommand command,
        string consumerName,
        long messageId,
        string lockId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_inboxTable}
            SET
                status = @succeeded,
                lock_id = '',
                lock_time = NULL,
                last_error = '',
                update_time = @now
            WHERE consumer_name = @consumer_name AND message_id = @message_id AND lock_id = @lock_id;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@consumer_name", consumerName);
        AddParameter(command, "@message_id", messageId);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> MarkInboxBarrierFailedAsync(
        DbCommand command,
        string consumerName,
        long messageId,
        string lockId,
        DateTimeOffset now,
        string errorMessage,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_inboxTable}
            SET
                status = @failed,
                lock_id = '',
                lock_time = NULL,
                last_error = @last_error,
                update_time = @now
            WHERE consumer_name = @consumer_name AND message_id = @message_id AND lock_id = @lock_id;
            """;

        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@last_error", errorMessage ?? string.Empty);
        AddParameter(command, "@now", now.UtcDateTime);
        AddParameter(command, "@consumer_name", consumerName);
        AddParameter(command, "@message_id", messageId);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAcquireCleanupLockAsync(DbCommand command, CancellationToken cancellationToken)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@resource, 0));";
        AddParameter(command, "@resource", $"maomi-cleanup:{_outboxTable}:{_inboxTable}");
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public async Task ReleaseCleanupLockAsync(DbCommand command)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT pg_advisory_unlock(hashtextextended(@resource, 0));";
        AddParameter(command, "@resource", $"maomi-cleanup:{_outboxTable}:{_inboxTable}");
        await command.ExecuteScalarAsync(CancellationToken.None);
    }

    /// <inheritdoc/>
    public async Task<long> CountSucceededOutboxAsync(
        DbCommand command,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText = $"SELECT COUNT(1) FROM {_outboxTable} WHERE status = @succeeded;";
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public async Task<long> CountSucceededInboxAsync(
        DbCommand command,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText = $"SELECT COUNT(1) FROM {_inboxTable} WHERE status = @succeeded;";
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteSucceededOutboxBeforeAsync(
        DbCommand command,
        DateTimeOffset cutoffTime,
        int take,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            WITH picked AS (
                SELECT ctid
                FROM {_outboxTable}
                WHERE status = @succeeded AND update_time < @cutoff_time
                ORDER BY update_time ASC
                LIMIT @take
            )
            DELETE FROM {_outboxTable}
            WHERE ctid IN (SELECT ctid FROM picked);
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@cutoff_time", cutoffTime.UtcDateTime);
        AddParameter(command, "@take", take);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteSucceededInboxBeforeAsync(
        DbCommand command,
        DateTimeOffset cutoffTime,
        int take,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            WITH picked AS (
                SELECT ctid
                FROM {_inboxTable}
                WHERE status = @succeeded AND update_time < @cutoff_time
                ORDER BY update_time ASC
                LIMIT @take
            )
            DELETE FROM {_inboxTable}
            WHERE ctid IN (SELECT ctid FROM picked);
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@cutoff_time", cutoffTime.UtcDateTime);
        AddParameter(command, "@take", take);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteOldestSucceededOutboxAsync(
        DbCommand command,
        int take,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            WITH picked AS (
                SELECT ctid
                FROM {_outboxTable}
                WHERE status = @succeeded
                ORDER BY update_time ASC
                LIMIT @take
            )
            DELETE FROM {_outboxTable}
            WHERE ctid IN (SELECT ctid FROM picked);
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@take", take);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteOldestSucceededInboxAsync(
        DbCommand command,
        int take,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            WITH picked AS (
                SELECT ctid
                FROM {_inboxTable}
                WHERE status = @succeeded
                ORDER BY update_time ASC
                LIMIT @take
            )
            DELETE FROM {_inboxTable}
            WHERE ctid IN (SELECT ctid FROM picked);
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@take", take);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CreateTablesAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            command,
            $"""
            CREATE TABLE IF NOT EXISTS {_outboxTable} (
              message_id bigint NOT NULL,
              exchange varchar(256) NOT NULL,
              routing_key varchar(256) NOT NULL,
              message_header text NOT NULL,
              message_body text NOT NULL,
              message_text text NOT NULL,
              status int NOT NULL,
              retry_count int NOT NULL,
              next_retry_time timestamptz NOT NULL,
              lock_id varchar(128) NOT NULL,
              lock_time timestamptz NULL,
              last_error text NOT NULL,
              create_time timestamptz NOT NULL,
              update_time timestamptz NOT NULL,
              PRIMARY KEY (message_id)
            );
            """,
            cancellationToken);

        await ExecuteAsync(
            command,
            $"CREATE INDEX IF NOT EXISTS {IndexName("ix_outbox_status_next_retry", _outboxTable, "mq_publisher")} ON {_outboxTable} (status, next_retry_time);",
            cancellationToken);

        await ExecuteAsync(
            command,
            $"CREATE INDEX IF NOT EXISTS {IndexName("ix_outbox_lock_time", _outboxTable, "mq_publisher")} ON {_outboxTable} (lock_time);",
            cancellationToken);

        await ExecuteAsync(
            command,
            $"""
            CREATE TABLE IF NOT EXISTS {_inboxTable} (
              consumer_name varchar(200) NOT NULL,
              message_id bigint NOT NULL,
              message_header text NOT NULL,
              exchange varchar(256) NOT NULL,
              routing_key varchar(256) NOT NULL,
              status int NOT NULL,
              lock_id varchar(128) NOT NULL,
              lock_time timestamptz NULL,
              last_error text NOT NULL,
              create_time timestamptz NOT NULL,
              update_time timestamptz NOT NULL,
              PRIMARY KEY (consumer_name, message_id)
            );
            """,
            cancellationToken);

        await ExecuteAsync(
            command,
            $"CREATE INDEX IF NOT EXISTS {IndexName("ix_inbox_status_lock_time", _inboxTable, "mq_consumer")} ON {_inboxTable} (status, lock_time);",
            cancellationToken);
    }

    private async Task<InboxBarrierEnterResult> TryUpdateInboxBarrierAsync(
        DbCommand command,
        InboxBarrierEntity barrier,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken)
    {
        var current = await GetInboxStatusAsync(command, barrier.ConsumerName, barrier.MessageId, cancellationToken);
        if (current == null)
        {
            return InboxBarrierEnterResult.Busy;
        }

        if (current.Value.Status == (int)MessageStatus.Succeeded)
        {
            return InboxBarrierEnterResult.AlreadyCompleted;
        }

        var expireTime = (barrier.LockTime ?? DateTimeOffset.UtcNow).Add(-lockTimeout);

        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_inboxTable}
            SET
                status = @processing,
                lock_id = @lock_id,
                lock_time = @lock_time,
                message_header = @message_header,
                exchange = @exchange,
                routing_key = @routing_key,
                update_time = @update_time
            WHERE
                consumer_name = @consumer_name
                AND message_id = @message_id
                AND status <> @succeeded
                AND (status <> @processing OR lock_time IS NULL OR lock_time < @expire_time);
            """;

        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@lock_id", barrier.LockId);
        AddParameter(command, "@lock_time", (barrier.LockTime ?? DateTimeOffset.UtcNow).UtcDateTime);
        AddParameter(command, "@message_header", barrier.MessageHeader);
        AddParameter(command, "@exchange", barrier.Exchange);
        AddParameter(command, "@routing_key", barrier.RoutingKey);
        AddParameter(command, "@update_time", barrier.UpdateTime.UtcDateTime);
        AddParameter(command, "@consumer_name", barrier.ConsumerName);
        AddParameter(command, "@message_id", barrier.MessageId);
        AddParameter(command, "@expire_time", expireTime.UtcDateTime);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows > 0)
        {
            return InboxBarrierEnterResult.Entered;
        }

        current = await GetInboxStatusAsync(command, barrier.ConsumerName, barrier.MessageId, cancellationToken);
        if (current != null && current.Value.Status == (int)MessageStatus.Succeeded)
        {
            return InboxBarrierEnterResult.AlreadyCompleted;
        }

        return InboxBarrierEnterResult.Busy;
    }

    private async Task<(int Status, DateTimeOffset? LockTime)?> GetInboxStatusAsync(
        DbCommand command,
        string consumerName,
        long messageId,
        CancellationToken cancellationToken)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            SELECT status, lock_time
            FROM {_inboxTable}
            WHERE consumer_name = @consumer_name AND message_id = @message_id
            LIMIT 1;
            """;

        AddParameter(command, "@consumer_name", consumerName);
        AddParameter(command, "@message_id", messageId);

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var status = Convert.ToInt32(reader["status"], CultureInfo.InvariantCulture);
        DateTimeOffset? lockTime = null;
        if (!reader.IsDBNull(reader.GetOrdinal("lock_time")))
        {
            lockTime = ReadDateTimeOffset(reader["lock_time"]);
        }

        return (status, lockTime);
    }

    private static OutboxMessageEntity ReadOutbox(DbDataReader reader)
    {
        return new OutboxMessageEntity
        {
            MessageId = Convert.ToInt64(reader["message_id"], CultureInfo.InvariantCulture),
            Exchange = reader["exchange"].ToString() ?? string.Empty,
            RoutingKey = reader["routing_key"].ToString() ?? string.Empty,
            MessageHeader = reader["message_header"].ToString() ?? string.Empty,
            MessageBody = reader["message_body"].ToString() ?? string.Empty,
            MessageText = reader["message_text"].ToString() ?? string.Empty,
            Status = Convert.ToInt32(reader["status"], CultureInfo.InvariantCulture),
            RetryCount = Convert.ToInt32(reader["retry_count"], CultureInfo.InvariantCulture),
            NextRetryTime = ReadDateTimeOffset(reader["next_retry_time"]),
            LockId = reader["lock_id"].ToString() ?? string.Empty,
            LockTime = reader["lock_time"] is DBNull ? null : ReadDateTimeOffset(reader["lock_time"]),
            LastError = reader["last_error"].ToString() ?? string.Empty,
            CreateTime = ReadDateTimeOffset(reader["create_time"]),
            UpdateTime = ReadDateTimeOffset(reader["update_time"])
        };
    }

    private static DateTimeOffset ReadDateTimeOffset(object value)
    {
        if (value is DateTimeOffset offset)
        {
            return offset;
        }

        if (value is DateTime dateTime)
        {
            if (dateTime.Kind == DateTimeKind.Unspecified)
            {
                dateTime = DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
            }

            return new DateTimeOffset(dateTime.ToUniversalTime(), TimeSpan.Zero);
        }

        return DateTimeOffset.Parse(value.ToString() ?? string.Empty, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static async Task ExecuteAsync(DbCommand command, string sql, CancellationToken cancellationToken)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Index names are schema-wide in PostgreSQL. Keep the script names for default tables.
    private static string IndexName(string name, string quotedTable, string defaultTable)
    {
        if (quotedTable == Quote(defaultTable))
        {
            return name;
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(quotedTable));
        return name + "_" + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private static string Quote(string name)
    {
        return $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
