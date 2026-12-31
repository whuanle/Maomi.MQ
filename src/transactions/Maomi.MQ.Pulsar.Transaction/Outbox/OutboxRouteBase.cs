// <copyright file="OutboxRouteBase.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// Dispatches a route without loading CLR types from stored data.<br />
/// 使用注册路由发送消息，不从存储数据加载 CLR 类型.
/// </summary>
internal abstract class OutboxRouteBase
{
    /// <summary>
    /// Publish through the original typed producer.<br />
    /// 通过原有的强类型生产者发布.
    /// </summary>
    /// <param name="envelope">Stored message.<br />已保存的消息.</param>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>Broker receipt.<br />Broker 回执.</returns>
    internal abstract ValueTask<MessageId> PublishAsync(Envelope envelope, CancellationToken token);
}
