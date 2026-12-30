// <copyright file="KafkaBacklog.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ.Kafka.Tuning;

/// <summary>
/// Estimate outstanding offset distance using only cached client data on the poll thread.<br />
/// 在轮询线程上仅使用客户端缓存的偏移量估算消费积压.
/// </summary>
internal sealed class KafkaBacklog(
    Func<List<TopicPartition>> assignment,
    Func<TopicPartition, WatermarkOffsets> cachedWatermarks,
    Func<TopicPartition, long?> nextUnprocessed)
{
    /// <summary>
    /// Read the latest assignment every window. Never reuse a partial or stale measurement.<br />
    /// 每个采样窗口读取最新的分区分配结果，丢弃不完整或过期的测量值.
    /// </summary>
    /// <returns>Offset distance including buffered and in-flight records, or null when unavailable.<br />包含缓冲中和处理中记录的偏移量差，无法估算时为 null.</returns>
    internal long? Read()
    {
        try
        {
            var owned = assignment();
            if (owned.Count == 0)
            {
                return null;
            }

            long total = 0;
            foreach (var partition in owned)
            {
                var high = cachedWatermarks(partition).High.Value;
                var next = nextUnprocessed(partition);
                if (high < 0 || next is null or < 0 || next.Value > high)
                {
                    return null;
                }

                total = checked(total + (high - next.Value));
            }

            return total;
        }
        catch (Exception)
        {
            // Sampling is advisory. A missing or invalid native cache must not interrupt consumption.
            // 采样只为调节提供参考，原生客户端缓存缺失或无效时仍应继续消费.
            return null;
        }
    }
}
