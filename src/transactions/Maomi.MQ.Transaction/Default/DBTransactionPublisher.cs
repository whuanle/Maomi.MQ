// <copyright file="DBTransactionPublisher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Transaction.Database;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using System.Data.Common;
using System.Globalization;

namespace Maomi.MQ.Transaction.Default;

/// <summary>
/// Message publisher that writes outbox rows in local transaction.
/// </summary>
public class DBTransactionPublisher : DefaultMessagePublisher, IDBTransactionPublisher, ITransactionMessagePublisher
{
    private readonly bool _hasConnection;
    private readonly DbConnection? _dbConnection;
    private readonly DbTransaction? _dbTransaction;
    private readonly IDatabaseProvider _databaseProvider;
    private readonly IMQTransactionOptions _transactionOptions;
    private readonly ITransactionMessageSerializer _serializerSelector;

    /// <summary>
    /// Initializes a new instance of the <see cref="DBTransactionPublisher"/> class.
    /// </summary>
    /// <param name="publisher">Base publisher.</param>
    /// <param name="dbConnection">Database connection.</param>
    /// <param name="dbTransaction">Database transaction.</param>
    internal DBTransactionPublisher(DefaultMessagePublisher publisher, DbConnection dbConnection, DbTransaction dbTransaction)
        : base(publisher)
    {
        ArgumentNullException.ThrowIfNull(dbConnection);
        ArgumentNullException.ThrowIfNull(dbTransaction);
        if (!ReferenceEquals(dbConnection, dbTransaction.Connection))
        {
            throw new InvalidOperationException("The provided dbConnection does not match dbTransaction.Connection.");
        }

        _hasConnection = true;
        _dbConnection = dbConnection;
        _dbTransaction = dbTransaction;
        _databaseProvider = _serviceProvider.GetRequiredService<IDatabaseProvider>();
        _transactionOptions = _serviceProvider.GetRequiredService<IMQTransactionOptions>();
        _serializerSelector = _serviceProvider.GetRequiredService<ITransactionMessageSerializer>();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DBTransactionPublisher"/> class.
    /// </summary>
    /// <param name="publisher">Base publisher.</param>
    internal DBTransactionPublisher(DefaultMessagePublisher publisher)
        : base(publisher)
    {
        _databaseProvider = _serviceProvider.GetRequiredService<IDatabaseProvider>();
        _transactionOptions = _serviceProvider.GetRequiredService<IMQTransactionOptions>();
        _serializerSelector = _serviceProvider.GetRequiredService<ITransactionMessageSerializer>();
    }

    /// <inheritdoc/>
    public override Task CustomPublishAsync<TMessage>(string exchange, string routingKey, TMessage message, BasicProperties? properties = null, CancellationToken cancellationToken = default)
    {
        // Registration is a database-only operation, even when RabbitMQ is unavailable.
        return RegisterAsync(exchange, routingKey, message, properties, cancellationToken);
    }

    /// <inheritdoc/>
    public override Task PublishChannelAsync<TMessage>(IChannel channel, string exchange, string reoutingKey, TMessage message, BasicProperties properties, CancellationToken cancellationToken = default)
    {
        return RegisterAsync(exchange, reoutingKey, message, properties, cancellationToken);
    }

    private async Task RegisterAsync<TMessage>(string exchange, string reoutingKey, TMessage message, BasicProperties? properties, CancellationToken cancellationToken)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (properties == null)
        {
            properties = new BasicProperties
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        if (!properties.IsDeliveryModePresent())
        {
            properties.DeliveryMode = DeliveryModes.Persistent;
        }

        var serializer = _serializerSelector.GetSerializer(message);

        var messageId = string.IsNullOrWhiteSpace(properties.MessageId)
            ? _idGen.NextId()
            : MessageIdConverter.ParseRequired(properties.MessageId, "BasicProperties.MessageId");
        var messageIdText = messageId.ToString(CultureInfo.InvariantCulture);
        MessageHeader messageHeader = new MessageHeader
        {
            Id = messageIdText,
            Timestamp = DateTimeOffset.UtcNow,
            AppId = _mqOptions.AppName,
            ContentType = serializer.ContentType,
            Type = message.GetType().FullName ?? typeof(TMessage).FullName ?? typeof(TMessage).Name,
            Exchange = exchange,
            RoutingKey = reoutingKey,
            Properties = properties
        };

        InitializeMessageProperties<TMessage>(properties, ref messageHeader, serializer);
        var body = serializer.Serializer(message);

        var now = DateTimeOffset.UtcNow;
        var outbox = new OutboxMessageEntity
        {
            MessageId = messageId,
            Exchange = exchange,
            RoutingKey = reoutingKey,
            MessageHeader = TransactionMessageStorageSerializer.SerializeHeader(messageHeader, _transactionOptions.JsonSerializerOptions),
            MessageBody = TransactionMessageStorageSerializer.SerializeBody(body),
            MessageText = _transactionOptions.Publisher.DisplayMessageText
                ? System.Text.Json.JsonSerializer.Serialize(message, _transactionOptions.JsonSerializerOptions)
                : "{}",
            RetryCount = 0,
            Status = (int)MessageStatus.Pending,
            NextRetryTime = now,
            CreateTime = now,
            UpdateTime = now
        };

        if (_hasConnection)
        {
            using var command = _dbConnection!.CreateCommand();
            command.Transaction = _dbTransaction;
            await _databaseProvider.InsertOutboxAsync(command, outbox, cancellationToken);
            return;
        }

        using var connection = _transactionOptions.Connection(_serviceProvider);
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        // Opening the connection enlists it in the caller's ambient transaction.
        using var insert = connection.CreateCommand();
        await _databaseProvider.InsertOutboxAsync(insert, outbox, cancellationToken);
    }
}
