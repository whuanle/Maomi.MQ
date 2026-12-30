// <copyright file="ResourceFeedback.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;

namespace Maomi.MQ.Tuning;

/// <summary>
/// Additional evidence for a subscription's hill climber. Sampled once per completed window.<br />
/// 为每个订阅的爬山算法提供资源和积压信息，每个完整窗口采样一次.
/// </summary>
internal sealed class ResourceFeedback
{
    private readonly Func<Usage> _read;
    private readonly bool _batchAxis;
    private bool _largeBacklog;
    private Usage _last;
    private int _memoryWindows;
    private int _cpuWindows;
    private int _pauseWindows;
    private long? _previousBacklog;
    private int _trialFrom;
    private double _trialDuration;
    private double _trialRate;
    private int _hold;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceFeedback"/> class.<br />
    /// 初始化 <see cref="ResourceFeedback"/> 类的新实例.
    /// </summary>
    /// <param name="read">Optional cumulative readings for deterministic tests.<br />可选的累计读数提供程序，便于测试复现相同的采样结果.</param>
    /// <param name="batchAxis">Allow recovery probes only on a batch-size axis.<br />是否允许尝试增大批次来恢复吞吐量，仅适用于批大小调节.</param>
    internal ResourceFeedback(Func<Usage>? read, bool batchAxis)
    {
        _read = read ?? ReadProcess;
        _batchAxis = batchAxis;
        Reset();
    }

    /// <summary>
    /// Last process CPU usage as a fraction of the runtime's processor count.<br />
    /// 最近一次采样的进程 CPU 使用率，按运行时可用的处理器数量归一化.
    /// </summary>
    internal double Cpu { get; private set; }

    /// <summary>
    /// GC committed bytes divided by the runtime memory budget.<br />
    /// GC 已提交的内存占运行时可用内存的比例.
    /// </summary>
    internal double Memory { get; private set; }

    /// <summary>
    /// Fraction of the window spent in GC pauses.<br />
    /// 采样窗口内 GC 暂停时间所占的比例.
    /// </summary>
    internal double Pauses { get; private set; }

    /// <summary>
    /// Whether the backlog grew or represents a significant share of recent completions.<br />
    /// 积压量是否增长，或相对近期成功处理的消息数已达到显著比例.
    /// </summary>
    internal bool Pending { get; private set; }

    /// <summary>
    /// Discard measurements from a previous assignment.<br />
    /// 清空上一次分配时采集的数据.
    /// </summary>
    internal void Reset()
    {
        _last = _read();
        _memoryWindows = _cpuWindows = _pauseWindows = 0;
        _previousBacklog = null;
        Pending = false;
        CancelTrial();
    }

    /// <summary>
    /// Failures invalidate comparisons with the last attempted limit.<br />
    /// 处理失败时取消试探，避免与上一次试探的档位进行比较.
    /// </summary>
    internal void CancelTrial()
    {
        _trialFrom = 0;
        _hold = 0;
    }

    /// <summary>
    /// Sample process costs and the backlog at the end of an observation window.<br />
    /// 在采样窗口结束时采集进程资源消耗和消息积压量.
    /// </summary>
    /// <param name="elapsed">Monotonic time since the previous sample.<br />根据单调时钟计算的两次采样间隔.</param>
    /// <param name="backlog">Optional backlog from the owning transport.<br />由消息队列提供的积压量，无法获取时为空.</param>
    /// <param name="records">Number of successful messages.<br />成功处理的消息数.</param>
    internal void Update(TimeSpan elapsed, long? backlog, long records)
    {
        var now = _read();
        Cpu = Math.Clamp((now.CpuSeconds - _last.CpuSeconds) / elapsed.TotalSeconds, 0, 1);
        Pauses = Math.Clamp((now.PauseSeconds - _last.PauseSeconds) / elapsed.TotalSeconds, 0, 1);
        Memory = Math.Clamp(now.MemoryRatio, 0, 1);
        _last = now;
        _cpuWindows = Cpu >= 0.90 ? Math.Min(2, _cpuWindows + 1) : 0;
        _memoryWindows = Memory >= 0.85 ? Math.Min(2, _memoryWindows + 1) : 0;
        _pauseWindows = Pauses >= 0.15 ? Math.Min(2, _pauseWindows + 1) : 0;
        Pending = backlog is > 0 && (backlog > records / 10 || backlog > _previousBacklog);
        _largeBacklog = backlog > records / 4;
        _previousBacklog = backlog;
    }

    /// <summary>
    /// Return a bounded protective setting or null to continue normal throughput exploration.<br />
    /// 根据资源压力和处理耗时限制档位，返回 null 时继续按吞吐量调节.
    /// </summary>
    /// <param name="current">Current setting.<br />当前档位.</param>
    /// <param name="min">Lowest legal setting.<br />允许的最低档位.</param>
    /// <param name="rate">Successful messages per second.<br />每秒成功处理的消息数.</param>
    /// <param name="mean">Mean handler duration.<br />处理器平均耗时.</param>
    /// <param name="target">Handler duration target.<br />处理器目标耗时.</param>
    /// <param name="pressure">Capacity or backlog pressure.<br />处理能力是否已饱和或存在积压压力.</param>
    /// <param name="reason">Diagnostic reason for an intervention.<br />触发保护措施的原因，供诊断使用.</param>
    /// <returns>Target setting, including holds.<br />保护措施选定的档位，也可能保持当前档位.</returns>
    internal int? Protect(int current, int min, double rate, double mean, double target, bool pressure, out string reason)
    {
        if (_memoryWindows > 0)
        {
            CancelTrial();
            reason = "memory";
            if (_memoryWindows == 2)
            {
                _memoryWindows = 0;
                return Math.Max(min, current - 1);
            }

            return current;
        }

        if (mean <= target)
        {
            CancelTrial();

            // Process CPU and GC pauses can include unrelated work. Hold growth without
            // repeatedly shrinking a backlog-producing consumer on the same shared signal.
            // 进程 CPU 和 GC 暂停也受其他任务影响。此时暂停升档，避免因同一信号反复降低已有积压的消费者档位.
            if (_cpuWindows >= 2 || _pauseWindows >= 2)
            {
                reason = _cpuWindows >= 2 ? "cpu" : "gc-pause";
                return current;
            }

            reason = "normal";
            return null;
        }

        // Probe one step down. A fixed downstream wait cannot be fixed by repeated cuts.
        // 先尝试降低一档。若延迟来自下游的固定等待，反复降档也无法缩短等待时间.
        if (_trialFrom > 0)
        {
            var prior = _trialFrom;
            _trialFrom = 0;
            if (current > prior)
            {
                // A larger batch is useful only if it materially improves throughput
                // without making an already slow handler significantly slower.
                // 只有吞吐量明显提升且处理耗时没有大幅增加时，才保留较大的批次.
                _hold = 6;
                bool keep = rate >= _trialRate * 1.05 && mean <= _trialDuration * 1.10;
                reason = keep ? "batch-keep" : "batch-revert";
                return keep ? current : prior;
            }

            if (mean > _trialDuration * 0.90)
            {
                _hold = 6;
                bool restore = pressure && rate < _trialRate * 0.97 && _cpuWindows < 2;
                reason = restore ? "latency-restore" : "latency-hold";
                return restore ? prior : current;
            }
        }

        if (_hold == 0 && _batchAxis && current == min && _largeBacklog &&
            _cpuWindows == 0 && _pauseWindows == 0)
        {
            // The controller excludes fixed ranges. One level above the minimum is always legal.
            // 控制器已排除上下限相等的情况，从最低档升一档不会越界.
            _trialFrom = current;
            _trialDuration = mean;
            _trialRate = rate;
            reason = "batch-recover";
            return current + 1;
        }

        if (_hold > 0 || current == min)
        {
            _hold = Math.Max(0, _hold - 1);
            reason = "latency-hold";
            return current;
        }

        _trialFrom = current;
        _trialDuration = mean;
        _trialRate = rate;
        reason = "latency-probe";
        return current - 1;
    }

    private static Usage ReadProcess()
    {
        double cpu;
        try
        {
            using var process = Process.GetCurrentProcess();
            cpu = process.TotalProcessorTime.TotalSeconds / Environment.ProcessorCount;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            cpu = 0;
        }

        var gc = GC.GetGCMemoryInfo();
        var memory = gc.TotalAvailableMemoryBytes > 0 ? (double)gc.TotalCommittedBytes / gc.TotalAvailableMemoryBytes : 0;
        return new Usage(cpu, GC.GetTotalPauseDuration().TotalSeconds, memory);
    }

    /// <summary>
    /// Cumulative normalized CPU and GC pause time, plus the latest committed memory ratio.<br />
    /// 累计的归一化 CPU 时间、GC 暂停时间以及最新的已提交内存占比.
    /// </summary>
    internal readonly record struct Usage(double CpuSeconds, double PauseSeconds, double MemoryRatio);
}
