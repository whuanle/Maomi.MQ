// <copyright file="PartitionProgress.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ.Kafka.Offsets;

/// <summary>
/// One queue per assignment generation. Advance in delivery order, even for compacted topics.<br />
/// 每次分区分配均使用独立队列，启用日志压缩的主题也按实际投递顺序推进偏移量.
/// </summary>
internal sealed class PartitionProgress(long? firstOffset = null)
{
    private readonly Queue<(TopicPartitionOffset Next, Task Work)> _pending = new();
    private long? _lastCommitted = firstOffset;

    /// <summary>
    /// Work awaiting the next consecutive completion, including completed later tasks.<br />
    /// 尚未按投递顺序推进进度的任务数，包含已提前完成的后续任务.
    /// </summary>
    internal int Count => _pending.Count;

    /// <summary>
    /// Last safe commit, cleared after acknowledgement by the broker.<br />
    /// 最近可安全提交的偏移量，收到 Broker 确认后清空.
    /// </summary>
    internal TopicPartitionOffset? Ready { get; private set; }

    /// <summary>
    /// First unfinished offset, independent of the commit interval and any later completed batches.<br />
    /// 尚未处理完成的起始偏移量，不受提交周期或后续任务提前完成的影响.
    /// </summary>
    internal long? NextUnprocessed => Ready?.Offset.Value ?? _lastCommitted;

    /// <summary>
    /// Register work in the order Kafka delivered it.<br />
    /// 按 Kafka 的实际投递顺序登记处理任务.
    /// </summary>
    /// <param name="next">Next partition offset.<br />分区的下一偏移量.</param>
    /// <param name="work">Delivery completion.<br />表示本次投递处理完成的任务.</param>
    internal void Enqueue(TopicPartitionOffset next, Task work) => _pending.Enqueue((next, work));

    /// <summary>
    /// Advance only through the successful prefix. Surface handler failures to the polling thread.<br />
    /// 只推进从队首起连续成功的任务对应的偏移量，并将处理器异常传回轮询线程.
    /// </summary>
    internal void Advance()
    {
        AdvanceSuccessful();
        if (_pending.TryPeek(out var head) && (head.Work.IsCanceled || head.Work.IsFaulted))
        {
            head.Work.GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Capture only the completed prefix during shutdown or revocation.<br />
    /// 停机或分区撤销时只记录从队首起连续完成的进度.
    /// </summary>
    internal void AdvanceSuccessful()
    {
        while (_pending.TryPeek(out var head) && head.Work.IsCompletedSuccessfully)
        {
            Ready = _pending.Dequeue().Next;
        }
    }

    /// <summary>
    /// Allow a nearly finished batch to release capacity before discarding the native fetch queue.<br />
    /// 在原生拉取队列可能被清空前，给即将完成的批次留出释放容量的时间.
    /// </summary>
    /// <param name="timeoutMs">Maximum time spent waiting on the poll thread.<br />轮询线程允许等待的最长时间，单位为毫秒.</param>
    /// <param name="token">Stop waiting when the subscription is stopping.<br />订阅停止时结束等待.</param>
    internal void WaitForHead(int timeoutMs, CancellationToken token = default)
    {
        if (_pending.TryPeek(out var head) && !head.Work.IsCompleted)
        {
            try
            {
                head.Work.Wait(timeoutMs, token);
            }
            catch (AggregateException)
            {
                // Advance rethrows the original handler exception rather than the Task.Wait wrapper.
                // Advance 重新抛出处理器的原始异常，去掉 Task.Wait 引入的外层异常.
            }
        }

        Advance();
    }

    /// <summary>
    /// Clear an offset after a successful commit.<br />
    /// 成功提交后清除待提交的偏移量.
    /// </summary>
    internal void MarkCommitted()
    {
        _lastCommitted = NextUnprocessed;
        Ready = null;
    }

    /// <summary>
    /// Wait for outstanding attempts without advancing a retired partition.<br />
    /// 等待在途处理尝试结束，保持已撤销分区的进度不变.
    /// </summary>
    /// <returns>Outstanding deliveries.<br />表示所有在途投递处理完成的任务.</returns>
    internal Task DrainAsync() => Task.WhenAll(_pending.Select(x => x.Work));
}
