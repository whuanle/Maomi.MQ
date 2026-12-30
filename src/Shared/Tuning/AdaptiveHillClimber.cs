// <copyright file="AdaptiveHillClimber.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Tuning;

/// <summary>
/// Search one ordered axis per subscription. The transport owns the meaning of each step.<br />
/// 每个订阅只调节一个参数，具体每一档的含义由对应的消息队列实现决定.
/// </summary>
internal sealed class AdaptiveHillClimber
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly int _min;
    private readonly int _max;
    private readonly int _minSamples;
    private readonly double _targetMs;
    private readonly TimeSpan _interval;
    private readonly ResourceFeedback? _feedback;
    private long _started;
    private long _records;
    private long _samples;
    private long _failures;
    private long _saturated;
    private double _duration;
    private int _current;
    private int _cooldown;
    private int _previous;
    private double _baseline;
    private double _lastMean;
    private int _quietWindows;
    private int _retryWindows = 2;
    private int _step = 1;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdaptiveHillClimber"/> class.<br />
    /// 初始化 <see cref="AdaptiveHillClimber"/> 类的新实例.
    /// </summary>
    /// <param name="min">First legal setting.<br />允许的最低档位.</param>
    /// <param name="max">Last legal setting.<br />允许的最高档位.</param>
    /// <param name="initial">Starting setting.<br />初始档位.</param>
    /// <param name="sampleInterval">Minimum window duration.<br />采样窗口的最短时长.</param>
    /// <param name="targetHandlerDuration">Mean duration above which to back off.<br />处理器平均耗时超过该值时尝试降低档位.</param>
    /// <param name="minSamples">Minimum completed attempts per window.<br />每个窗口内至少要完成的处理次数.</param>
    /// <param name="clock">Optional monotonic test clock.<br />可选的单调时钟，供测试使用.</param>
    /// <param name="useResourceFeedback">Read backlog and process resource costs once per window.<br />是否在每个窗口结束时读取消息积压量和进程资源消耗.</param>
    /// <param name="readUsage">Optional test readings.<br />可选的资源采样函数，供测试使用.</param>
    /// <param name="batchAxis">Increasing the setting can amortize a per-batch cost without adding workers.<br />是否调节批大小，增大批次可以在不增加并发数的情况下分摊每批的固定开销.</param>
    internal AdaptiveHillClimber(
        int min,
        int max,
        int initial,
        TimeSpan sampleInterval,
        TimeSpan targetHandlerDuration,
        int minSamples,
        TimeProvider? clock = null,
        bool useResourceFeedback = false,
        Func<ResourceFeedback.Usage>? readUsage = null,
        bool batchAxis = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(min, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, min);
        ArgumentOutOfRangeException.ThrowIfLessThan(initial, min);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initial, max);
        ArgumentOutOfRangeException.ThrowIfLessThan(minSamples, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleInterval, TimeSpan.FromMilliseconds(100));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleInterval, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetHandlerDuration, TimeSpan.Zero);
        _clock = clock ?? TimeProvider.System;
        _feedback = useResourceFeedback ? new ResourceFeedback(readUsage, batchAxis) : null;
        _started = _clock.GetTimestamp();
        _min = min;
        _max = max;
        _current = initial;
        _interval = sampleInterval;
        _targetMs = targetHandlerDuration.TotalMilliseconds;
        _minSamples = minSamples;
    }

    /// <summary>
    /// Last selected setting.<br />
    /// 当前选定的档位.
    /// </summary>
    internal int Current => Volatile.Read(ref _current);

    /// <summary>
    /// Whether a complete observation interval is available to the owning evaluator.<br />
    /// 是否已经过一个完整的采样周期，可以进行评估.
    /// </summary>
    internal bool IsDue => _clock.GetElapsedTime(Volatile.Read(ref _started)) >= _interval;

    /// <summary>
    /// Record an attempt without calling user code under the sampling lock.<br />
    /// 记录一次处理结果，持有采样锁期间不调用用户代码.
    /// </summary>
    /// <param name="records">Message count.<br />本次处理的消息数.</param>
    /// <param name="durationMs">Processing time in milliseconds.<br />处理耗时，单位为毫秒.</param>
    /// <param name="failed">Whether to exclude these messages from successful throughput.<br />本次处理是否失败，失败的消息不计入成功吞吐量.</param>
    /// <param name="saturated">Whether available capacity was exhausted.<br />可用处理能力是否已用尽.</param>
    internal void Observe(int records, double durationMs, bool failed, bool saturated)
    {
        lock (_gate)
        {
            _samples++;
            _duration += durationMs;
            if (failed)
            {
                _failures++;
            }
            else
            {
                _records += records;
            }

            if (saturated)
            {
                _saturated++;
            }
        }
    }

    /// <summary>
    /// Discard prior samples and probes but retain the current setting.<br />
    /// 清空历史样本和试探记录，保留当前档位.
    /// </summary>
    internal void Reset()
    {
        lock (_gate)
        {
            ClearWindow(_clock.GetTimestamp());
            _feedback?.Reset();
            ForgetProbe();
            _cooldown = 0;
        }
    }

    /// <summary>
    /// Read and reset at most one complete window.<br />
    /// 读取并重置至多一个完整的采样窗口.
    /// </summary>
    /// <returns>A change to apply, or null while holding the current setting.<br />需要应用的调整，保持当前档位时返回 null.</returns>
    internal TuningDecision? Evaluate() => Evaluate(null, out _);

    /// <summary>
    /// Evaluate once on the transport owner thread, outside worker callbacks.<br />
    /// 由消息队列的主循环线程执行一次评估，避免在工作线程的回调中执行.
    /// </summary>
    /// <param name="readBacklog">Read cached measurements only, without holding the sampling lock.<br />仅在采样锁外读取已缓存的积压量.</param>
    /// <param name="sample">Optional diagnostics for a completed window.<br />已完成窗口的诊断数据，未启用资源反馈时为空.</param>
    /// <returns>A change, or null when the setting stays the same.<br />本次调整结果，档位不变时返回 null.</returns>
    internal TuningDecision? Evaluate(Func<long?>? readBacklog, out FeedbackSample? sample)
    {
        sample = null;
        if (!IsDue)
        {
            return null;
        }

        long? backlog = _feedback == null ? null : readBacklog?.Invoke();
        if (backlog < 0)
        {
            backlog = null;
        }

        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            var elapsed = _clock.GetElapsedTime(_started, now);
            if (elapsed < _interval)
            {
                return null;
            }

            var rate = _records / elapsed.TotalSeconds;
            var mean = _samples == 0 ? 0 : _duration / _samples;
            var enough = _samples >= _minSamples;
            var unhealthy = _samples > 0 && _failures >= _samples * 0.02;
            var pressure = _saturated >= _samples * 0.1;
            _feedback?.Update(elapsed, backlog, _records);
            pressure |= _feedback?.Pending == true;
            ClearWindow(now);
            var decision = Decide(rate, mean, enough, unhealthy, pressure, out var reason);
            if (_feedback != null)
            {
                sample = new FeedbackSample(backlog, _feedback.Cpu, _feedback.Memory, _feedback.Pauses, rate, mean, decision?.Reason ?? reason);
            }

            return decision;
        }
    }

    private TuningDecision? Decide(double rate, double mean, bool enough, bool unhealthy, bool pressure, out string reason)
    {
        reason = "hold";

        // Do not compare a fresh load with a rate observed before an idle period.
        // 空闲后恢复消费时，不使用空闲前的吞吐量作为比较基准.
        if (!enough || _min == _max)
        {
            // A paused partition can have an empty window while it still has a backlog.
            // 分区暂停时，即使还有积压，当前窗口也可能没有样本.
            if (_feedback != null && (!_feedback.Pending || unhealthy))
            {
                _feedback.CancelTrial();
            }

            reason = !enough ? "insufficient" : "fixed";
            ForgetProbe();
            _cooldown = 0;
            return null;
        }

        if (unhealthy || (_feedback == null && mean > _targetMs))
        {
            _feedback?.CancelTrial();
            reason = unhealthy ? "errors" : "latency";
            var lower = _previous > 0 && _previous < _current ? _previous : Math.Max(_min, _current - 1);
            ForgetProbe();
            _cooldown = 2;
            return Move(lower, rate, mean, reason);
        }

        if (_feedback?.Protect(_current, _min, rate, mean, _targetMs, pressure, out reason) is int guarded)
        {
            ForgetProbe();
            _cooldown = 0;
            return Move(guarded, rate, mean, reason);
        }

        // The previous throughput is not comparable across abrupt changes in handler cost.
        // Retain the current limit and start a fresh search under the new load.
        // 处理耗时骤变后，之前的吞吐量已不可比。保留当前档位，在新负载下重新试探.
        if (_lastMean > 0 && Math.Abs(mean - _lastMean) > 0.5 &&
            (mean > 3 * _lastMean || mean * 3 < _lastMean))
        {
            ForgetProbe();
            _cooldown = 0;
        }

        _lastMean = mean;
        _quietWindows = pressure ? 0 : Math.Min(2, _quietWindows + 1);
        if (_previous != 0)
        {
            // Larger settings must earn their cost. Prefer the smaller one on a near tie.
            // 升档需要带来足够的吞吐量收益，效果接近时优先选择较低档位.
            var growing = _current > _previous;
            if (rate < _baseline * (growing ? 1.05 : 0.97))
            {
                var fallback = _previous;
                _previous = 0;
                _step = 1;
                _cooldown = _retryWindows;
                _retryWindows = Math.Min(12, _retryWindows * 2);
                return Move(fallback, rate, mean, "rollback");
            }

            _previous = 0;
            _retryWindows = 2;
            _step = Math.Min(4, _step * 2);
        }

        if (_cooldown > 0)
        {
            reason = "cooldown";
            _cooldown--;
            return null;
        }

        // Never inject a smaller batch into a saturated pipeline just to probe the boundary.
        // 处理能力已饱和时，避免为了试探下限而缩小批次.
        if (pressure ? _current == _max : _current == _min || _quietWindows < 2)
        {
            _step = 1;
            return null;
        }

        _previous = _current;
        _baseline = rate;
        int candidate = (int)Math.Clamp((long)_current + (pressure ? _step : -1), _min, _max);
        return Move(candidate, rate, mean, pressure ? "probe-up" : "probe-down");
    }

    private TuningDecision? Move(int next, double rate, double mean, string reason)
    {
        if (next == _current)
        {
            return null;
        }

        var decision = new TuningDecision(_current, next, rate, mean, reason);
        Volatile.Write(ref _current, next);
        return decision;
    }

    private void ForgetProbe()
    {
        _previous = 0;
        _step = 1;
        _quietWindows = 0;
        _retryWindows = 2;
        _lastMean = 0;
    }

    private void ClearWindow(long now)
    {
        _started = now;
        _duration = 0;
        _samples = _records = _failures = _saturated = 0;
    }

    /// <summary>
    /// One bounded change, reported outside the sampling lock.<br />
    /// 在采样锁外报告的单次调整结果，档位受配置范围限制.
    /// </summary>
    internal sealed record TuningDecision(int Previous, int Current, double Throughput, double MeanDurationMs, string Reason);

    /// <summary>
    /// Resource feedback for one observation window.<br />
    /// 单个采样窗口的资源反馈.
    /// </summary>
    internal sealed record FeedbackSample(long? Backlog, double CpuRatio, double MemoryRatio, double GcPauseRatio, double Throughput, double MeanDurationMs, string Reason);
}
