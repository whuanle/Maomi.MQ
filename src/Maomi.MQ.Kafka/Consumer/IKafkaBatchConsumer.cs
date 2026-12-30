// <copyright file="IKafkaBatchConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Handles ordered records from one Kafka partition.<br />
/// 按投递顺序处理同一 Kafka 分区内的一批记录.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
public interface IKafkaBatchConsumer<TKey, TValue>
{
    /// <summary>
    /// Process a batch. Throw on failure.<br />
    /// 处理一批记录，失败时抛出异常.
    /// </summary>
    /// <param name="context">Records and group metadata.<br />批次记录及消费组元数据.</param>
    /// <param name="cancellationToken">Cancelled on shutdown or partition revocation.<br />在服务关闭或分区被撤销时触发的取消令牌.</param>
    /// <returns>Handler completion.<br />表示处理完成的任务.</returns>
    Task ConsumeAsync(KafkaBatchContext<TKey, TValue> context, CancellationToken cancellationToken);
}
