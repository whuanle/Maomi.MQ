// <copyright file="TransactionEventMiddleware.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.EventBus;
using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Transaction.Default;

/// <summary>
/// Event middleware with inbox barrier.
/// </summary>
/// <typeparam name="TMessage">Message type.</typeparam>
public class TransactionEventMiddleware<TMessage> : IEventMiddleware<TMessage>
    where TMessage : class
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IMQTransactionOptions _transactionOptions;
    private readonly IDatabaseProvider _databaseProvider;
    private readonly IConsumerTypeProvider _consumerTypeProvider;
    private readonly ILogger<TransactionEventMiddleware<TMessage>> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransactionEventMiddleware{TMessage}"/> class.
    /// </summary>
    /// <param name="serviceProvider">Service provider.</param>
    /// <param name="transactionOptions">Transaction options.</param>
    /// <param name="databaseProvider">Database provider.</param>
    /// <param name="consumerTypeProvider">Consumer type provider.</param>
    /// <param name="logger"></param>
    public TransactionEventMiddleware(
        IServiceProvider serviceProvider,
        IMQTransactionOptions transactionOptions,
        IDatabaseProvider databaseProvider,
        IConsumerTypeProvider consumerTypeProvider,
        ILogger<TransactionEventMiddleware<TMessage>> logger)
    {
        _serviceProvider = serviceProvider;
        _transactionOptions = transactionOptions;
        _databaseProvider = databaseProvider;
        _consumerTypeProvider = consumerTypeProvider;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task ExecuteAsync(MessageHeader messageHeader, TMessage message, EventHandlerDelegate<TMessage> next)
    {
        var consumerName = ResolveConsumerQueueName();

        try
        {
            await AmbientInbox.ExecuteAsync(
                _serviceProvider,
                _transactionOptions,
                _databaseProvider,
                consumerName,
                messageHeader,
                () => next(messageHeader, message, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process event middleware message {MessageId}, event {EventType}.", messageHeader.Id, typeof(TMessage).FullName);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task FaildAsync(MessageHeader messageHeader, Exception ex, int retryCount, TMessage? message)
    {
        _ = messageHeader;
        _ = ex;
        _ = retryCount;
        _ = message;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<ConsumerState> FallbackAsync(MessageHeader messageHeader, TMessage? message, Exception? ex)
    {
        _ = messageHeader;
        _ = message;
        _ = ex;
        return Task.FromResult(ConsumerState.NackAndRequeue);
    }

    private string ResolveConsumerQueueName()
    {
        var consumerType = _consumerTypeProvider.FirstOrDefault(x => x.Event == typeof(TMessage));
        if (consumerType != null)
        {
            return consumerType.Queue;
        }

        return typeof(TMessage).FullName ?? typeof(TMessage).Name;
    }
}
