// <copyright file="MySqlTransactionDatabaseProvider.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using System.Data.Common;
using System.Globalization;

namespace Maomi.MQ.Transaction.Mysql;

/// <summary>
/// MySQL transaction database provider.
/// </summary>
public sealed class MySqlTransactionDatabaseProvider : IDatabaseProvider, IDatabaseProviderNamed, IOutboxBatchProvider, ITransactionCleanupLock
{
    private readonly string _outboxTable;
    private readonly string _inboxTable;

    /// <summary>
    /// Initializes a new instance of the <see cref="MySqlTransactionDatabaseProvider"/> class.
    /// </summary>
    /// <param name="options">Transaction options.</param>
    public MySqlTransactionDatabaseProvider(IMQTransactionOptions options)
    {
        _outboxTable = Quote(options.Publisher.TableName);
        _inboxTable = Quote(options.Consumer.TableName);
    }

    /// <inheritdoc/>
    public string ProviderName => TransactionProviderNames.MySql;

    /// <inheritdoc/>
    public async Task EnsureTablesExistAsync(DbCommand command, CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(
            command,
            $"""
            CREATE TABLE IF NOT EXISTS {_outboxTable} (
              `message_id` bigint NOT NULL,
              `exchange` varchar(256) NOT NULL,
              `routing_key` varchar(256) NOT NULL,
              `message_header` longtext NOT NULL,
              `message_body` longtext NOT NULL,
              `message_text` longtext NOT NULL,
              `status` int NOT NULL,
              `retry_count` int NOT NULL,
              `next_retry_time` datetime(6) NOT NULL,
              `lock_id` varchar(128) NOT NULL,
              `lock_time` datetime(6) NULL,
              `last_error` longtext NOT NULL,
              `create_time` datetime(6) NOT NULL,
              `update_time` datetime(6) NOT NULL,
              PRIMARY KEY (`message_id`),
              INDEX `ix_outbox_status_next_retry` (`status`, `next_retry_time`),
              INDEX `ix_outbox_lock_time` (`lock_time`)
            ) ENGINE=InnoDB;
            """,
            cancellationToken);

        await ExecuteAsync(
            command,
            $"""
            CREATE TABLE IF NOT EXISTS {_inboxTable} (
              `consumer_name` varchar(200) NOT NULL,
              `message_id` bigint NOT NULL,
              `message_header` longtext NOT NULL,
              `exchange` varchar(256) NOT NULL,
              `routing_key` varchar(256) NOT NULL,
              `status` int NOT NULL,
              `lock_id` varchar(128) NOT NULL,
              `lock_time` datetime(6) NULL,
              `last_error` longtext NOT NULL,
              `create_time` datetime(6) NOT NULL,
              `update_time` datetime(6) NOT NULL,
              PRIMARY KEY (`consumer_name`, `message_id`),
              INDEX `ix_inbox_status_lock_time` (`status`, `lock_time`)
            ) ENGINE=InnoDB;
            """,
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task InsertOutboxAsync(DbCommand command, OutboxMessageEntity message, CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText =
            $"""
            INSERT INTO {_outboxTable}
            (`message_id`,`exchange`,`routing_key`,`message_header`,`message_body`,`message_text`,`status`,`retry_count`,`next_retry_time`,`lock_id`,`lock_time`,`last_error`,`create_time`,`update_time`)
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
        AddParameter(command, "@next_retry_time", ToDbTime(message.NextRetryTime));
        AddParameter(command, "@lock_id", message.LockId ?? string.Empty);
        AddParameter(command, "@lock_time", message.LockTime.HasValue ? ToDbTime(message.LockTime.Value) : DBNull.Value);
        AddParameter(command, "@last_error", message.LastError ?? string.Empty);
        AddParameter(command, "@create_time", ToDbTime(message.CreateTime));
        AddParameter(command, "@update_time", ToDbTime(message.UpdateTime));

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
                `status` = @processing,
                `lock_id` = @lock_id,
                `lock_time` = @now,
                `update_time` = @now
            WHERE
                `message_id` = @message_id
                AND `status` IN (@pending, @failed)
                AND (`lock_id` = '' OR `lock_id` IS NULL);
            """;

        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@pending", (int)MessageStatus.Pending);
        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@lock_id", lockId);
        AddParameter(command, "@now", ToDbTime(now));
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

        // Lock by primary key like the immediate publisher. A range UPDATE on the
        // status index can deadlock with an update that already owns the primary key.
        // Materialize a bounded candidate list before locking, so sorting cannot
        // take write locks on the entire pending backlog. Recheck eligibility under lock.
        var skipLocked = SupportsSkipLocked(command.Connection!.ServerVersion);
        command.Parameters.Clear();
        command.CommandText =
            $"""
            SELECT o.message_id
            FROM (
                SELECT message_id
                FROM {_outboxTable}
                WHERE retry_count < @max_retry AND next_retry_time <= @now
                  AND (status IN (@pending, @failed)
                    OR (status = @processing AND (lock_time IS NULL OR lock_time < @expire_time)))
                ORDER BY create_time, message_id
                LIMIT @window
            ) AS candidates
            STRAIGHT_JOIN {_outboxTable} AS o FORCE INDEX (PRIMARY)
              ON o.message_id = candidates.message_id
            WHERE o.retry_count < @max_retry AND o.next_retry_time <= @now
              AND (o.status IN (@pending, @failed)
                OR (o.status = @processing AND (o.lock_time IS NULL OR o.lock_time < @expire_time)))
            LIMIT @take
            FOR UPDATE {(skipLocked ? "SKIP LOCKED" : string.Empty)};
            """;

        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@pending", (int)MessageStatus.Pending);
        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@now", ToDbTime(now));
        AddParameter(command, "@expire_time", ToDbTime(expireTime));
        AddParameter(command, "@max_retry", maxRetry);
        AddParameter(command, "@take", take);
        AddParameter(command, "@window", (long)take * 4);

        var ids = new List<long>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_outboxTable} FORCE INDEX (PRIMARY)
            SET status = @processing, lock_id = @lock_id, lock_time = @now, update_time = @now
            WHERE message_id IN ({AddIds(command, ids)})
              AND retry_count < @max_retry AND next_retry_time <= @now
              AND (status IN (@pending, @failed)
                OR (status = @processing AND (lock_time IS NULL OR lock_time < @expire_time)));
            """;
        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@pending", (int)MessageStatus.Pending);
        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@lock_id", lockId);
        AddParameter(command, "@now", ToDbTime(now));
        AddParameter(command, "@expire_time", ToDbTime(expireTime));
        AddParameter(command, "@max_retry", maxRetry);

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
                `message_id`,`exchange`,`routing_key`,`message_header`,`message_body`,`message_text`,`status`,`retry_count`,`next_retry_time`,`lock_id`,`lock_time`,`last_error`,`create_time`,`update_time`
            FROM {_outboxTable}
            WHERE `lock_id` = @lock_id AND `status` = @processing
            ORDER BY `update_time` ASC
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
            UPDATE {_outboxTable} FORCE INDEX (PRIMARY)
            SET status = @succeeded, lock_id = '', lock_time = NULL, last_error = '', update_time = @now
            WHERE message_id IN ({AddIds(command, messageIds)}) AND status = @processing AND lock_id = @lock_id;
            """;
        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", ToDbTime(now));
        AddParameter(command, "@lock_id", lockId);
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
                `status` = @succeeded,
                `lock_id` = '',
                `lock_time` = NULL,
                `last_error` = '',
                `update_time` = @now
            WHERE `message_id` = @message_id AND `lock_id` = @lock_id;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", ToDbTime(now));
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
                `status` = @failed,
                `retry_count` = `retry_count` + 1,
                `next_retry_time` = @next_retry_time,
                `last_error` = @last_error,
                `lock_id` = '',
                `lock_time` = NULL,
                `update_time` = @now
            WHERE `message_id` = @message_id AND `lock_id` = @lock_id;
            """;

        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@next_retry_time", ToDbTime(nextRetryTime));
        AddParameter(command, "@last_error", errorMessage ?? string.Empty);
        AddParameter(command, "@now", ToDbTime(now));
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
        // A duplicate INSERT takes a shared record lock in InnoDB. Concurrent retries
        // then deadlock when upgrading it. Acquire an exclusive lock from the start.
        command.Parameters.Clear();
        command.CommandText =
            $"""
            INSERT INTO {_inboxTable}
            (`consumer_name`,`message_id`,`message_header`,`exchange`,`routing_key`,`status`,`lock_id`,`lock_time`,`last_error`,`create_time`,`update_time`)
            VALUES
            (@consumer_name,@message_id,@message_header,@exchange,@routing_key,@status,@lock_id,@lock_time,@last_error,@create_time,@update_time)
            ON DUPLICATE KEY UPDATE `message_id` = `message_id`;
            """;

        AddParameter(command, "@consumer_name", barrier.ConsumerName);
        AddParameter(command, "@message_id", barrier.MessageId);
        AddParameter(command, "@message_header", barrier.MessageHeader);
        AddParameter(command, "@exchange", barrier.Exchange);
        AddParameter(command, "@routing_key", barrier.RoutingKey);
        AddParameter(command, "@status", (int)MessageStatus.Pending);
        AddParameter(command, "@lock_id", barrier.LockId);
        AddParameter(command, "@lock_time", ToDbTime(barrier.LockTime ?? DateTimeOffset.UtcNow));
        AddParameter(command, "@last_error", barrier.LastError ?? string.Empty);
        AddParameter(command, "@create_time", ToDbTime(barrier.CreateTime));
        AddParameter(command, "@update_time", ToDbTime(barrier.UpdateTime));

        // Do not infer ownership from the insert count (UseAffectedRows changes it).
        await command.ExecuteNonQueryAsync(cancellationToken);
        return await TryUpdateInboxBarrierAsync(command, barrier, lockTimeout, cancellationToken);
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
                `status` = @succeeded,
                `lock_id` = '',
                `lock_time` = NULL,
                `last_error` = '',
                `update_time` = @now
            WHERE `consumer_name` = @consumer_name AND `message_id` = @message_id AND `lock_id` = @lock_id;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@now", ToDbTime(now));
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
                `status` = @failed,
                `lock_id` = '',
                `lock_time` = NULL,
                `last_error` = @last_error,
                `update_time` = @now
            WHERE `consumer_name` = @consumer_name AND `message_id` = @message_id AND `lock_id` = @lock_id;
            """;

        AddParameter(command, "@failed", (int)MessageStatus.Failed);
        AddParameter(command, "@last_error", errorMessage ?? string.Empty);
        AddParameter(command, "@now", ToDbTime(now));
        AddParameter(command, "@consumer_name", consumerName);
        AddParameter(command, "@message_id", messageId);
        AddParameter(command, "@lock_id", lockId);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAcquireCleanupLockAsync(DbCommand command, CancellationToken cancellationToken)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT GET_LOCK(SHA2(CONCAT(DATABASE(), @resource), 256), 0);";
        AddParameter(command, "@resource", $"maomi-cleanup:{_outboxTable}:{_inboxTable}");
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public async Task ReleaseCleanupLockAsync(DbCommand command)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT RELEASE_LOCK(SHA2(CONCAT(DATABASE(), @resource), 256));";
        AddParameter(command, "@resource", $"maomi-cleanup:{_outboxTable}:{_inboxTable}");
        await command.ExecuteScalarAsync(CancellationToken.None);
    }

    /// <inheritdoc/>
    public async Task<long> CountSucceededOutboxAsync(
        DbCommand command,
        CancellationToken cancellationToken = default)
    {
        command.Parameters.Clear();
        command.CommandText = $"SELECT COUNT(1) FROM {_outboxTable} WHERE `status` = @succeeded;";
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
        command.CommandText = $"SELECT COUNT(1) FROM {_inboxTable} WHERE `status` = @succeeded;";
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
            DELETE FROM {_outboxTable}
            WHERE `status` = @succeeded AND `update_time` < @cutoff_time
            ORDER BY `update_time` ASC
            LIMIT @take;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@cutoff_time", ToDbTime(cutoffTime));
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
            DELETE FROM {_inboxTable}
            WHERE `status` = @succeeded AND `update_time` < @cutoff_time
            ORDER BY `update_time` ASC
            LIMIT @take;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@cutoff_time", ToDbTime(cutoffTime));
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
            DELETE FROM {_outboxTable}
            WHERE `status` = @succeeded
            ORDER BY `update_time` ASC
            LIMIT @take;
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
            DELETE FROM {_inboxTable}
            WHERE `status` = @succeeded
            ORDER BY `update_time` ASC
            LIMIT @take;
            """;

        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@take", take);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks whether the server supports SKIP LOCKED for InnoDB outbox rows.</summary>
    /// <param name="version">Server version reported by the open connection.</param>
    /// <returns>True for MySQL 8+ and MariaDB 10.6+.</returns>
    internal static bool SupportsSkipLocked(ReadOnlySpan<char> version)
    {
        const string compatibilityPrefix = "5.5.5-";
        var isMariaDb = version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        if (isMariaDb && version.StartsWith(compatibilityPrefix, StringComparison.Ordinal))
        {
            // MariaDB 10.x can advertise a MySQL compatibility version before its own.
            version = version[compatibilityPrefix.Length..];
        }

        var suffix = version.IndexOf('-');
        if (!Version.TryParse(suffix < 0 ? version : version[..suffix], out var server))
        {
            return false;
        }

        return isMariaDb
            ? server.Major > 10 || (server.Major == 10 && server.Minor >= 6)
            : server.Major >= 8;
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

    private static DateTime ToDbTime(DateTimeOffset time)
    {
        return time.UtcDateTime;
    }

    private static string AddIds(DbCommand command, IReadOnlyList<long> ids)
    {
        var names = new string[ids.Count];
        for (int i = 0; i < ids.Count; i++)
        {
            names[i] = "@id" + i.ToString(CultureInfo.InvariantCulture);
            AddParameter(command, names[i], ids[i]);
        }

        return string.Join(",", names);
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

    private static string Quote(string name)
    {
        return $"`{name.Replace("`", "``", StringComparison.Ordinal)}`";
    }

    private async Task<InboxBarrierEnterResult> TryUpdateInboxBarrierAsync(
        DbCommand command,
        InboxBarrierEntity barrier,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken)
    {
        var expireTime = (barrier.LockTime ?? DateTimeOffset.UtcNow).Add(-lockTimeout);

        command.Parameters.Clear();
        command.CommandText =
            $"""
            UPDATE {_inboxTable}
            SET
                `status` = @processing,
                `lock_id` = @lock_id,
                `lock_time` = @lock_time,
                `message_header` = @message_header,
                `exchange` = @exchange,
                `routing_key` = @routing_key,
                `update_time` = @update_time
            WHERE
                `consumer_name` = @consumer_name
                AND `message_id` = @message_id
                AND `status` <> @succeeded
                AND (`status` <> @processing OR `lock_time` IS NULL OR `lock_time` < @expire_time);
            """;

        AddParameter(command, "@processing", (int)MessageStatus.Processing);
        AddParameter(command, "@succeeded", (int)MessageStatus.Succeeded);
        AddParameter(command, "@lock_id", barrier.LockId);
        AddParameter(command, "@lock_time", ToDbTime(barrier.LockTime ?? DateTimeOffset.UtcNow));
        AddParameter(command, "@message_header", barrier.MessageHeader);
        AddParameter(command, "@exchange", barrier.Exchange);
        AddParameter(command, "@routing_key", barrier.RoutingKey);
        AddParameter(command, "@update_time", ToDbTime(barrier.UpdateTime));
        AddParameter(command, "@consumer_name", barrier.ConsumerName);
        AddParameter(command, "@message_id", barrier.MessageId);
        AddParameter(command, "@expire_time", ToDbTime(expireTime));

        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows > 0)
        {
            return InboxBarrierEnterResult.Entered;
        }

        command.Parameters.Clear();
        command.CommandText =
            $"""
            SELECT `status` FROM {_inboxTable}
            WHERE `consumer_name` = @consumer_name AND `message_id` = @message_id
            FOR UPDATE;
            """;
        AddParameter(command, "@consumer_name", barrier.ConsumerName);
        AddParameter(command, "@message_id", barrier.MessageId);

        var status = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(status, CultureInfo.InvariantCulture) == (int)MessageStatus.Succeeded
            ? InboxBarrierEnterResult.AlreadyCompleted
            : InboxBarrierEnterResult.Busy;
    }
}
