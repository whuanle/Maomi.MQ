// <copyright file="KafkaConsumeContext.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ;

/// <summary>
/// One delivery or the first record in a batch.<br />
/// 单条投递的记录或批次中的首条记录.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
public class KafkaConsumeContext<TKey, TValue>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaConsumeContext{TKey,TValue}"/> class.<br />
    /// 初始化 <see cref="KafkaConsumeContext{TKey,TValue}"/> 类的新实例.
    /// </summary>
    /// <param name="record">A Kafka delivery.<br />Kafka 投递的一条记录.</param>
    /// <param name="nextOffset">First offset following the delivery.<br />本次投递的最后一条记录之后的偏移量.</param>
    /// <param name="groupMetadata">Group metadata for transactional handlers.<br />供事务处理器使用的消费组元数据.</param>
    internal KafkaConsumeContext(ConsumeResult<TKey, TValue> record, TopicPartitionOffset nextOffset, IConsumerGroupMetadata? groupMetadata)
    {
        Record = record;
        NextOffset = nextOffset;
        GroupMetadata = groupMetadata;
    }

    /// <summary>
    /// The first record, including key, headers, timestamp and partition.<br />
    /// 首条记录，包含消息键、消息头、时间戳和分区信息.
    /// </summary>
    public ConsumeResult<TKey, TValue> Record { get; }

    /// <summary>
    /// Offset immediately after the last record in this dispatch.<br />
    /// 本次分发的最后一条记录之后的偏移量.
    /// </summary>
    public TopicPartitionOffset NextOffset { get; }

    /// <summary>
    /// Consumer metadata for SendOffsetsToTransaction, available in transactional mode only.<br />
    /// 传给 SendOffsetsToTransaction 的消费组元数据，仅在事务模式下可用.
    /// </summary>
    public IConsumerGroupMetadata? GroupMetadata { get; }

    /// <summary>
    /// Whether this attempt requested an offset commit.<br />
    /// 本次处理是否已请求提交偏移量.
    /// </summary>
    internal bool CommitRequested { get; private set; }

    /// <summary>
    /// Request a commit on handler success in manual mode. Does not call the consumer directly.<br />
    /// 手动模式下请求在处理器成功返回后提交偏移量，此方法不会直接调用消费者.
    /// </summary>
    public void RequestCommit() => CommitRequested = true;
}
