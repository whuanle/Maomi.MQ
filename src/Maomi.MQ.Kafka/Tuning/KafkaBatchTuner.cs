// <copyright file="KafkaBatchTuner.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics.Metrics;
using Maomi.MQ.Kafka.Diagnostics;
using Maomi.MQ.Tuning;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Kafka.Tuning;

/// <summary>
/// Maps a shared controller's levels to Kafka batch ceilings. Only the poll thread changes levels.<br />
/// 将共享控制器的档位映射为 Kafka 批量上限，仅轮询线程可以切换档位.
/// </summary>
internal sealed class KafkaBatchTuner
{
    private static readonly Histogram<int> BatchSize = KafkaTelemetry.Meter.CreateHistogram<int>("maomi.mq.kafka.batch.limit.records");
    private static readonly Histogram<long> BatchBytes = KafkaTelemetry.Meter.CreateHistogram<long>("maomi.mq.kafka.batch.limit.bytes", "By");
    private readonly (int Count, long Bytes)[] _limits;
    private readonly AdaptiveHillClimber _controller;
    private readonly Action<int, long>? _changed;
    private readonly Action<KafkaTuningSample>? _onSample;
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly string _topic;

    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaBatchTuner"/> class.<br />
    /// 初始化 <see cref="KafkaBatchTuner"/> 类的新实例.
    /// </summary>
    /// <param name="settings">Tuning settings.<br />自动调节配置.</param>
    /// <param name="maxCount">Hard record ceiling.<br />每批允许的最大记录数.</param>
    /// <param name="maxBytes">Payload ceiling, zero to disable.<br />每批消息体的字节数上限，设为 0 时禁用.</param>
    /// <param name="name">Cluster name.<br />集群名称.</param>
    /// <param name="topic">Subscription topic.<br />订阅的主题.</param>
    /// <param name="logger">Subscription logger.<br />订阅使用的日志记录器.</param>
    /// <param name="clock">Optional sampling clock.<br />可选的采样时钟.</param>
    internal KafkaBatchTuner(KafkaAutoTuneOptions settings, int maxCount, long maxBytes, string name, string topic, ILogger logger, TimeProvider? clock = null)
    {
        _limits = Levels(settings, maxCount, maxBytes);
        _controller = new AdaptiveHillClimber(
            1,
            _limits.Length,
            1,
            settings.SampleInterval,
            settings.TargetHandlerDuration,
            settings.MinSamples,
            clock,
            useResourceFeedback: settings.UseResourceFeedback,
            batchAxis: true);
        _changed = settings.OnChanged;
        _onSample = settings.OnSample;
        _logger = logger;
        _name = name;
        _topic = topic;
    }

    /// <summary>
    /// Limits for the next batch, read on the poll thread.<br />
    /// 轮询线程读取的下一批记录数和字节数上限.
    /// </summary>
    internal (int Count, long Bytes) Current => _limits[_controller.Current - 1];

    /// <summary>
    /// Compute a monotone sequence without integer overflow, clamping the two limits independently.<br />
    /// 分别限制记录数和字节数的最大值，生成单调递增的档位并避免整数溢出.
    /// </summary>
    /// <param name="settings">Initial limits.<br />初始上限配置.</param>
    /// <param name="maxCount">Record ceiling.<br />每批记录数上限.</param>
    /// <param name="maxBytes">Payload ceiling.<br />每批消息体的字节数上限.</param>
    /// <returns>Ordered pairs of limits.<br />按档位排列的记录数和字节数上限组合.</returns>
    internal static (int Count, long Bytes)[] Levels(KafkaAutoTuneOptions settings, int maxCount, long maxBytes)
    {
        var count = settings.MinBatchSize;
        var bytes = maxBytes == 0 ? 0 : settings.MinBatchBytes;
        if (count < 1 || count > maxCount || (maxBytes != 0 && (bytes < 1 || bytes > maxBytes)))
        {
            throw new ArgumentException("Kafka auto-tuning minima must be positive and cannot exceed the configured batch limits.");
        }

        var levels = new List<(int, long)> { (count, bytes) };
        while (count < maxCount || bytes < maxBytes)
        {
            count = count > maxCount / 2 ? maxCount : count * 2;
            bytes = bytes > maxBytes / 2 ? maxBytes : bytes * 2;
            levels.Add((count, bytes));
        }

        return levels.ToArray();
    }

    /// <summary>
    /// Collect one completed, non-cancelled handler attempt.<br />
    /// 采集一次已结束且未取消的处理尝试.
    /// </summary>
    /// <param name="count">Number of delivered records.<br />本次投递的记录数.</param>
    /// <param name="durationMs">Handler duration.<br />处理器耗时，单位为毫秒.</param>
    /// <param name="failed">Whether the attempt failed.<br />本次处理是否失败.</param>
    /// <param name="saturated">Whether a larger batch could have accepted more data.<br />增大批量上限后是否还可接收更多数据.</param>
    internal void Observe(int count, double durationMs, bool failed, bool saturated)
        => _controller.Observe(count, durationMs, failed, saturated);

    /// <summary>
    /// Discard the current observation window after an assignment change.<br />
    /// 分区分配发生变化时丢弃当前观测窗口的数据.
    /// </summary>
    internal void Reset() => _controller.Reset();

    /// <summary>
    /// Apply an adjustment on the consumer thread without changing any user settings.<br />
    /// 在消费线程上应用调节结果，保留用户原有配置.
    /// </summary>
    /// <param name="readBacklog">Cached local progress reader, invoked only at a resource sampling boundary.<br />从本地缓存读取消费进度的委托，仅在资源采样窗口结束时调用.</param>
    internal void Evaluate(Func<long?>? readBacklog = null)
    {
        var decision = _controller.Evaluate(readBacklog, out var sample);
        if (sample != null)
        {
            Report(sample);
        }

        if (decision == null)
        {
            return;
        }

        var (count, bytes) = Current;
        BatchSize.Record(count);
        if (bytes != 0)
        {
            BatchBytes.Record(bytes);
        }

        _logger.LogInformation(
            "Kafka {Name} {Topic} batch level {Previous} to {Current}, limits {Count} records and {Bytes} bytes, {Rate} records/s, mean {DurationMs} ms ({Reason})",
            _name,
            _topic,
            decision.Previous,
            decision.Current,
            count,
            bytes,
            decision.Throughput,
            decision.MeanDurationMs,
            decision.Reason);
        try
        {
            _changed?.Invoke(count, bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Kafka {Name} {Topic} tuning notification failed ({ErrorType})", _name, _topic, ex.GetType().Name);
        }
    }

    private void Report(AdaptiveHillClimber.FeedbackSample sample)
    {
        if (sample.Backlog.HasValue)
        {
            Feedback.Backlog.Record(sample.Backlog.Value);
        }

        Feedback.Cpu.Record(sample.CpuRatio);
        Feedback.Memory.Record(sample.MemoryRatio);
        Feedback.GcPause.Record(sample.GcPauseRatio);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Kafka {Name} {Topic} backlog {Backlog}, CPU {Cpu}, memory {Memory}, GC pauses {GcPause}, {Rate} records/s, mean {DurationMs} ms ({Reason})",
                _name,
                _topic,
                sample.Backlog,
                sample.CpuRatio,
                sample.MemoryRatio,
                sample.GcPauseRatio,
                sample.Throughput,
                sample.MeanDurationMs,
                sample.Reason);
        }

        try
        {
            _onSample?.Invoke(new KafkaTuningSample(
                sample.Backlog,
                sample.CpuRatio,
                sample.MemoryRatio,
                sample.GcPauseRatio,
                sample.Throughput,
                sample.MeanDurationMs,
                sample.Reason));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Kafka {Name} {Topic} sample notification failed ({ErrorType})", _name, _topic, ex.GetType().Name);
        }
    }

    private static class Feedback
    {
        internal static readonly Histogram<long> Backlog = KafkaTelemetry.Meter.CreateHistogram<long>("maomi.mq.kafka.tuning.backlog");
        internal static readonly Histogram<double> Cpu = KafkaTelemetry.Meter.CreateHistogram<double>("maomi.mq.kafka.tuning.cpu_ratio", "1");
        internal static readonly Histogram<double> Memory = KafkaTelemetry.Meter.CreateHistogram<double>("maomi.mq.kafka.tuning.memory_ratio", "1");
        internal static readonly Histogram<double> GcPause = KafkaTelemetry.Meter.CreateHistogram<double>("maomi.mq.kafka.tuning.gc_pause_ratio", "1");
    }
}
