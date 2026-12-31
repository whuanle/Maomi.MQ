// <copyright file="TransactionBarrierService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using System.Data;
using System.Data.Common;

namespace Maomi.MQ.Transaction.Default;

/// <summary>
/// Default implementation of <see cref="ITransactionBarrierService"/>.
/// </summary>
public sealed class TransactionBarrierService : ITransactionBarrierService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IMQTransactionOptions _transactionOptions;
    private readonly IDatabaseProvider _databaseProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransactionBarrierService"/> class.
    /// </summary>
    /// <param name="serviceProvider">Service provider.</param>
    /// <param name="transactionOptions">Transaction options.</param>
    /// <param name="databaseProvider">Database provider.</param>
    public TransactionBarrierService(
        IServiceProvider serviceProvider,
        IMQTransactionOptions transactionOptions,
        IDatabaseProvider databaseProvider)
    {
        _serviceProvider = serviceProvider;
        _transactionOptions = transactionOptions;
        _databaseProvider = databaseProvider;
    }

    /// <inheritdoc/>
    public async Task ExecuteInBarrierAsync(
        string consumerName,
        MessageHeader messageHeader,
        Func<DbConnection, DbTransaction, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);

        await using var dbConnection = _transactionOptions.Connection(_serviceProvider);
        if (dbConnection.State != ConnectionState.Open)
        {
            await dbConnection.OpenAsync(cancellationToken);
        }

        await using var dbTransaction = await dbConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var context = await EnterAsync(
            dbConnection,
            dbTransaction,
            consumerName,
            messageHeader,
            cancellationToken);

        if (context.EnterResult == InboxBarrierEnterResult.AlreadyCompleted)
        {
            await dbTransaction.CommitAsync(cancellationToken);
            return;
        }

        if (context.EnterResult == InboxBarrierEnterResult.Busy)
        {
            throw new InvalidOperationException($"Inbox barrier is busy for consumer [{consumerName}] message [{context.MessageId}].");
        }

        // Keep the barrier, but never commit partial business writes with a failure record.
        const string savepoint = "maomi_inbox";

        // Some drivers implement SaveAsync without overriding SupportsSavepoints.
        var saved = false;
        try
        {
            await dbTransaction.SaveAsync(savepoint, cancellationToken);
            saved = true;
        }
        catch (NotSupportedException)
        {
            // Disposing the transaction will roll back both the handler and the barrier.
        }

        try
        {
            await handler(dbConnection, dbTransaction, cancellationToken);
        }
        catch (DbException ex) when (ex.SqlState?.StartsWith("40", StringComparison.Ordinal) == true)
        {
            // Transaction rollback (including deadlocks) can invalidate every savepoint.
            // Preserve the original SQLSTATE so the caller can retry the whole operation.
            throw;
        }
        catch (Exception ex) when (saved && !cancellationToken.IsCancellationRequested && dbTransaction.Connection != null)
        {
            // SqlClient detaches a completed deadlock victim from its connection.
            // Attempting to roll it back to a savepoint would hide error 1205.
            await dbTransaction.RollbackAsync(savepoint, cancellationToken);
            if (await MarkFailedAsync(dbConnection, dbTransaction, context, ex, cancellationToken))
            {
                await dbTransaction.CommitAsync(cancellationToken);
            }

            throw;
        }

        if (!await MarkSucceededAsync(dbConnection, dbTransaction, context, cancellationToken))
        {
            throw new InvalidOperationException($"Failed to mark inbox barrier as succeeded for consumer [{consumerName}] message [{context.MessageId}].");
        }

        await dbTransaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<TransactionBarrierContext> EnterAsync(
        DbConnection dbConnection,
        DbTransaction dbTransaction,
        string consumerName,
        MessageHeader messageHeader,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionAndTransaction(dbConnection, dbTransaction);

        if (string.IsNullOrWhiteSpace(consumerName))
        {
            throw new ArgumentException("Consumer name is required.", nameof(consumerName));
        }

        if (string.IsNullOrWhiteSpace(messageHeader.Id))
        {
            throw new ArgumentException("Message header id is required.", nameof(messageHeader));
        }

        if (dbConnection.State != ConnectionState.Open)
        {
            await dbConnection.OpenAsync(cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var lockId = $"{_transactionOptions.NodeId}:{Guid.NewGuid():N}";
        var messageId = MessageIdConverter.ParseRequired(messageHeader.Id, "MessageHeader.Id");

        var barrier = new InboxBarrierEntity
        {
            ConsumerName = consumerName,
            MessageId = messageId,
            MessageHeader = TransactionMessageStorageSerializer.SerializeHeader(messageHeader, _transactionOptions.JsonSerializerOptions),
            Exchange = messageHeader.Exchange ?? string.Empty,
            RoutingKey = messageHeader.RoutingKey ?? string.Empty,
            Status = (int)MessageStatus.Pending,
            LockId = lockId,
            LockTime = now,
            LastError = string.Empty,
            CreateTime = now,
            UpdateTime = now
        };

        using var command = dbConnection.CreateCommand();
        command.Transaction = dbTransaction;
        var enterResult = await _databaseProvider.TryEnterInboxBarrierAsync(
            command,
            barrier,
            _transactionOptions.Consumer.ProcessingTimeout,
            cancellationToken);

        return new TransactionBarrierContext
        {
            ConsumerName = consumerName,
            MessageId = messageId,
            LockId = lockId,
            EnterResult = enterResult
        };
    }

    /// <inheritdoc/>
    public async Task<bool> MarkSucceededAsync(
        DbConnection dbConnection,
        DbTransaction dbTransaction,
        TransactionBarrierContext context,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionAndTransaction(dbConnection, dbTransaction);
        ValidateBarrierContext(context);

        using var command = dbConnection.CreateCommand();
        command.Transaction = dbTransaction;
        return await _databaseProvider.MarkInboxBarrierSucceededAsync(
            command,
            context.ConsumerName,
            context.MessageId,
            context.LockId,
            DateTimeOffset.UtcNow,
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> MarkFailedAsync(
        DbConnection dbConnection,
        DbTransaction dbTransaction,
        TransactionBarrierContext context,
        Exception exception,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionAndTransaction(dbConnection, dbTransaction);
        ValidateBarrierContext(context);
        ArgumentNullException.ThrowIfNull(exception);

        using var command = dbConnection.CreateCommand();
        command.Transaction = dbTransaction;
        return await _databaseProvider.MarkInboxBarrierFailedAsync(
            command,
            context.ConsumerName,
            context.MessageId,
            context.LockId,
            DateTimeOffset.UtcNow,
            Truncate(exception.ToString(), _transactionOptions.Consumer.MaxErrorLength),
            cancellationToken);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (maxLength <= 0 || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    private static void ValidateBarrierContext(TransactionBarrierContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(context.ConsumerName))
        {
            throw new ArgumentException("Consumer name is required.", nameof(context));
        }

        if (context.EnterResult != InboxBarrierEnterResult.Entered)
        {
            throw new InvalidOperationException("Only the owner of an entered inbox barrier can update its status.");
        }

        if (context.MessageId <= 0)
        {
            throw new ArgumentException("Message id is required.", nameof(context));
        }

        if (string.IsNullOrWhiteSpace(context.LockId))
        {
            throw new ArgumentException("Lock id is required.", nameof(context));
        }
    }

    private static void ValidateConnectionAndTransaction(DbConnection dbConnection, DbTransaction dbTransaction)
    {
        ArgumentNullException.ThrowIfNull(dbConnection);
        ArgumentNullException.ThrowIfNull(dbTransaction);

        if (!ReferenceEquals(dbConnection, dbTransaction.Connection))
        {
            throw new InvalidOperationException("The provided dbConnection does not match dbTransaction.Connection.");
        }
    }
}
