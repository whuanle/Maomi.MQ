// <copyright file="KafkaConsumerService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using Confluent.Kafka;
using Maomi.MQ.Kafka.Consumer;
using Maomi.MQ.Kafka.Diagnostics;
using Maomi.MQ.Kafka.Offsets;
using Maomi.MQ.Kafka.Tuning;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Kafka.Hosts;

/// <summary>
/// Serializes all native consumer access while application handlers run on a bounded set of workers.<br />
/// 在同一线程上串行访问原生消费者，同时限制业务处理器的并发数.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
internal sealed class KafkaConsumerService<TKey, TValue>(
    string name,
    string topic,
    KafkaSubscription<TKey, TValue> options,
    ILogger<KafkaConsumerService<TKey, TValue>> logger,
    Func<KafkaBatchContext<TKey, TValue>, CancellationToken, Task> invoke)
    : BackgroundService
{
    private readonly Dictionary<(string Topic, int Partition), PartitionState> _partitions = new();
    private readonly List<Task> _retiring = new();
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrency);
    private readonly List<TopicPartitionOffset> _offsets = new();
    private readonly KafkaCommitRetry _commitRetry = new();
    private readonly KafkaBatchTuner? _tuner = options.AutoTune is { } tune
        ? new KafkaBatchTuner(tune, options.BatchSize, options.MaxBatchBytes, name, topic, logger)
        : null;

    private readonly int _graceMs = (int)Math.Ceiling(options.PauseGracePeriod.TotalMilliseconds);
    private long _resumeGraceAt;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Factory.StartNew(
                () => Poll(stoppingToken),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
        }
        finally
        {
            await Task.WhenAll(_retiring).ConfigureAwait(false);
            _slots.Dispose();
        }
    }

    // All consumer calls, including rebalance callbacks, happen on this thread.
    // 所有消费者操作及重平衡回调均在此线程执行.
    private void Poll(CancellationToken token)
    {
        var builder = new ConsumerBuilder<TKey, TValue>(options.Config);
        options.ConfigureBuilder?.Invoke(builder);
        builder.SetPartitionsAssignedHandler((_, assigned) =>
        {
            _tuner?.Reset();
            KafkaTelemetry.Rebalances.Add(1);
            logger.LogInformation("Kafka {Name} assigned {Count} partitions of {Topic}", name, assigned.Count, topic);
        });
        builder.SetPartitionsRevokedHandler((client, revoked) =>
        {
            try
            {
                Commit(client, Owned(revoked), final: true);
                foreach (var state in Owned(revoked))
                {
                    // librdkafka can retain the application pause flag across incremental reassignments.
                    // Clear only the outgoing partitions before the native unassign, leaving retained work intact.
                    // librdkafka 在增量调整分区分配时可能保留应用设置的暂停标记。
                    // 原生客户端解除分配前只清除即将移交的分区标记，保留其他分区的处理状态.
                    if (state.Paused)
                    {
                        client.Resume(state.Assignment);
                    }
                }
            }
            finally
            {
                Retire(revoked);
            }
        });
        builder.SetPartitionsLostHandler((_, lost) => Retire(lost));

        using var consumer = builder.Build();
        Func<long?>? readBacklog = null;
        if (options.AutoTune?.UseResourceFeedback == true)
        {
            readBacklog = new KafkaBacklog(() => consumer.Assignment, consumer.GetWatermarkOffsets, NextUnprocessed).Read;
        }

        try
        {
            consumer.Subscribe(topic);
            long lastCommit = Environment.TickCount64, lastSweep = lastCommit;
            while (!token.IsCancellationRequested)
            {
                var now = Environment.TickCount64;
                if (now != lastSweep)
                {
                    lastSweep = now;
                    _retiring.RemoveAll(x => x.IsCompletedSuccessfully);
                    foreach (var state in _partitions.Values)
                    {
                        state.Progress.Advance();
                        Schedule(consumer, state, now);
                    }

                    _tuner?.Evaluate(readBacklog);
                    if (now >= _commitRetry.NextAttempt && now - lastCommit >= options.CommitInterval.TotalMilliseconds)
                    {
                        Commit(consumer, _partitions.Values);
                        lastCommit = now;
                    }
                }

                var record = consumer.Consume(_partitions.Count == 0 ? 50 : 1);
                if (record == null || record.IsPartitionEOF || token.IsCancellationRequested)
                {
                    continue;
                }

                // ConsumeResult.TopicPartition creates a new object on every access.
                // 每次访问 ConsumeResult.TopicPartition 都会创建一个新对象.
                var key = (record.Topic, record.Partition.Value);
                if (!_partitions.TryGetValue(key, out var current))
                {
                    current = new PartitionState(record.TopicPartition, record.Offset.Value, options, token, _tuner);
                    _partitions.Add(key, current);
                }

                if (current.Paused)
                {
                    throw new InvalidOperationException("Kafka delivered a record for a paused partition.");
                }

                now = Environment.TickCount64;
                current.Buffer.Add(record, now);
                if (current.Buffer.Due(now))
                {
                    current.Progress.Advance();
                    Schedule(consumer, current, now, allowGrace: true);
                }
            }
        }
        finally
        {
            try
            {
                Commit(consumer, _partitions.Values, final: true);
            }
            finally
            {
                foreach (var state in _partitions.Values)
                {
                    _retiring.Add(state.RetireAsync());
                }

                _partitions.Clear();
                consumer.Close();
            }
        }
    }

    private void Schedule(IConsumer<TKey, TValue> consumer, PartitionState state, long now, bool allowGrace = false)
    {
        // Native pause can invalidate a full fetch queue. Give a just-finishing worker one bounded
        // opportunity to free a slot, only on the record which filled the buffer, never on a sweep.
        // 暂停拉取可能使原生客户端的整个预取队列失效。
        // 仅在收到填满缓冲区的记录时短暂等待即将完成的任务释放名额，定期检查时不等待.
        if (allowGrace && _graceMs > 0 && now >= _resumeGraceAt &&
            state.Progress.Count >= options.MaxInFlightBatchesPerPartition &&
            state.Buffer.ShouldPause(now, false))
        {
            state.Progress.WaitForHead(_graceMs, state.Stop.Token);
            if (state.Progress.Count >= options.MaxInFlightBatchesPerPartition)
            {
                // A stalled sink must not make every other saturated partition wait in turn.
                // 某个下游处理停滞时，避免让其他已满的分区逐个等待.
                _resumeGraceAt = Environment.TickCount64 + (4L * _graceMs);
            }
        }

        while (state.Progress.Count < options.MaxInFlightBatchesPerPartition && state.Buffer.Due(now))
        {
            Dispatch(consumer, state);
        }

        // Pause just the saturated partition. Buffered batches retain delivery order.
        // 只暂停已满的分区，缓冲中的批次仍按投递顺序处理.
        bool pause = state.Buffer.ShouldPause(now, state.Paused);
        if (pause != state.Paused)
        {
            if (pause)
            {
                consumer.Pause(state.Assignment);
            }
            else
            {
                consumer.Resume(state.Assignment);
            }

            state.Paused = pause;
        }
    }

    private void Dispatch(IConsumer<TKey, TValue> consumer, PartitionState state)
    {
        var saturated = _tuner != null && state.Buffer.Saturated;
        var records = state.Buffer.Take();
        var last = records[^1];
        var next = new TopicPartitionOffset(state.Assignment[0], last.Offset + 1, last.LeaderEpoch);
        var metadata = options.CommitMode == KafkaCommitMode.Transactional ? consumer.ConsumerGroupMetadata : null;
        var token = state.Stop.Token;
        state.Progress.Enqueue(next, Task.Run(() => ProcessAsync(records, next, metadata, saturated, token), token));
    }

    private async Task ProcessAsync(
        IReadOnlyList<ConsumeResult<TKey, TValue>> records,
        TopicPartitionOffset next,
        IConsumerGroupMetadata? metadata,
        bool saturated,
        CancellationToken token)
    {
        await _slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var context = new KafkaBatchContext<TKey, TValue>(records, next, metadata);
                using var activity = KafkaTelemetry.StartProcessing(records);
                var shared = options.SharedHandlerSlots;
                if (shared != null)
                {
                    await shared.WaitAsync(token).ConfigureAwait(false);
                }

                var start = Stopwatch.GetTimestamp();
                bool failed = true;
                try
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        await invoke(context, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        shared?.Release();
                    }

                    if (options.CommitMode == KafkaCommitMode.Manual && !context.CommitRequested)
                    {
                        throw new InvalidOperationException("Manual Kafka handler returned without calling RequestCommit.");
                    }

                    KafkaTelemetry.Processed.Add(records.Count);
                    failed = false;
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
                    KafkaTelemetry.Failures.Add(1, new KeyValuePair<string, object?>("operation", "process"));
                    logger.LogError("Kafka {Name} failed at {Offset} on attempt {Attempt} ({ErrorType})", name, next, attempt + 1, ex.GetType().Name);
                    if (attempt >= options.RetryCount)
                    {
                        throw;
                    }
                }
                finally
                {
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    KafkaTelemetry.Duration.Record(elapsed.TotalSeconds);
                    if (_tuner != null && !token.IsCancellationRequested)
                    {
                        _tuner.Observe(records.Count, elapsed.TotalMilliseconds, failed, saturated);
                    }
                }

                await Task.Delay(options.RetryDelay, token).ConfigureAwait(false);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    private void Commit(IConsumer<TKey, TValue> consumer, IEnumerable<PartitionState> partitions, bool final = false)
    {
        if (options.CommitMode == KafkaCommitMode.Transactional)
        {
            return;
        }

        _offsets.Clear();
        foreach (var state in partitions)
        {
            if (final)
            {
                state.Progress.AdvanceSuccessful();
            }

            if (state.Progress.Ready is { } offset)
            {
                _offsets.Add(offset);
            }
        }

        if (_offsets.Count == 0)
        {
            return;
        }

        try
        {
            consumer.Commit(_offsets);
            _commitRetry.Reset();
            KafkaTelemetry.Commits.Add(1);
            foreach (var offset in _offsets)
            {
                _partitions[(offset.Topic, offset.Partition.Value)].Progress.MarkCommitted();
            }
        }
        catch (KafkaException ex) when (_commitRetry.TryDefer(ex, Environment.TickCount64))
        {
            logger.LogWarning("Kafka {Name} offset commit failed ({Code}), retained partitions will retry", name, ex.Error.Code);
        }
    }

    private IEnumerable<PartitionState> Owned(IEnumerable<TopicPartitionOffset> partitions)
    {
        foreach (var entry in partitions)
        {
            if (_partitions.TryGetValue((entry.Topic, entry.Partition.Value), out var state))
            {
                yield return state;
            }
        }
    }

    private void Retire(IEnumerable<TopicPartitionOffset> partitions)
    {
        _tuner?.Reset();
        foreach (var entry in partitions)
        {
            if (_partitions.Remove((entry.Topic, entry.Partition.Value), out var state))
            {
                _retiring.Add(state.RetireAsync());
            }
        }
    }

    private long? NextUnprocessed(TopicPartition partition)
        => _partitions.TryGetValue((partition.Topic, partition.Partition.Value), out var state) ? state.Progress.NextUnprocessed : null;

    private sealed class PartitionState(TopicPartition partition, long firstOffset, KafkaSubscription<TKey, TValue> settings, CancellationToken token, KafkaBatchTuner? tuner)
    {
        internal TopicPartition[] Assignment { get; } = new[] { partition };

        internal KafkaBatchBuffer<TKey, TValue> Buffer { get; } = new(settings, tuner);

        internal PartitionProgress Progress { get; } = new(firstOffset);

        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);

        internal bool Paused { get; set; }

        internal async Task RetireAsync()
        {
            using (Stop)
            {
                await Stop.CancelAsync().ConfigureAwait(false);
                var pending = Progress.DrainAsync();
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch (Exception) when (pending.IsCanceled || pending.IsFaulted)
                {
                    // Observe stale handler failures without advancing the next assignment.
                    // 观察旧分配中处理任务的异常，避免这些任务影响新分配的偏移量.
                }
            }
        }
    }
}
