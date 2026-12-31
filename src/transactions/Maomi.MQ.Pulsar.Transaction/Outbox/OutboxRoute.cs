// <copyright file="OutboxRoute.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using DotPulsar;
using DotPulsar.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// Binds the database representation to a named native producer.<br />
/// 将数据库中的消息绑定到命名原生生产者.
/// </summary>
/// <typeparam name="T">Value type.<br />消息类型.</typeparam>
internal sealed class OutboxRoute<T> : OutboxRouteBase
{
    private readonly IServiceProvider _services;
    private readonly string _connection;
    private readonly string _producer;
    private readonly string _topic;
    private readonly ISchema<T> _schema;
    private readonly string _schemaIdentity;

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxRoute{T}"/> class.<br />
    /// 初始化 <see cref="OutboxRoute{T}"/> 类的新实例.
    /// </summary>
    /// <param name="services">Root service provider.<br />根服务提供程序.</param>
    /// <param name="connection">Connection name.<br />连接名.</param>
    /// <param name="producer">Producer alias.<br />生产者别名.</param>
    internal OutboxRoute(IServiceProvider services, string connection, string producer)
    {
        _services = services;
        _connection = connection;
        _producer = producer;
        var catalog = services.GetRequiredKeyedService<IReadOnlyDictionary<string, PulsarOptions.ProducerRegistration>>(connection);
        if (!catalog.TryGetValue(producer, out var registration) || registration.Schema is not ISchema<T> schema)
        {
            throw new InvalidOperationException($"Missing Pulsar producer '{connection}/{producer}' for {typeof(T)}.");
        }

        _topic = registration.Topic;
        _schema = schema;
        var info = schema.SchemaInfo;
        _schemaIdentity = JsonSerializer.Serialize(new { info.Type, info.Name, info.Data, Properties = info.Properties?.OrderBy(p => p.Key, StringComparer.Ordinal) });
    }

    /// <summary>
    /// Snapshot the native schema bytes and delivery metadata before the caller commits.<br />
    /// 在业务事务提交前保存原生 Schema 字节和投递元数据的快照.
    /// </summary>
    /// <param name="value">Typed message.<br />强类型消息.</param>
    /// <param name="metadata">Delivery metadata.<br />投递元数据.</param>
    /// <returns>Serialized envelope.<br />序列化后的消息信封.</returns>
    internal string Encode(T value, PulsarOutboxMetadata metadata)
    {
        var current = Activity.Current;
        var parent = current?.IdFormat == ActivityIdFormat.W3C ? current.Id : null;
        return JsonSerializer.Serialize(new Envelope(
            _connection, _producer, _topic, _schemaIdentity, _schema.Encode(value).ToArray(), metadata, parent, current?.TraceStateString));
    }

    /// <inheritdoc/>
    internal override ValueTask<MessageId> PublishAsync(Envelope envelope, CancellationToken token)
    {
        if (envelope.Connection != _connection || envelope.Producer != _producer || envelope.Topic != _topic || envelope.Schema != _schemaIdentity)
        {
            throw new InvalidOperationException("The stored Pulsar destination or schema has changed. Restore the old route to replay this event.");
        }

        var metadata = envelope.Metadata;
        var native = new MessageMetadata();
        if (metadata.Key != null)
        {
            native.Key = metadata.Key;
        }

        if (metadata.KeyBytes != null)
        {
            native.KeyBytes = metadata.KeyBytes;
        }

        if (metadata.OrderingKey != null)
        {
            native.OrderingKey = metadata.OrderingKey;
        }

        if (metadata.EventTime is { } time)
        {
            native.EventTimeAsDateTimeOffset = time;
        }

        if (metadata.DeliverAt is { } delivery)
        {
            native.DeliverAtTimeAsDateTimeOffset = delivery;
        }

        if (metadata.Properties != null)
        {
            foreach (var property in metadata.Properties)
            {
                native[property.Key] = property.Value;
            }
        }

        native[PulsarTransactionExtensions.EventIdProperty] = metadata.EventId!.Value.ToString("N");
        if (envelope.TraceParent != null)
        {
            native["traceparent"] = envelope.TraceParent;
            if (envelope.TraceState != null)
            {
                native["tracestate"] = envelope.TraceState;
            }
        }

        var message = _schema.Decode(new ReadOnlySequence<byte>(envelope.Payload), null);
        var connection = _services.GetRequiredKeyedService<IPulsarConnection>(_connection);
        return connection.GetProducer<T>(_producer).SendAsync(message, native, token);
    }
}
