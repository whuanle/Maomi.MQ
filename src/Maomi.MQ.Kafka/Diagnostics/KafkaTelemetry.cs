// <copyright file="KafkaTelemetry.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Confluent.Kafka;
using Maomi.MQ.Diagnostics;

namespace Maomi.MQ.Kafka.Diagnostics;

/// <summary>
/// Instruments Kafka without a dependency on an exporter.<br />
/// 采集 Kafka 追踪和指标数据，无需依赖特定的导出器.
/// </summary>
internal static class KafkaTelemetry
{
    /// <summary>
    /// Produces send and processing spans.<br />
    /// 为发送和处理操作创建追踪 Span.
    /// </summary>
    internal static readonly ActivitySource Source = new(MqTelemetryNames.Kafka);

    /// <summary>
    /// Publishes measurements independently of the tracing sampler.<br />
    /// 独立于链路追踪的采样策略发布指标.
    /// </summary>
    internal static readonly Meter Meter = new(MqTelemetryNames.Kafka);

    /// <summary>
    /// Records accepted by the producer.<br />
    /// 生产者已收到成功交付报告的记录数.
    /// </summary>
    internal static readonly Counter<long> Sent = Meter.CreateCounter<long>("maomi.mq.kafka.sent");

    /// <summary>
    /// Records completed successfully by handlers.<br />
    /// 处理器成功处理的记录数.
    /// </summary>
    internal static readonly Counter<long> Processed = Meter.CreateCounter<long>("maomi.mq.kafka.processed");

    /// <summary>
    /// Failed sends and processing attempts.<br />
    /// 发送或处理失败的次数.
    /// </summary>
    internal static readonly Counter<long> Failures = Meter.CreateCounter<long>("maomi.mq.kafka.failures");

    /// <summary>
    /// Successful grouped offset commits.<br />
    /// 成功批量提交偏移量的次数.
    /// </summary>
    internal static readonly Counter<long> Commits = Meter.CreateCounter<long>("maomi.mq.kafka.commits");

    /// <summary>
    /// Partition assignment callbacks.<br />
    /// 分区分配回调的执行次数.
    /// </summary>
    internal static readonly Counter<long> Rebalances = Meter.CreateCounter<long>("maomi.mq.kafka.rebalances");

    /// <summary>
    /// Time per processing attempt in seconds.<br />
    /// 每次处理尝试的耗时，单位为秒.
    /// </summary>
    internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("maomi.mq.kafka.process.duration", "s");

    /// <summary>
    /// Propagate the current W3C context without mutating caller headers.<br />
    /// 传播当前 W3C 追踪上下文，保留调用方原有的消息头.
    /// </summary>
    /// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
    /// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
    /// <param name="message">Outgoing record.<br />待发送的记录.</param>
    /// <param name="activity">Current tracing activity.<br />当前追踪活动.</param>
    /// <returns>The original or a shallow copy with trace headers.<br />原始消息或附带追踪头的消息浅拷贝.</returns>
    internal static Message<TKey, TValue> Inject<TKey, TValue>(Message<TKey, TValue> message, Activity? activity)
    {
        if (activity?.IdFormat != ActivityIdFormat.W3C || activity.Id == null)
        {
            return message;
        }

        var headers = new Headers();
        if (message.Headers != null)
        {
            foreach (var header in message.Headers)
            {
                if (header.Key is not ("traceparent" or "tracestate"))
                {
                    headers.Add(header);
                }
            }
        }

        headers.Add("traceparent", Encoding.ASCII.GetBytes(activity.Id));
        if (activity.TraceStateString is { } state)
        {
            headers.Add("tracestate", Encoding.ASCII.GetBytes(state));
        }

        return new Message<TKey, TValue>
        {
            Key = message.Key,
            Value = message.Value,
            Timestamp = message.Timestamp,
            Headers = headers,
        };
    }

    /// <summary>
    /// Parent single records and link multi-record batches.<br />
    /// 单条记录继承上游追踪上下文，批量处理时链接各条记录的追踪上下文.
    /// </summary>
    /// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
    /// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
    /// <param name="records">Ordered records for one partition.<br />同一分区内按投递顺序排列的记录.</param>
    /// <returns>The sampled activity, if any.<br />采样后创建的追踪活动，未采样时为空.</returns>
    internal static Activity? StartProcessing<TKey, TValue>(IReadOnlyList<ConsumeResult<TKey, TValue>> records)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        ActivityContext parent = default;
        List<ActivityLink>? links = null;
        foreach (var record in records)
        {
            var headers = record.Message.Headers;
            if (headers != null && headers.TryGetLastBytes("traceparent", out var trace) && trace != null)
            {
                var state = headers.TryGetLastBytes("tracestate", out var bytes) && bytes != null ? Encoding.ASCII.GetString(bytes) : null;
                if (ActivityContext.TryParse(Encoding.ASCII.GetString(trace), state, true, out var context))
                {
                    if (records.Count == 1)
                    {
                        parent = context;
                    }
                    else
                    {
                        (links ??= new()).Add(new ActivityLink(context));
                    }
                }
            }
        }

        var activity = Source.StartActivity("kafka process", ActivityKind.Consumer, parent, links: links);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", records[0].Topic);
        activity?.SetTag("messaging.batch.message_count", records.Count);
        return activity;
    }
}
