// <copyright file="PulsarDiagnostics.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Maomi.MQ.Diagnostics;
using Maomi.MQ.Tuning;

namespace Maomi.MQ.Pulsar.Diagnostics;

/// <summary>
/// Emit trace spans and metrics without a dependency on OpenTelemetry.<br />
/// 生成追踪跨度和指标，无需引用 OpenTelemetry.
/// </summary>
internal static class PulsarDiagnostics
{
    /// <summary>
    /// Shared meter for Pulsar operations and optional extensions.<br />
    /// Pulsar 操作及其可选扩展共用的指标计量器.
    /// </summary>
    internal static readonly Meter Meter = new(MqTelemetryNames.Pulsar);

    private static readonly ActivitySource Source = new(MqTelemetryNames.Pulsar);
    private static readonly Counter<long> Messages = Meter.CreateCounter<long>("maomi.mq.pulsar.messages", "{message}");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("maomi.mq.pulsar.duration", "s");
    private static readonly Histogram<int> Concurrency = Meter.CreateHistogram<int>("maomi.mq.pulsar.consumer.concurrency", "{worker}");
    private static readonly Histogram<long> Backlog = Meter.CreateHistogram<long>("maomi.mq.pulsar.consumer.backlog", "{message}");
    private static readonly Histogram<double> ResourceRatio = Meter.CreateHistogram<double>("maomi.mq.pulsar.consumer.resource.ratio", "1");

    /// <summary>
    /// Record resource measurements once per completed adaptive window.<br />
    /// 每个自调并发采样窗口结束时记录一次资源指标.
    /// </summary>
    /// <param name="sample">Measurements from the current feedback window.<br />当前反馈窗口的采样结果.</param>
    /// <param name="local">Whether a local queue depth was substituted for subscription backlog.<br />是否使用本地队列长度代替订阅积压量.</param>
    internal static void RecordSample(AdaptiveHillClimber.FeedbackSample sample, bool local)
    {
        if (Backlog.Enabled && sample.Backlog is { } backlog)
        {
            Backlog.Record(backlog, new KeyValuePair<string, object?>("maomi.mq.backlog.source", local ? "local" : "subscription"));
        }

        if (ResourceRatio.Enabled)
        {
            const string tag = "maomi.mq.resource";
            ResourceRatio.Record(sample.CpuRatio, new KeyValuePair<string, object?>(tag, "cpu"));
            ResourceRatio.Record(sample.MemoryRatio, new KeyValuePair<string, object?>(tag, "memory"));
            ResourceRatio.Record(sample.GcPauseRatio, new KeyValuePair<string, object?>(tag, "gc_pause"));
        }
    }

    /// <summary>
    /// Record the active Shared subscription concurrency target.<br />
    /// 记录 Shared 订阅当前的目标并发度.
    /// </summary>
    /// <param name="target">Target processing slots.<br />目标并发度.</param>
    internal static void RecordConcurrency(int target) => Concurrency.Record(target);

    /// <summary>
    /// Start a span using the propagated or local context.<br />
    /// 使用传入的追踪上下文或本地上下文启动一个追踪跨度.
    /// </summary>
    /// <param name="operation">Operation name.<br />操作名称.</param>
    /// <param name="kind">Producer or consumer.<br />跨度类型，表示生产者或消费者.</param>
    /// <param name="topic">Destination topic.<br />目标主题.</param>
    /// <param name="parent">Upstream span context.<br />上游追踪上下文.</param>
    /// <returns>The span when enabled.<br />启用追踪时创建的跨度.</returns>
    internal static Activity? Start(string operation, ActivityKind kind, string topic, ActivityContext parent)
    {
        var activity = Source.StartActivity(operation, kind, parent);
        activity?.SetTag("messaging.system", "pulsar");
        activity?.SetTag("messaging.operation.name", operation);
        activity?.SetTag("messaging.destination.name", topic);
        return activity;
    }

    /// <summary>
    /// Record the failure without including the payload or exception details.<br />
    /// 记录操作失败，省略消息正文和异常详情.
    /// </summary>
    /// <param name="activity">Current span.<br />当前追踪跨度.</param>
    /// <param name="exception">Observed failure.<br />本次操作捕获的异常.</param>
    internal static void Error(Activity? activity, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag("error.type", exception.GetType().FullName);
    }

    /// <summary>
    /// Measure a completed operation independently of tracing.<br />
    /// 记录已完成操作的指标，即使未启用链路追踪也会采集.
    /// </summary>
    /// <param name="operation">Operation name.<br />操作名称.</param>
    /// <param name="outcome">Bounded outcome category.<br />取值范围固定的操作结果类别.</param>
    /// <param name="start">Initial stopwatch timestamp.<br />操作开始时的计时器时间戳.</param>
    internal static void Record(string operation, string outcome, long start)
    {
        TagList tags = new()
        {
            { "messaging.operation.name", operation },
            { "maomi.mq.outcome", outcome },
        };
        Messages.Add(1, tags);
        Duration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tags);
    }
}
