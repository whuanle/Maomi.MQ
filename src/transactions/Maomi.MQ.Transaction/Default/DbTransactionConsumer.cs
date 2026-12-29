// <copyright file="DbTransactionConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Transaction.Default;

/// <summary>
/// Wraps <see cref="IDbTransactionConsumer{TMessage}"/> with inbox barrier.
/// </summary>
/// <typeparam name="TMessage">Message type.</typeparam>
public class DbTransactionConsumer<TMessage> : IConsumer<TMessage>
    where TMessage : class
{
    private readonly IDbTransactionConsumer<TMessage> _innerConsumer;
    private readonly IServiceProvider _serviceProvider;
    private readonly IMQTransactionOptions _transactionOptions;
    private readonly IDatabaseProvider _databaseProvider;
    private readonly ILogger<DbTransactionConsumer<TMessage>> _logger;
    private readonly string _consumerName;

    /// <summary>
    /// Initializes a new instance of the <see cref="DbTransactionConsumer{TMessage}"/> class.
    /// </summary>
    /// <param name="innerConsumer">Inner consumer.</param>
    /// <param name="serviceProvider">Service provider.</param>
    /// <param name="transactionOptions">Transaction options.</param>
    /// <param name="databaseProvider">Database provider.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="consumerName">Consumer queue name.</param>
    public DbTransactionConsumer(
        IDbTransactionConsumer<TMessage> innerConsumer,
        IServiceProvider serviceProvider,
        IMQTransactionOptions transactionOptions,
        IDatabaseProvider databaseProvider,
        ILogger<DbTransactionConsumer<TMessage>> logger,
        string consumerName)
    {
        _innerConsumer = innerConsumer;
        _serviceProvider = serviceProvider;
        _transactionOptions = transactionOptions;
        _databaseProvider = databaseProvider;
        _logger = logger;
        _consumerName = consumerName;
    }

    /// <inheritdoc/>
    public async Task ExecuteAsync(MessageHeader messageHeader, TMessage message)
    {
        try
        {
            await AmbientInbox.ExecuteAsync(
                _serviceProvider,
                _transactionOptions,
                _databaseProvider,
                _consumerName,
                messageHeader,
                () => _innerConsumer.ExecuteAsync(messageHeader, message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process transaction consumer message {MessageId}, queue {Queue}.", messageHeader.Id, _consumerName);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task FaildAsync(MessageHeader messageHeader, Exception ex, int retryCount, TMessage message)
    {
        return _innerConsumer.FaildAsync(messageHeader, ex, retryCount, message);
    }

    /// <inheritdoc/>
    public Task<ConsumerState> FallbackAsync(MessageHeader messageHeader, TMessage? message, Exception? ex)
    {
        return _innerConsumer.FallbackAsync(messageHeader, message, ex);
    }
}
