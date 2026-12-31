// <copyright file="KafkaMessageSerializer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ;

/// <summary>
/// Use a Maomi serializer for a Kafka key or value without adding framing bytes.<br />
/// 用共享序列化器处理 Kafka 键或值，不附加额外的协议头.
/// </summary>
/// <typeparam name="T">Key or value type.<br />键或值类型.</typeparam>
public sealed class KafkaMessageSerializer<T> : ISerializer<T>, IDeserializer<T>
{
    private readonly IMessageSerializer _serializer;

    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaMessageSerializer{T}"/> class.<br />
    /// 创建适配器并检查消息类型.
    /// </summary>
    /// <param name="serializer">Thread-safe message serializer.<br />线程安全的消息序列化器.</param>
    public KafkaMessageSerializer(IMessageSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        if (!serializer.SerializerVerify<T>())
        {
            throw new ArgumentException($"{serializer.GetType().Name} does not support {typeof(T).FullName}.", nameof(serializer));
        }

        _serializer = serializer;
    }

    /// <inheritdoc/>
    public byte[] Serialize(T data, SerializationContext context)
        => data is null ? null! : _serializer.Serializer(data);

    /// <inheritdoc/>
    public T Deserialize(ReadOnlySpan<byte> data, bool isNull, SerializationContext context)
    {
        // Kafka distinguishes tombstones from valid zero-length payloads such as empty protobuf messages.
        // Kafka 的空值标记与合法的零字节消息（如空 Protobuf 消息）含义不同.
        if (isNull && default(T) is not null)
        {
            throw new InvalidOperationException($"Kafka null requires a nullable key or value type. Received {typeof(T).FullName}.");
        }

        return isNull ? default! : _serializer.Deserialize<T>(data)!;
    }
}
