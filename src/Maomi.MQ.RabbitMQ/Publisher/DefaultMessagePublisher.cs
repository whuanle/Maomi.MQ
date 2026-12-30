// <copyright file="DefaultMessagePublisher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable SA1401
#pragma warning disable SA1600
#pragma warning disable CS1591

using Maomi.MQ.Diagnostics;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace Maomi.MQ;

/// <summary>
/// <inheritdoc />
/// </summary>
public partial class DefaultMessagePublisher : IMessagePublisher, IChannelMessagePublisher
{
    protected readonly IServiceProvider _serviceProvider;
    protected readonly MqOptions _mqOptions;
    protected readonly ConnectionPool _connectionPool;
    protected readonly IConnectionObject _connectionObject;
    protected readonly IIdProvider _idGen;
    protected readonly ILogger _logger;
    protected readonly IPublisherDiagnostics _publisherDiagnostics;

    protected readonly Lazy<IRoutingProvider> _routingProvider;

    private readonly ConcurrentDictionary<Type, IRouterKeyOptions> _queueNameOptionsCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMessagePublisher"/> class.
    /// </summary>
    /// <param name="serviceProvider"></param>
    /// <param name="mqOptions"></param>
    /// <param name="connectionPool"></param>
    /// <param name="idGen"></param>
    /// <param name="loggerFactory"></param>
    public DefaultMessagePublisher(
        IServiceProvider serviceProvider,
        MqOptions mqOptions,
        ConnectionPool connectionPool,
        IIdProvider idGen,
        ILoggerFactory loggerFactory)
    {
        _serviceProvider = serviceProvider;
        _mqOptions = mqOptions;
        _connectionPool = connectionPool;
        _connectionObject = _connectionPool.Get();

        _idGen = idGen;
        _logger = loggerFactory.CreateLogger<DefaultMessagePublisher>();

        _publisherDiagnostics = serviceProvider.GetRequiredService<IPublisherDiagnostics>();

        _routingProvider = new Lazy<IRoutingProvider>(() => _serviceProvider.GetRequiredService<IRoutingProvider>());

        // The scoped routing cache only needs a write lock on the first use of each message type.
        _queueNameOptionsCache = new ConcurrentDictionary<Type, IRouterKeyOptions>(concurrencyLevel: 1, capacity: 17);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMessagePublisher"/> class.
    /// </summary>
    /// <param name="publisher"></param>
    protected DefaultMessagePublisher(DefaultMessagePublisher publisher)
    {
        _serviceProvider = publisher._serviceProvider;
        _routingProvider = publisher._routingProvider;
        _mqOptions = publisher._mqOptions;
        _connectionPool = publisher._connectionPool;
        _connectionObject = publisher._connectionObject;
        _idGen = publisher._idGen;
        _logger = publisher._logger;
        _publisherDiagnostics = publisher._publisherDiagnostics;
        _queueNameOptionsCache = publisher._queueNameOptionsCache;
    }

    /// <inheritdoc />
    public virtual Task AutoPublishAsync<TMessage>(TMessage message, Action<BasicProperties>? properties = null, CancellationToken cancellationToken = default)
        where TMessage : class
    {
        var basicProperties = new BasicProperties()
        {
            DeliveryMode = DeliveryModes.Persistent
        };

        if (properties != null)
        {
            properties.Invoke(basicProperties);
        }

        var queueName = _routingProvider.Value.Get(ResolveQueueNameOptions(message.GetType()));

        return CustomPublishAsync(queueName.Exchange ?? string.Empty, queueName.RoutingKey, message, basicProperties, cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task PublishAsync<TMessage>(string exchange, string routingKey, TMessage message, Action<BasicProperties> properties, CancellationToken cancellationToken = default)
        where TMessage : class
    {
        var basicProperties = new BasicProperties()
        {
            DeliveryMode = DeliveryModes.Persistent
        };

        if (properties != null)
        {
            properties.Invoke(basicProperties);
        }

        return CustomPublishAsync(exchange, routingKey, message, basicProperties, cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task PublishAsync<TMessage>(string exchange, string routingKey, TMessage message, BasicProperties? properties = default, CancellationToken cancellationToken = default)
    {
        if (properties == null)
        {
            properties = new BasicProperties()
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        return CustomPublishAsync(exchange, routingKey, message, properties, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task CustomPublishAsync<TMessage>(string exchange, string routingKey, TMessage message, BasicProperties? properties = default, CancellationToken cancellationToken = default)
    {
        if (properties == null)
        {
            properties = new BasicProperties()
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        await PublishChannelAsync(_connectionObject.DefaultChannel, exchange, routingKey, message, properties, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task PublishChannelAsync<TMessage>(IChannel channel, string exchange, string routingKey, TMessage message, BasicProperties properties, CancellationToken cancellationToken = default)
    {
        if (properties == null)
        {
            properties = new BasicProperties()
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        var messageSerializer = ResolveMessageSerializer(message);

        var messageId = string.IsNullOrWhiteSpace(properties.MessageId)
            ? _idGen.NextId().ToString(CultureInfo.InvariantCulture)
            : properties.MessageId;

        // All fields are supplied here, including the publisher's own message ID.
        var messageHeader = default(MessageHeader) with
        {
            Id = messageId,
            Timestamp = DateTimeOffset.Now,
            AppId = _mqOptions.AppName,
            ContentType = messageSerializer.ContentType,
            Type = typeof(TMessage).FullName!,
            Exchange = exchange,
            RoutingKey = routingKey,
            Properties = properties
        };

        InitializeMessageProperties<TMessage>(properties, ref messageHeader, messageSerializer);

        using Activity? activity = _publisherDiagnostics.Start(messageHeader, exchange, routingKey);

        byte[]? body = default;
        try
        {
            body = messageSerializer.Serializer(message);
            await channel.BasicPublishAsync(
                exchange: exchange,
                routingKey: routingKey,
                basicProperties: WithTraceContext(properties, activity),
                body: body,
                mandatory: true,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The message with id [{Id}] failed to send, exchange: [{Exchange}], routingKey: [{RoutingKey}].", messageHeader.Id, exchange, routingKey);
            _publisherDiagnostics.Exception(messageHeader, exchange, routingKey, ex, activity);
            throw;
        }
        finally
        {
            _publisherDiagnostics.RecordMessageSize(messageHeader, exchange, routingKey, body?.Length ?? 0, activity);
            _publisherDiagnostics.Stop(messageHeader, exchange, routingKey, activity);
        }
    }

    /// <inheritdoc />
    public virtual async Task PublishChannelAsync(IChannel channel, string exchange, string routingKey, MessageHeader messageHeader, byte[] message, BasicProperties properties, CancellationToken cancellationToken = default)
    {
        if (properties == null)
        {
            properties = new BasicProperties()
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        var resolvedId = string.IsNullOrWhiteSpace(messageHeader.Id)
            ? properties.MessageId
            : messageHeader.Id;
        if (!string.IsNullOrWhiteSpace(resolvedId) && string.IsNullOrWhiteSpace(properties.MessageId))
        {
            properties.MessageId = resolvedId;
        }

        var diagnosticsHeader = string.IsNullOrWhiteSpace(messageHeader.Id)
            ? messageHeader with { Id = resolvedId ?? string.Empty }
            : messageHeader;

        properties.Headers = properties.Headers ?? new Dictionary<string, object?>();
        using Activity? activity = _publisherDiagnostics.Start(diagnosticsHeader, exchange, routingKey);

        try
        {
            await channel.BasicPublishAsync(
                exchange: exchange,
                routingKey: routingKey,
                basicProperties: WithTraceContext(properties, activity),
                body: message,
                mandatory: true,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The message with id [{Id}] failed to send, exchange: [{Exchange}], routingKey: [{RoutingKey}].", diagnosticsHeader.Id, exchange, routingKey);
            _publisherDiagnostics.Exception(diagnosticsHeader, exchange, routingKey, ex, activity);
            throw;
        }
        finally
        {
            _publisherDiagnostics.RecordMessageSize(diagnosticsHeader, exchange, routingKey, message?.Length ?? 0, activity);
            _publisherDiagnostics.Stop(diagnosticsHeader, exchange, routingKey, activity);
        }
    }

    protected virtual void InitializeMessageProperties<TMessage>(BasicProperties properties, ref MessageHeader messageHeader)
    {
        var messageSerializer = ResolveMessageSerializer<TMessage>();
        InitializeMessageProperties<TMessage>(properties, ref messageHeader, messageSerializer);
    }

    protected virtual void InitializeMessageProperties<TMessage>(BasicProperties properties, ref MessageHeader messageHeader, IMessageSerializer messageSerializer)
    {
        properties.AppId = _mqOptions.AppName;
        properties.ContentType = messageSerializer.ContentType;
        properties.MessageId = string.IsNullOrWhiteSpace(properties.MessageId)
            ? messageHeader.Id
            : properties.MessageId;
        properties.Timestamp = new AmqpTimestamp(messageHeader.Timestamp.ToUnixTimeMilliseconds());
        properties.Type = typeof(TMessage).FullName;

        properties.Headers = properties.Headers ?? new Dictionary<string, object?>();
    }

    private static BasicProperties WithTraceContext(BasicProperties properties, Activity? activity)
    {
        if (activity?.IdFormat != ActivityIdFormat.W3C || activity.Id == null)
        {
            return properties;
        }

        // The client injects its own span only when RabbitMQ.Client.Publisher is enabled.
        // Give it a per-send copy so neither injector leaks context into reused properties.
        var original = properties.Headers;
        var headers = original == null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>(original);
        if (original?.ContainsKey("traceparent") != true && original?.ContainsKey("tracestate") != true)
        {
            headers["traceparent"] = activity.Id;
            if (!string.IsNullOrEmpty(activity.TraceStateString))
            {
                headers["tracestate"] = activity.TraceStateString;
            }
        }

        return new BasicProperties(properties) { Headers = headers };
    }

    private IRouterKeyOptions ResolveQueueNameOptions(Type messageType)
    {
        if (_queueNameOptionsCache.TryGetValue(messageType, out var queueNameOptions))
        {
            return queueNameOptions;
        }

        IRouterKeyOptions? queueName = messageType.GetCustomAttribute<RouterKeyAttribute>();
        if (queueName == null)
        {
            throw new InvalidOperationException($"The message type [{messageType.FullName}] does not have the [{nameof(RouterKeyAttribute)}] attribute.");
        }

        _queueNameOptionsCache.TryAdd(messageType, queueName);
        return queueName;
    }

    private IMessageSerializer ResolveMessageSerializer<TMessage>(TMessage message)
    {
        // A serializer can match on message values. Check in registration order on every publish.
        if (_mqOptions.MessageSerializers is IReadOnlyList<IMessageSerializer> serializers)
        {
            for (var i = 0; i < serializers.Count; i++)
            {
                var serializer = serializers[i];
                if (serializer.SerializerVerify(message))
                {
                    return serializer;
                }
            }
        }
        else
        {
            foreach (var serializer in _mqOptions.MessageSerializers)
            {
                if (serializer.SerializerVerify(message))
                {
                    return serializer;
                }
            }
        }

        var messageType = message?.GetType() ?? typeof(TMessage);
        throw new InvalidOperationException($"No suitable message serializer found for message type [{messageType.FullName}].");
    }

    private IMessageSerializer ResolveMessageSerializer<TMessage>()
    {
        foreach (var item in _mqOptions.MessageSerializers)
        {
            if (item.SerializerVerify<TMessage>())
            {
                return item;
            }
        }

        throw new InvalidOperationException($"No suitable message serializer found for message type [{typeof(TMessage).FullName}].");
    }
}
