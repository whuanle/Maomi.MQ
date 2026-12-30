// <copyright file="KafkaPublisher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;
using Maomi.MQ.Kafka.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Kafka.Producer;

/// <summary>
/// DI-owned producer with bounded asynchronous delivery windows.<br />
/// 由依赖注入容器管理的生产者，限制同时等待异步交付的消息数量.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
internal sealed class KafkaPublisher<TKey, TValue>(IProducer<TKey, TValue> native, ILogger<KafkaPublisher<TKey, TValue>> logger)
    : IKafkaProducer<TKey, TValue>, IDisposable
{
    /// <inheritdoc/>
    public IProducer<TKey, TValue> Native { get; } = native;

    /// <inheritdoc/>
    public Task<DeliveryResult<TKey, TValue>> ProduceAsync(string topic, Message<TKey, TValue> message, CancellationToken cancellationToken = default)
        => ProduceAsync(new TopicPartition(topic, Partition.Any), message, cancellationToken);

    /// <inheritdoc/>
    public async Task<DeliveryResult<TKey, TValue>> ProduceAsync(TopicPartition partition, Message<TKey, TValue> message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = KafkaTelemetry.Source.StartActivity("kafka send", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", partition.Topic);
        try
        {
            var report = await Native.ProduceAsync(partition, KafkaTelemetry.Inject(message, Activity.Current), cancellationToken).ConfigureAwait(false);
            KafkaTelemetry.Sent.Add(1);
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            KafkaTelemetry.Failures.Add(1, new KeyValuePair<string, object?>("operation", "send"));
            logger.LogError("Kafka delivery to {Topic} failed ({ErrorType})", partition.Topic, ex.GetType().Name);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<DeliveryResult<TKey, TValue>[]> ProduceBatchAsync(string topic, IReadOnlyList<Message<TKey, TValue>> messages, int maxInFlight = 1024, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInFlight);
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.Count == 0)
        {
            return Array.Empty<DeliveryResult<TKey, TValue>>();
        }

        var reports = new DeliveryResult<TKey, TValue>[messages.Count];
        var partition = new TopicPartition(topic, Partition.Any);
        var pool = ArrayPool<Task<DeliveryResult<TKey, TValue>>>.Shared;
        var pending = pool.Rent(Math.Min(maxInFlight, reports.Length));
        try
        {
            for (var start = 0; start < reports.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(maxInFlight, reports.Length - start);
                var trace = KafkaTelemetry.Source.HasListeners() || Activity.Current != null;
                Exception? failure = null;
                int submitted = 0, delivered = 0, failed = 0;
                try
                {
                    // Preserve async serializers. Skip per-record wrapper tasks when no span needs propagation.
                    // 保留异步序列化支持，无需传播追踪上下文时省去每条记录的包装任务.
                    for (; submitted < length; submitted++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var message = messages[start + submitted];
                        pending[submitted] = trace
                            ? ProduceAsync(partition, message, cancellationToken)
                            : Native.ProduceAsync(partition, message, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                    if (ex is not OperationCanceledException)
                    {
                        failed++;
                    }
                }

                // All sends in the window are in flight. Observe every report, even after a partial failure.
                // 当前窗口内的消息均已提交发送，即使部分消息失败也要检查全部交付报告.
                for (int i = 0; i < submitted; i++)
                {
                    try
                    {
                        reports[start + i] = await pending[i].ConfigureAwait(false);
                        delivered++;
                    }
                    catch (Exception ex)
                    {
                        if (ex is not OperationCanceledException)
                        {
                            failed++;
                        }

                        if (failure is null or OperationCanceledException)
                        {
                            failure = ex;
                        }
                    }
                }

                if (!trace && delivered > 0)
                {
                    KafkaTelemetry.Sent.Add(delivered);
                }

                if (failure != null)
                {
                    if (!trace && failed != 0)
                    {
                        KafkaTelemetry.Failures.Add(failed, new KeyValuePair<string, object?>("operation", "send"));
                        logger.LogError("Kafka batch delivery to {Topic} failed ({ErrorType})", topic, failure.GetType().Name);
                    }

                    ExceptionDispatchInfo.Capture(failure).Throw();
                }

                start += length;
            }
        }
        finally
        {
            pool.Return(pending, clearArray: true);
        }

        return reports;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            var count = Native.Flush(TimeSpan.FromSeconds(5));
            if (count > 0)
            {
                logger.LogWarning("Kafka shutdown with {Count} delivery reports pending", count);
            }
        }
        finally
        {
            Native.Dispose();
        }
    }
}
