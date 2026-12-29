// <copyright file="AmbientInbox.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using System.Data;
using System.Transactions;

namespace Maomi.MQ.Transaction.Default;

/// <summary>Runs a consumer or event handler and its inbox updates in one ambient transaction.</summary>
internal static class AmbientInbox
{
    /// <summary>Enters the barrier and runs the handler only for the current owner.</summary>
    /// <param name="serviceProvider">Consumer scope.</param>
    /// <param name="options">Database and timeout settings.</param>
    /// <param name="provider">Database implementation.</param>
    /// <param name="consumerName">Stable consumer identity.</param>
    /// <param name="messageHeader">Delivery metadata.</param>
    /// <param name="handler">Business callback.</param>
    /// <returns>A task completing after the transaction scope finishes.</returns>
    public static async Task ExecuteAsync(
        IServiceProvider serviceProvider,
        IMQTransactionOptions options,
        IDatabaseProvider provider,
        string consumerName,
        MessageHeader messageHeader,
        Func<Task> handler)
    {
        var now = DateTimeOffset.UtcNow;
        var lockId = $"{options.NodeId}:{Guid.NewGuid():N}";
        var messageId = MessageIdConverter.ParseRequired(messageHeader.Id, "MessageHeader.Id");
        var barrier = new InboxBarrierEntity
        {
            ConsumerName = consumerName,
            MessageId = messageId,
            MessageHeader = TransactionMessageStorageSerializer.SerializeHeader(messageHeader, options.JsonSerializerOptions),
            Exchange = messageHeader.Exchange ?? string.Empty,
            RoutingKey = messageHeader.RoutingKey ?? string.Empty,
            Status = (int)MessageStatus.Pending,
            LockId = lockId,
            LockTime = now,
            CreateTime = now,
            UpdateTime = now
        };

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.Transaction.Current?.IsolationLevel ?? System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        // Close between steps so a handler opening the same connection string can
        // reuse the enlisted physical connection instead of promoting the transaction.
        await using var db = options.Connection(serviceProvider);
        if (db.State != ConnectionState.Open)
        {
            await db.OpenAsync();
        }

        InboxBarrierEnterResult result;
        using (var command = db.CreateCommand())
        {
            result = await provider.TryEnterInboxBarrierAsync(command, barrier, options.Consumer.ProcessingTimeout);
        }

        if (result == InboxBarrierEnterResult.Busy)
        {
            throw new InvalidOperationException($"Inbox barrier is busy for consumer [{consumerName}] message [{messageId}].");
        }

        if (result == InboxBarrierEnterResult.Entered)
        {
            await db.CloseAsync();
            await handler();
            await db.OpenAsync();
            using var command = db.CreateCommand();
            if (!await provider.MarkInboxBarrierSucceededAsync(command, consumerName, messageId, lockId, DateTimeOffset.UtcNow))
            {
                throw new InvalidOperationException($"Failed to mark inbox barrier as succeeded for consumer [{consumerName}] message [{messageId}].");
            }
        }

        scope.Complete();
    }
}
