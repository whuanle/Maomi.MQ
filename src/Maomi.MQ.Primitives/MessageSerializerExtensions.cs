// <copyright file="MessageSerializerExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Select a serializer by the declared message type.<br />
/// 按声明的消息类型选择序列化器.
/// </summary>
public static class MessageSerializerExtensions
{
    /// <summary>
    /// Return the first matching serializer. Place catch-all serializers such as JSON last.<br />
    /// 按顺序返回首个匹配的序列化器，JSON 等通用实现应放在末尾.
    /// </summary>
    /// <typeparam name="T">Message type.<br />消息类型.</typeparam>
    /// <param name="serializers">Ordered serializers.<br />按优先级排列的序列化器.</param>
    /// <returns>The matching serializer.<br />匹配的序列化器.</returns>
    /// <exception cref="InvalidOperationException">No serializer supports the message type.<br />没有匹配的序列化器.</exception>
    public static IMessageSerializer ResolveSerializer<T>(this IEnumerable<IMessageSerializer> serializers)
    {
        ArgumentNullException.ThrowIfNull(serializers);
        foreach (var serializer in serializers)
        {
            if (serializer.SerializerVerify<T>())
            {
                return serializer;
            }
        }

        throw new InvalidOperationException($"No suitable message serializer found for message type [{typeof(T).FullName}].");
    }
}
