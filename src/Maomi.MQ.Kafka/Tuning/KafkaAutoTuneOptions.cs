// <copyright file="KafkaAutoTuneOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Opt-in tuning of the per-partition record and payload limits of a Kafka batch subscription.<br />
/// 可选的 Kafka 批量订阅调节配置，用于调整各分区每批记录数和消息体字节数的上限.
/// </summary>
public sealed class KafkaAutoTuneOptions
{
    /// <summary>
    /// Initial and minimum record limit. The configured BatchSize is the maximum.<br />
    /// 每批记录数上限的初始值和最小值，最大值由 BatchSize 指定.
    /// </summary>
    public int MinBatchSize { get; set; } = 64;

    /// <summary>
    /// Initial byte limit, ignored when MaxBatchBytes is zero.<br />
    /// 每批消息体字节上限的初始值，MaxBatchBytes 为 0 时忽略此设置.
    /// </summary>
    public long MinBatchBytes { get; set; } = 131072;

    /// <summary>
    /// Minimum time between tuning decisions.<br />
    /// 两次调节决策之间的最短时间.
    /// </summary>
    public TimeSpan SampleInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Desired maximum mean handler time, excluding time waiting for a slot.<br />
    /// 处理器平均耗时的目标上限，不含等待并发名额的时间.
    /// </summary>
    public TimeSpan TargetHandlerDuration { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Minimum number of completed attempts required for a decision.<br />
    /// 作出调节决策所需的最少已完成处理次数.
    /// </summary>
    public int MinSamples { get; set; } = 32;

    /// <summary>
    /// Use resource pressure and cached member backlog when evaluating a sampling window.<br />
    /// 评估采样窗口时考虑资源压力和根据本地缓存估算的当前成员积压量.
    /// </summary>
    public bool UseResourceFeedback { get; set; }

    /// <summary>
    /// Short polling-thread notification for each resource feedback sample, including unchanged limits.<br />
    /// 每次资源采样后在轮询线程执行的简短回调，即使批量上限未变也会触发.
    /// </summary>
    public Action<KafkaTuningSample>? OnSample { get; set; }

    /// <summary>
    /// Short notification on the polling thread after a limit changes. Receives records and bytes.<br />
    /// 批量上限变化后在轮询线程执行的简短回调，参数依次为记录数上限和字节数上限.
    /// </summary>
    public Action<int, long>? OnChanged { get; set; }
}
