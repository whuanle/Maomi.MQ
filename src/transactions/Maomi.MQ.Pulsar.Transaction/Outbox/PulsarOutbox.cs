// <copyright file="PulsarOutbox.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;
using Maomi.MQ.Pulsar.Transaction.Database;

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// Writes to the caller's transaction without opening another connection.<br />
/// 使用调用方事务写入发件箱，不另开数据库连接.
/// </summary>
internal sealed class PulsarOutbox(PulsarSession session, PulsarStore store, RouteTable routes) : IPulsarOutbox
{
    /// <inheritdoc/>
    public async Task<Guid> EnqueueAsync<T>(DbTransaction transaction, string route, T value, PulsarOutboxMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        session.Check(transaction);
        var binding = routes.Get(route) as OutboxRoute<T> ?? throw new ArgumentException("The message type does not match the registered route.", nameof(route));
        metadata ??= new PulsarOutboxMetadata();
        var id = metadata.EventId ?? Guid.NewGuid();
        if (id == Guid.Empty || (metadata.Key != null && metadata.KeyBytes != null) || metadata.EventTime < DateTimeOffset.UnixEpoch)
        {
            throw new ArgumentException("Invalid event ID, partition key or event time.", nameof(metadata));
        }

        if (metadata.Properties != null)
        {
            foreach (var entry in metadata.Properties)
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value == null ||
                    entry.Key is PulsarTransactionExtensions.EventIdProperty or "traceparent" or "tracestate")
                {
                    throw new ArgumentException("Invalid or reserved Pulsar message property.", nameof(metadata));
                }
            }
        }

        var body = binding.Encode(value, metadata with { EventId = id });
        await store.InsertAsync(transaction, id.ToString("N"), route, body, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellationToken);
        return id;
    }
}
