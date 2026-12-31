// <copyright file="PulsarInbox.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Maomi.MQ.Pulsar.Transaction.Database;
using Maomi.MQ.Pulsar.Transaction.Diagnostics;

namespace Maomi.MQ.Pulsar.Transaction.Inbox;

/// <summary>
/// The inbox marker and business changes commit together.<br />
/// 收件箱记录和业务变更使用同一个事务提交.
/// </summary>
internal sealed class PulsarInbox(PulsarSession session, PulsarStore store) : IPulsarInbox
{
    /// <inheritdoc/>
    public async Task<bool> TryEnterAsync(DbTransaction transaction, string scope, Guid eventId, CancellationToken cancellationToken = default)
    {
        session.Check(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (eventId == Guid.Empty)
        {
            throw new ArgumentException("A non-empty event ID is required.", nameof(eventId));
        }

        // Fixed-width keys keep index sizes and case sensitivity independent of database collation.
        // 使用定长键，避免索引长度和数据库排序规则影响消费者标识的比较.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        var entered = await store.EnterAsync(transaction, key, eventId.ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellationToken);
        PulsarTransactionMetrics.Checked(entered);
        return entered;
    }

    /// <inheritdoc/>
    public async Task<bool> ConsumeOnceAsync<T>(PulsarConsumeContext<T> context, string source, Func<DbTransaction, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scope = context.GetPulsarInboxScope(source);
        ArgumentNullException.ThrowIfNull(handler);
        if (context.Settlement != null)
        {
            throw new InvalidOperationException("The Pulsar delivery was already settled.");
        }

        var id = context.Message.GetPulsarEventId();
        var token = context.CancellationToken;
        await using var connection = await session.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var entered = await TryEnterAsync(transaction, scope, id, token);
        if (entered)
        {
            await handler(transaction, token);
        }

        await transaction.CommitAsync(token);
        return entered;
    }
}
