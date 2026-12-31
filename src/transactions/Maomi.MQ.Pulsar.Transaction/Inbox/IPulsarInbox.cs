// <copyright file="IPulsarInbox.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;

namespace Maomi.MQ;

/// <summary>
/// Guards business changes against repeated delivery of a Pulsar event.<br />
/// 在业务事务中防止重复处理同一 Pulsar 事件.
/// </summary>
public interface IPulsarInbox
{
    /// <summary>
    /// Insert a marker in the same transaction as the business writes. Roll back both on failure.<br />
    /// 在业务写入所用的事务中登记事件，处理失败时一并回滚.
    /// </summary>
    /// <param name="transaction">Open business transaction.<br />业务事务.</param>
    /// <param name="scope">Stable logical consumer identity including topic and subscription.<br />包含主题和订阅的稳定逻辑消费者标识.</param>
    /// <param name="eventId">Stable event ID, never a delivery-specific MessageId.<br />稳定的事件 ID，不使用每次投递的 MessageId.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>True if the caller should process the event.<br />首次登记返回 true，重复时应跳过业务逻辑.</returns>
    Task<bool> TryEnterAsync(DbTransaction transaction, string scope, Guid eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Run the handler in a fresh local transaction and commit before the host automatically acknowledges the delivery.<br />
    /// 在新事务内执行业务逻辑并提交，成功返回后由宿主自动确认.
    /// </summary>
    /// <typeparam name="T">Message type.<br />消息类型.</typeparam>
    /// <param name="context">Delivery from an auto-acknowledging subscription.<br />自动确认订阅的投递上下文.</param>
    /// <param name="source">Stable source identity including the cluster and topic. The subscription is added automatically.<br />包含集群和主题的稳定来源标识，框架自动追加订阅名.</param>
    /// <param name="handler">Use this transaction for every write. Do not commit or acknowledge manually.<br />所有业务写入使用传入的事务，请勿自行提交或确认.</param>
    /// <returns>False if a committed event was skipped.<br />跳过已提交的重复事件时返回 false.</returns>
    Task<bool> ConsumeOnceAsync<T>(PulsarConsumeContext<T> context, string source, Func<DbTransaction, CancellationToken, Task> handler);
}
