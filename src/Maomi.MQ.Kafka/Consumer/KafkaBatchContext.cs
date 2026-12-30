// <copyright file="KafkaBatchContext.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ;

/// <summary>
/// Kafka records from a single partition.<br />
/// 来自同一 Kafka 分区的一批记录.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
public sealed class KafkaBatchContext<TKey, TValue> : KafkaConsumeContext<TKey, TValue>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaBatchContext{TKey,TValue}"/> class.<br />
    /// 初始化 <see cref="KafkaBatchContext{TKey,TValue}"/> 类的新实例.
    /// </summary>
    /// <param name="records">Ordered records for one partition.<br />同一分区内按投递顺序排列的记录.</param>
    /// <param name="nextOffset">First offset following the delivery.<br />本次投递的最后一条记录之后的偏移量.</param>
    /// <param name="groupMetadata">Group metadata for transactional handlers.<br />供事务处理器使用的消费组元数据.</param>
    internal KafkaBatchContext(IReadOnlyList<ConsumeResult<TKey, TValue>> records, TopicPartitionOffset nextOffset, IConsumerGroupMetadata? groupMetadata)
        : base(records[0], nextOffset, groupMetadata)
    {
        Records = records;
    }

    /// <summary>
    /// All records in delivery order, including the first one.<br />
    /// 按投递顺序排列的全部记录，包含第一条记录.
    /// </summary>
    public IReadOnlyList<ConsumeResult<TKey, TValue>> Records { get; }
}
