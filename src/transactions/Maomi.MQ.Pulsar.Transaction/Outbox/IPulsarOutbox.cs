// <copyright file="IPulsarOutbox.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;

namespace Maomi.MQ;

/// <summary>
/// Persists a Pulsar send in a caller-owned local transaction.<br />
/// 在调用方的本地事务中登记待发送的 Pulsar 消息.
/// </summary>
public interface IPulsarOutbox
{
    /// <summary>
    /// Encode the value now and insert it without committing the transaction or contacting the broker.<br />
    /// 立即编码并写入发件箱，不提交业务事务，也不访问 Broker.
    /// </summary>
    /// <typeparam name="T">Registered schema type.<br />生产者注册的消息类型.</typeparam>
    /// <param name="transaction">Open business transaction.<br />尚未提交的业务事务.</param>
    /// <param name="route">Registered route name.<br />已注册的发送路由名.</param>
    /// <param name="value">Value encoded by the registered schema.<br />由生产者 Schema 编码的消息值.</param>
    /// <param name="metadata">Optional routing and delivery metadata.<br />可选的路由和投递元数据.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>The stable event ID, shared by all delivery attempts.<br />所有发送尝试共用的稳定事件 ID.</returns>
    Task<Guid> EnqueueAsync<T>(DbTransaction transaction, string route, T value, PulsarOutboxMetadata? metadata = null, CancellationToken cancellationToken = default);
}
