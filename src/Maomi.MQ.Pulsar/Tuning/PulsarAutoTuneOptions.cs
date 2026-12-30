// <copyright file="PulsarAutoTuneOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Feedback settings for one Shared subscription. The caller supplies the hard upper bound separately.<br />
/// 单个 Shared 订阅的反馈调节选项，并发度上限由调用方另行指定.
/// </summary>
public sealed record PulsarAutoTuneOptions
{
    /// <summary>
    /// Minimum number of active processing slots.<br />
    /// 最小并发度.
    /// </summary>
    public int MinConcurrency { get; set; } = 1;

    /// <summary>
    /// Initial number of active processing slots.<br />
    /// 初始并发度.
    /// </summary>
    public int InitialConcurrency { get; set; } = 2;

    /// <summary>
    /// Optional application-owned semaphore shared by subscriptions using the same downstream resource.<br />
    /// 供多个订阅共享的可选信号量，用于限制对同一下游资源的并发访问，其生命周期由应用管理.
    /// </summary>
    public SemaphoreSlim? SharedHandlerSlots { get; set; }

    /// <summary>
    /// Interval between feedback decisions.<br />
    /// 两次反馈评估之间的时间间隔.
    /// </summary>
    public TimeSpan SampleInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Target processing time including scope disposal and acknowledgement.<br />
    /// 单条消息的目标处理耗时，包含释放作用域和确认消息所用的时间.
    /// </summary>
    public TimeSpan TargetHandlerDuration { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Minimum completed deliveries required to evaluate throughput.<br />
    /// 评估吞吐量所需的最少消息处理样本数.
    /// </summary>
    public int MinSamples { get; set; } = 32;

    /// <summary>
    /// Optional notification after a target change. Exceptions are logged and ignored.<br />
    /// 目标并发度变化后调用的可选回调，回调异常会记入日志并被忽略.
    /// </summary>
    public Action<int>? OnChanged { get; set; }

    /// <summary>
    /// Opt in to resource and backlog measurements. Disabled by default.<br />
    /// 是否启用资源用量和消息积压采样，默认关闭.
    /// </summary>
    public bool UseResourceFeedback { get; set; }

    /// <summary>
    /// Read a cached subscription backlog once per feedback window. Missing, negative or failed reads use local queue depth.<br />
    /// 每个采样窗口读取一次缓存的订阅积压量，未提供有效数值、返回负数或读取失败时使用本地队列长度.
    /// </summary>
    public Func<long?>? BacklogProvider { get; set; }

    /// <summary>
    /// Optional notification for completed resource-feedback windows, including unchanged targets.<br />
    /// 资源反馈窗口结束时调用的可选回调，目标并发度保持不变时也会调用.
    /// </summary>
    public Action<PulsarTuningSample>? OnSample { get; set; }

    /// <summary>
    /// Validate the initial limits and timing settings before creating the native consumer.<br />
    /// 在创建原生消费者前校验并发度、样本数和时间设置.
    /// </summary>
    /// <param name="maxConcurrency">Hard worker limit.<br />并发处理任务数的上限.</param>
    internal void Validate(int maxConcurrency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MinConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(InitialConcurrency, MinConcurrency);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InitialConcurrency, maxConcurrency);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinSamples, 1);
        if (SampleInterval.TotalMilliseconds is < 100 or > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(SampleInterval));
        }

        if (TargetHandlerDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(TargetHandlerDuration));
        }
    }
}
