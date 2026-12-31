// <copyright file="PublisherBackgroundService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Pool;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Default;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Data;
using System.Data.Common;

namespace Maomi.MQ.Transaction.Backgroud;

/// <summary>
/// Outbox dispatcher background service.
/// </summary>
public class PublisherBackgroundService : BackgroundService
{
    private readonly IMQTransactionOptions _transactionOptions;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ConnectionPool _connectionPool;
    private readonly ILogger<PublisherBackgroundService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PublisherBackgroundService"/> class.
    /// </summary>
    /// <param name="transactionOptions">Transaction options.</param>
    /// <param name="serviceScopeFactory">Scope factory.</param>
    /// <param name="connectionPool">RabbitMQ connection pool.</param>
    /// <param name="logger">Logger.</param>
    public PublisherBackgroundService(
        IMQTransactionOptions transactionOptions,
        IServiceScopeFactory serviceScopeFactory,
        ConnectionPool connectionPool,
        ILogger<PublisherBackgroundService> logger)
    {
        _transactionOptions = transactionOptions;
        _serviceScopeFactory = serviceScopeFactory;
        _connectionPool = connectionPool;
        _logger = logger;
    }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_transactionOptions.AutoCreateTable)
        {
            await EnsureTableAsync(cancellationToken);
        }

        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.WhenAll(Enumerable.Range(0, _transactionOptions.Publisher.DispatchConcurrency)
            .Select(_ => RunDispatcherAsync(stoppingToken)));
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

    private async Task RunDispatcherAsync(CancellationToken stoppingToken)
    {
        await using var channel = new OutboxChannel(_connectionPool);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var handled = await ProcessOnceAsync(channel, stoppingToken);
                if (handled > 0)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox dispatcher loop failed.");
            }

            await Task.Delay(_transactionOptions.Publisher.ScanDbInterval, stoppingToken);
        }
    }

    private async Task<int> ProcessOnceAsync(OutboxChannel channel, CancellationToken cancellationToken)
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var serviceProvider = scope.ServiceProvider;
        var databaseProvider = serviceProvider.GetRequiredService<IDatabaseProvider>();
        await using var dbConnection = _transactionOptions.Connection(serviceProvider);
        if (dbConnection.State != ConnectionState.Open)
        {
            await dbConnection.OpenAsync(cancellationToken);
        }

        var lockId = $"{_transactionOptions.NodeId}:{Guid.NewGuid():N}";
        var claimedAt = DateTimeOffset.UtcNow;
        var options = _transactionOptions.Publisher;
        IReadOnlyList<OutboxMessageEntity>? messages = null;
        await using (var transaction = await dbConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            using var lockCommand = dbConnection.CreateCommand();
            lockCommand.Transaction = transaction;

            if (databaseProvider is IOutboxClaimProvider claimProvider)
            {
                messages = await claimProvider.ClaimOutboxBatchAsync(
                    lockCommand, lockId, claimedAt, options.LockTimeout, options.MaxRetry, options.MaxFetchCountPerLoop, cancellationToken);
            }
            else if (await databaseProvider.TryLockOutboxBatchAsync(
                lockCommand, lockId, claimedAt, options.LockTimeout, options.MaxRetry, options.MaxFetchCountPerLoop, cancellationToken) <= 0)
            {
                messages = Array.Empty<OutboxMessageEntity>();
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (messages == null)
        {
            using var queryCommand = dbConnection.CreateCommand();
            messages = await databaseProvider.GetLockedOutboxBatchAsync(
                queryCommand,
                lockId,
                _transactionOptions.Publisher.MaxFetchCountPerLoop,
                cancellationToken);
        }

        if (messages.Count == 0)
        {
            return 0;
        }

        var publisher = serviceProvider.GetRequiredService<IChannelMessagePublisher>();
        var batch = databaseProvider as IOutboxBatchProvider;
        var batchSize = batch == null ? 1 : _transactionOptions.Publisher.ConfirmBatchSize;
        var confirmed = new List<long>(batchSize);
        var handled = 0;
        try
        {
            foreach (var message in messages)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Do not start more sends from a stale snapshot after a slow publish or pause.
                if (DateTimeOffset.UtcNow - claimedAt >= _transactionOptions.Publisher.LockTimeout)
                {
                    break;
                }

                if (await DispatchOneAsync(serviceProvider, databaseProvider, dbConnection, channel, publisher, message, cancellationToken))
                {
                    confirmed.Add(message.MessageId);
                    handled++;
                }

                if (confirmed.Count == batchSize)
                {
                    await FlushAsync();
                }
            }
        }
        finally
        {
            // Finish recording acknowledgements even on cooperative shutdown.
            await FlushAsync();
        }

        return handled;

        async Task FlushAsync()
        {
            if (confirmed.Count == 0)
            {
                return;
            }

            using var command = dbConnection.CreateCommand();
            var expected = confirmed.Count;
            try
            {
                int updated;
                if (batch != null)
                {
                    updated = await batch.MarkConfirmedAsync(command, lockId, confirmed, DateTimeOffset.UtcNow, CancellationToken.None);
                }
                else
                {
                    await using var tx = await dbConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                    command.Transaction = tx;
                    updated = await databaseProvider.MarkOutboxSucceededAsync(command, confirmed[0], lockId, DateTimeOffset.UtcNow) ? 1 : 0;
                    await tx.CommitAsync();
                }

                if (updated != expected)
                {
                    _logger.LogWarning("Outbox lease {LockId} completed {Updated} of {Expected} confirmed messages.", lockId, updated, expected);
                }
            }
            finally
            {
                confirmed.Clear();
            }
        }
    }

    private async Task<bool> DispatchOneAsync(
        IServiceProvider serviceProvider,
        IDatabaseProvider databaseProvider,
        DbConnection dbConnection,
        OutboxChannel channel,
        IChannelMessagePublisher publisher,
        OutboxMessageEntity message,
        CancellationToken cancellationToken)
    {
        var header = new MessageHeader
        {
            Id = MessageIdConverter.ToText(message.MessageId),
            Exchange = message.Exchange,
            RoutingKey = message.RoutingKey,
            Timestamp = message.CreateTime,
        };

        try
        {
            var stored = TransactionMessageStorageSerializer.DeserializeHeader(message.MessageHeader, _transactionOptions.JsonSerializerOptions);
            header = stored with { Id = header.Id, Exchange = message.Exchange, RoutingKey = message.RoutingKey };
            var properties = TransactionMessageStorageSerializer.CreateBasicProperties(header);
            properties.MessageId = header.Id;
            var bytes = TransactionMessageStorageSerializer.DeserializeBody(message.MessageBody);

            // The claim query already checks next_retry_time. Never sleep while holding a lease.
            await publisher.PublishChannelAsync(
                await channel.GetAsync(cancellationToken),
                message.Exchange,
                message.RoutingKey,
                header,
                bytes,
                properties,
                cancellationToken);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatch outbox message failed, messageId {MessageId}, exchange {Exchange}, routingKey {RoutingKey}.", message.MessageId, message.Exchange, message.RoutingKey);

            try
            {
                await using var tx = await dbConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                using var command = dbConnection.CreateCommand();
                command.Transaction = tx;

                var delay = _transactionOptions.Publisher.RetryInterval(
                    serviceProvider,
                    message.RoutingKey,
                    header,
                    message.RetryCount + 1);

                if (delay < TimeSpan.Zero)
                {
                    delay = TimeSpan.Zero;
                }

                var nextRetryTime = DateTimeOffset.UtcNow.Add(delay);
                var error = Truncate(ex.ToString(), _transactionOptions.Publisher.MaxErrorLength);
                var updated = await databaseProvider.MarkOutboxFailedAsync(
                    command,
                    message.MessageId,
                    message.LockId,
                    DateTimeOffset.UtcNow,
                    nextRetryTime,
                    error,
                    cancellationToken);

                if (updated)
                {
                    await tx.CommitAsync(cancellationToken);
                }
                else
                {
                    await tx.RollbackAsync(cancellationToken);
                }
            }
            catch (Exception dbEx)
            {
                _logger.LogError(dbEx, "Update outbox failed state failed, messageId {MessageId}.", message.MessageId);
            }

            try
            {
                var retryHandler = serviceProvider.GetService<IRetryTransactionHandler>();
                if (retryHandler != null)
                {
                    await retryHandler.HandleSendFailedAsync(message.Exchange, message.RoutingKey, message, ex, cancellationToken);
                }
            }
            catch (Exception handlerError) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(handlerError, "Failure callback threw for outbox message {MessageId}.", message.MessageId);
            }

            return false;
        }
    }

    private async Task EnsureTableAsync(CancellationToken cancellationToken)
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var serviceProvider = scope.ServiceProvider;
        var databaseProvider = serviceProvider.GetRequiredService<IDatabaseProvider>();
        await using var dbConnection = _transactionOptions.Connection(serviceProvider);
        if (dbConnection.State != ConnectionState.Open)
        {
            await dbConnection.OpenAsync(cancellationToken);
        }

        using var command = dbConnection.CreateCommand();
        await databaseProvider.EnsureTablesExistAsync(command, cancellationToken);
    }
}
