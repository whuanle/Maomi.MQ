// <copyright file="IPulsarConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// A handler for one Pulsar delivery.<br />
/// 处理单条 Pulsar 消息的处理器.
/// </summary>
/// <typeparam name="T">Type decoded by the subscription schema.<br />订阅所用 Schema 解码后的消息类型.</typeparam>
public interface IPulsarConsumer<T>
{
    /// <summary>
    /// Process one delivery. Parallel subscriptions may invoke multiple scoped handlers concurrently.<br />
    /// 处理一条消息，启用并发的订阅可同时调用不同作用域中的处理器.
    /// </summary>
    /// <param name="context">Native message and acknowledgement operations, valid during this call.<br />包含原生消息和确认操作的上下文，仅在本次调用期间有效.</param>
    /// <returns>A task that completes when processing finishes.<br />消息处理结束时完成的任务.</returns>
    Task ConsumeAsync(PulsarConsumeContext<T> context);
}
