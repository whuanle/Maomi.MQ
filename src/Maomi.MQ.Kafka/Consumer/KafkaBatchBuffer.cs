// <copyright file="KafkaBatchBuffer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Text;
using Confluent.Kafka;
using Maomi.MQ.Kafka.Tuning;

namespace Maomi.MQ.Kafka.Consumer;

/// <summary>
/// Bounded FIFO of batches for one partition, with one extra record allowed on a byte boundary.<br />
/// 单个分区的有界先进先出批次队列，按字节上限切分批次时可额外暂存一条记录.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
internal sealed class KafkaBatchBuffer<TKey, TValue>(KafkaSubscription<TKey, TValue> options, KafkaBatchTuner? tuner = null)
{
    private readonly Queue<IReadOnlyList<ConsumeResult<TKey, TValue>>> _ready = new();
    private List<ConsumeResult<TKey, TValue>> _records = new(Math.Min(options.BatchSize, 16));
    private long _bytes;
    private long _start;
    private int _countLimit = options.BatchSize;
    private long _byteLimit = options.MaxBatchBytes;

    /// <summary>
    /// Check the record, payload and latency thresholds.<br />
    /// 检查记录数、消息体字节数和等待时间是否达到阈值.
    /// </summary>
    /// <param name="now">Monotonic time in milliseconds.<br />单调时钟的当前读数，单位为毫秒.</param>
    /// <returns>Whether a batch is ready.<br />是否有批次可交给处理器.</returns>
    internal bool Due(long now) => _ready.Count != 0 || CurrentDue(now);

    /// <summary>
    /// Resume at half capacity to avoid pausing and resuming on every batch.<br />
    /// 缓冲量降至容量的一半或以下时恢复拉取，避免每处理一批就暂停和恢复一次.
    /// </summary>
    /// <param name="now">Monotonic time in milliseconds.<br />单调时钟的当前读数，单位为毫秒.</param>
    /// <param name="paused">Current partition pause state.<br />当前分区是否已暂停拉取.</param>
    /// <returns>Whether polling should be paused for this partition.<br />是否应暂停拉取该分区的记录.</returns>
    internal bool ShouldPause(long now, bool paused)
    {
        var count = _ready.Count + (CurrentDue(now) ? 1 : 0);
        return paused ? count > options.PrefetchBatchesPerPartition / 2 : count >= options.PrefetchBatchesPerPartition;
    }

    /// <summary>
    /// Append a record and finish the previous batch if adding it would exceed the limit.<br />
    /// 追加一条记录，若追加后会超出上限，则先结束上一批.
    /// </summary>
    /// <param name="record">A Kafka delivery.<br />Kafka 投递的一条记录.</param>
    /// <param name="now">Monotonic time in milliseconds.<br />单调时钟的当前读数，单位为毫秒.</param>
    internal void Add(ConsumeResult<TKey, TValue> record, long now)
    {
        var size = 0;
        if (options.MaxBatchBytes > 0)
        {
            size = options.EstimateBytes?.Invoke(record) ?? record.Message.Value switch
            {
                byte[] bytes => bytes.Length,
                string text => Encoding.UTF8.GetByteCount(text),
                _ => 0,
            };
            ArgumentOutOfRangeException.ThrowIfNegative(size);
        }

        if (CurrentDue(now) || (_records.Count > 0 && _bytes + size > _byteLimit))
        {
            _ready.Enqueue(TakeCurrent());
        }

        if (_records.Count == 0)
        {
            _start = now;
            if (tuner != null)
            {
                (_countLimit, _byteLimit) = tuner.Current;
            }
        }

        _records.Add(record);
        _bytes += size;
    }

    /// <summary>
    /// Transfer ownership of the oldest batch to a worker.<br />
    /// 将最早缓冲的批次移交给工作任务.
    /// </summary>
    /// <returns>The oldest buffered batch.<br />缓冲区中最早的批次.</returns>
    internal IReadOnlyList<ConsumeResult<TKey, TValue>> Take()
        => _ready.TryDequeue(out var batch) ? batch : TakeCurrent();

    /// <summary>
    /// Capacity pressure includes queued batches, a byte boundary or a full current batch.<br />
    /// 批次排队、按字节上限切分或当前批次已满均表示存在容量压力.
    /// </summary>
    internal bool Saturated => _ready.Count != 0 || _records.Count >= _countLimit || (_byteLimit > 0 && _bytes >= _byteLimit);

    private bool CurrentDue(long now) =>
        _records.Count >= _countLimit ||
        (_byteLimit > 0 && _bytes >= _byteLimit) ||
        (_records.Count > 0 && now - _start >= options.BatchTimeout.TotalMilliseconds);

    private IReadOnlyList<ConsumeResult<TKey, TValue>> TakeCurrent()
    {
        var records = _records;

        // Match sustained batch size without preallocating a full buffer for every cold partition.
        // 根据上一批的实际大小分配缓冲区，避免为每个不活跃的分区预先分配整批空间.
        _records = new(Math.Min(records.Count, 4096));
        _bytes = 0;
        return records;
    }
}
