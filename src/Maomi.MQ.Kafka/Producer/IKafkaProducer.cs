// <copyright file="IKafkaProducer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ;

/// <summary>
/// Reusable Kafka producer and delivery reports.<br />
/// 可复用的 Kafka 生产者，提供消息交付报告.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
public interface IKafkaProducer<TKey, TValue>
{
    /// <summary>
    /// Underlying client for transactions and advanced operations. Owned by DI.<br />
    /// 用于事务和高级操作的原生客户端，其生命周期由依赖注入容器管理.
    /// </summary>
    IProducer<TKey, TValue> Native { get; }

    /// <summary>
    /// Publish using the configured partitioner.<br />
    /// 使用已配置的分区器选择目标分区并发送消息.
    /// </summary>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="message">Kafka message.<br />Kafka 消息.</param>
    /// <param name="cancellationToken">Cancels waiting for delivery.<br />用于取消等待交付结果的令牌.</param>
    /// <returns>Kafka delivery report.<br />Kafka 交付报告.</returns>
    Task<DeliveryResult<TKey, TValue>> ProduceAsync(string topic, Message<TKey, TValue> message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publish to an explicit partition.<br />
    /// 将消息发送到指定分区.
    /// </summary>
    /// <param name="partition">Target partition.<br />目标分区.</param>
    /// <param name="message">Kafka message.<br />Kafka 消息.</param>
    /// <param name="cancellationToken">Cancels waiting for delivery.<br />用于取消等待交付结果的令牌.</param>
    /// <returns>Kafka delivery report.<br />Kafka 交付报告.</returns>
    Task<DeliveryResult<TKey, TValue>> ProduceAsync(TopicPartition partition, Message<TKey, TValue> message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publish in bounded windows. Kafka controls network batching and compression.<br />
    /// 分批并发发送消息，限制每批等待交付的数量，网络层的批量发送与压缩由 Kafka 客户端控制.
    /// </summary>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="messages">Kafka messages.<br />待发送的 Kafka 消息集合.</param>
    /// <param name="maxInFlight">Maximum pending delivery reports per call.<br />单次调用中同时等待的交付报告数量上限.</param>
    /// <param name="cancellationToken">Cancels waiting for delivery.<br />用于取消等待交付结果的令牌.</param>
    /// <returns>Reports in input order. Failed batches may have partially succeeded.<br />按输入顺序排列的交付报告，批量发送失败时可能已有部分消息交付成功.</returns>
    Task<DeliveryResult<TKey, TValue>[]> ProduceBatchAsync(string topic, IReadOnlyList<Message<TKey, TValue>> messages, int maxInFlight = 1024, CancellationToken cancellationToken = default);
}
