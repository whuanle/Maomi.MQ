// <copyright file="PulsarSerializationExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;
using System.Buffers;

namespace Maomi.MQ;

/// <summary>
/// Adapt message serializers to DotPulsar byte schemas.<br />
/// 将共享消息序列化器适配为 DotPulsar 字节 Schema.
/// </summary>
public static class PulsarSerializationExtensions
{
    /// <summary>
    /// Encode and decode raw message bytes for producers, subscriptions and readers.<br />
    /// 为生产者、订阅和 Reader 编解码原始消息字节.
    /// </summary>
    /// <typeparam name="T">Message type.<br />消息类型.</typeparam>
    /// <param name="serializer">Thread-safe message serializer.<br />线程安全的消息序列化器.</param>
    /// <returns>A byte schema without schema registry framing.<br />不附加注册中心协议头的字节 Schema.</returns>
    public static ISchema<T> AsPulsarSchema<T>(this IMessageSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        if (!serializer.SerializerVerify<T>())
        {
            throw new ArgumentException($"{serializer.GetType().Name} does not support {typeof(T).FullName}.", nameof(serializer));
        }

        return new MessageSchema<T>(serializer);
    }

    private sealed class MessageSchema<T>(IMessageSerializer serializer) : ISchema<T>
    {
        /// <inheritdoc/>
        public SchemaInfo SchemaInfo { get; } = new(
            Schema.ByteArray.SchemaInfo.Name,
            Schema.ByteArray.SchemaInfo.Data,
            Schema.ByteArray.SchemaInfo.Type,
            new Dictionary<string, string> { ["content-type"] = serializer.ContentType });

        /// <inheritdoc/>
        public ReadOnlySequence<byte> Encode(T message) => new(serializer.Serializer(message));

        /// <inheritdoc/>
        public T Decode(ReadOnlySequence<byte> bytes, byte[]? schemaVersion)
            => serializer.Deserialize<T>(bytes.IsSingleSegment ? bytes.FirstSpan : bytes.ToArray())!;
    }
}
