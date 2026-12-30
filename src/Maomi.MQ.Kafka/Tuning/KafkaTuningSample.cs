// <copyright file="KafkaTuningSample.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// One resource feedback window for a Kafka consumer group member.<br />
/// Kafka 消费组成员在一个采样窗口内的资源反馈.
/// </summary>
/// <param name="Backlog">Approximate offset distance to cached high watermarks, or null when unknown.<br />下一个待处理偏移量与缓存高水位之间的估计差值，无法估算时为 null.</param>
/// <param name="CpuRatio">Measured CPU utilization ratio.<br />进程 CPU 使用率.</param>
/// <param name="MemoryRatio">Measured memory utilization ratio.<br />GC 已提交内存占可用内存预算的比例.</param>
/// <param name="GcPauseRatio">Time spent in garbage collection pauses as a fraction of the interval.<br />垃圾回收暂停时间占采样窗口时长的比例.</param>
/// <param name="Throughput">Successfully processed records per second.<br />每秒成功处理的记录数.</param>
/// <param name="MeanDurationMs">Mean handler duration in milliseconds.<br />处理器的平均耗时，单位为毫秒.</param>
/// <param name="Reason">Reason for the tuning decision.<br />作出当前调节决策的原因.</param>
public sealed record KafkaTuningSample(
    long? Backlog,
    double CpuRatio,
    double MemoryRatio,
    double GcPauseRatio,
    double Throughput,
    double MeanDurationMs,
    string Reason);
