// <copyright file="EfCoreTransactionService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RabbitMQ.Client;
using System.Data.Common;

namespace Maomi.MQ.Transaction.EFCore.Default;

/// <summary>
/// Default implementation of <see cref="IEfCoreTransactionService"/>.
/// </summary>
public sealed class EfCoreTransactionService : IEfCoreTransactionService
{
    private readonly ITransactionOutboxService _outboxService;
    private readonly ITransactionBarrierService _barrierService;
    private readonly EfCoreTransactionOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="EfCoreTransactionService"/> class.
    /// </summary>
    /// <param name="outboxService">Outbox service.</param>
    /// <param name="barrierService">Barrier service.</param>
    /// <param name="options">EF Core options.</param>
    public EfCoreTransactionService(
        ITransactionOutboxService outboxService,
        ITransactionBarrierService barrierService,
        EfCoreTransactionOptions options)
    {
        _outboxService = outboxService;
        _barrierService = barrierService;
        _options = options;
    }

    /// <inheritdoc/>
    public Task<ITransactionOutboxPublisher> RegisterAutoAsync<TMessage>(
        DbContext dbContext,
        TMessage message,
        Action<BasicProperties>? properties = null,
        CancellationToken cancellationToken = default)
        where TMessage : class
    {
        return InTransactionAsync(
            dbContext,
            (connection, transaction, ct) => _outboxService.RegisterAutoAsync(connection, transaction, message, properties, ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ITransactionOutboxPublisher> RegisterAsync<TMessage>(
        DbContext dbContext,
        string exchange,
        string routingKey,
        TMessage message,
        BasicProperties? properties = null,
        CancellationToken cancellationToken = default)
        where TMessage : class
    {
        return InTransactionAsync(
            dbContext,
            (connection, transaction, ct) => _outboxService.RegisterAsync(connection, transaction, exchange, routingKey, message, properties, ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ITransactionOutboxPublisher> ExecuteAndRegisterAutoAsync<TMessage>(
        DbContext dbContext,
        Func<DbContext, CancellationToken, Task> businessAction,
        TMessage message,
        Action<BasicProperties>? properties = null,
        CancellationToken cancellationToken = default)
        where TMessage : class
    {
        return ExecuteAndRegisterCoreAsync(
            dbContext,
            businessAction,
            (connection, transaction, ct) => _outboxService.RegisterAutoAsync(connection, transaction, message, properties, ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ITransactionOutboxPublisher> ExecuteAndRegisterAsync<TMessage>(
        DbContext dbContext,
        Func<DbContext, CancellationToken, Task> businessAction,
        string exchange,
        string routingKey,
        TMessage message,
        BasicProperties? properties = null,
        CancellationToken cancellationToken = default)
        where TMessage : class
    {
        return ExecuteAndRegisterCoreAsync(
            dbContext,
            businessAction,
            (connection, transaction, ct) => _outboxService.RegisterAsync(connection, transaction, exchange, routingKey, message, properties, ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task ExecuteInBarrierAsync(
        DbContext dbContext,
        string consumerName,
        MessageHeader messageHeader,
        Func<DbContext, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        ArgumentNullException.ThrowIfNull(handler);

        await InTransactionAsync(
            dbContext,
            async (connection, transaction, ct) =>
            {
                var barrier = await _barrierService.EnterAsync(connection, transaction, consumerName, messageHeader, ct);
                if (barrier.EnterResult == InboxBarrierEnterResult.Busy)
                {
                    throw new InvalidOperationException($"Inbox barrier is busy for consumer [{consumerName}] message [{barrier.MessageId}].");
                }

                if (barrier.EnterResult == InboxBarrierEnterResult.AlreadyCompleted)
                {
                    return false;
                }

                await ExecuteBusinessAsync(dbContext, handler, ct);
                if (!await _barrierService.MarkSucceededAsync(connection, transaction, barrier, ct))
                {
                    throw new InvalidOperationException($"Failed to mark inbox barrier as succeeded for consumer [{consumerName}] message [{barrier.MessageId}].");
                }

                return true;
            },
            cancellationToken);
    }

    private static async Task<TResult> InTransactionAsync<TResult>(
        DbContext dbContext,
        Func<DbConnection, DbTransaction, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        var database = dbContext.Database;
        var current = database.CurrentTransaction;
        await using var owned = current == null ? await database.BeginTransactionAsync(cancellationToken) : null;
        var transaction = (current ?? owned!).GetDbTransaction();
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("EF Core transaction does not have an active DbConnection.");

        // Protect earlier work when the caller catches an error and continues the outer transaction.
        var savepoint = current is { SupportsSavepoints: true } ? "mq_" + Guid.NewGuid().ToString("N")[..24] : null;
        if (savepoint != null)
        {
            await current!.CreateSavepointAsync(savepoint, cancellationToken);
        }

        TResult result;
        try
        {
            result = await action(connection, transaction, cancellationToken);
        }
        catch (Exception ex) when (ex.GetBaseException() is DbException dbError && dbError.SqlState?.StartsWith("40", StringComparison.Ordinal) == true)
        {
            // A deadlock victim may already have lost its outer transaction and savepoints.
            throw;
        }
        catch
        {
            if (savepoint != null && transaction.Connection != null)
            {
                await current!.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                await current.ReleaseSavepointAsync(savepoint, CancellationToken.None);
            }

            // An owned transaction is rolled back by DisposeAsync, even on cancellation.
            throw;
        }

        if (owned != null)
        {
            await owned.CommitAsync(cancellationToken);
        }
        else if (savepoint != null)
        {
            await current!.ReleaseSavepointAsync(savepoint, cancellationToken);
        }

        return result;
    }

    private Task<ITransactionOutboxPublisher> ExecuteAndRegisterCoreAsync(
        DbContext dbContext,
        Func<DbContext, CancellationToken, Task> businessAction,
        Func<DbConnection, DbTransaction, CancellationToken, Task<ITransactionOutboxPublisher>> register,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(businessAction);
        return InTransactionAsync(
            dbContext,
            async (connection, transaction, ct) =>
            {
                await ExecuteBusinessAsync(dbContext, businessAction, ct);
                return await register(connection, transaction, ct);
            },
            cancellationToken);
    }

    private async Task ExecuteBusinessAsync(
        DbContext dbContext,
        Func<DbContext, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        await action(dbContext, cancellationToken);
        if (_options.AutoSaveChanges)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}
