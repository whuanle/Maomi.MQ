// <copyright file="IPulsarProducer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;

namespace Maomi.MQ;

/// <summary>
/// Shared, schema-specific Pulsar producer.<br />
/// 使用指定 Schema 的共享 Pulsar 生产者.
/// </summary>
/// <typeparam name="T">Message type encoded by the native schema.<br />原生 Schema 要编码的消息类型.</typeparam>
public interface IPulsarProducer<T>
{
    /// <summary>
    /// Native producer including SendChannel. The connection owns its lifetime.<br />
    /// 提供 SendChannel 的原生生产者，其生命周期由连接管理.
    /// </summary>
    IProducer<T> Native { get; }

    /// <summary>
    /// Publish a value and await the broker-assigned identifier.<br />
    /// 发布消息并等待 Broker 分配消息 ID.
    /// </summary>
    /// <param name="value">Value encoded by the producer schema.<br />由生产者的 Schema 编码的消息值.</param>
    /// <param name="metadata">Per-send metadata including key, properties and optional delivery time. Do not reuse across sends.<br />本次发送的元数据，包括消息键、属性和可选的投递时间，每次发送应使用独立的元数据实例.</param>
    /// <param name="cancellationToken">Cancellation token for the send.<br />取消本次发送的令牌.</param>
    /// <returns>The broker message ID.<br />Broker 分配的消息 ID.</returns>
    /// <exception cref="OperationCanceledException">The send was cancelled.<br />发送操作已取消.</exception>
    ValueTask<MessageId> SendAsync(T value, MessageMetadata? metadata = null, CancellationToken cancellationToken = default);
}
