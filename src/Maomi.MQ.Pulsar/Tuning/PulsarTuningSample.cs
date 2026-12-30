// <copyright file="PulsarTuningSample.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Measurements from one completed resource-feedback window of a Shared subscription.<br />
/// Shared 订阅一个完整资源反馈窗口的采样结果.
/// </summary>
/// <param name="Backlog">Cached subscription backlog or locally queued messages when unavailable.<br />缓存的订阅积压量，无法取得时使用本地队列中的消息数.</param>
/// <param name="CpuRatio">Process CPU time divided by processor count and elapsed window duration.<br />窗口内的进程 CPU 时间除以处理器数量和窗口时长所得的比例.</param>
/// <param name="MemoryRatio">GC committed bytes divided by the runtime memory budget at the most recent collection.<br />最近一次垃圾回收时，GC 已提交的内存占运行时可用内存总量的比例.</param>
/// <param name="GcPauseRatio">Fraction of time spent paused by garbage collection.<br />垃圾回收暂停时间占整个采样窗口时长的比例.</param>
/// <param name="Throughput">Successfully handled messages per second.<br />每秒成功处理的消息数.</param>
/// <param name="MeanDurationMs">Mean processing time including settlement in milliseconds.<br />平均处理耗时，单位为毫秒，包含确认或重投操作耗时.</param>
/// <param name="Reason">Controller's reason for adjusting or holding the concurrency target.<br />控制器调整或维持目标并发度的原因.</param>
public sealed record PulsarTuningSample(
    long? Backlog,
    double CpuRatio,
    double MemoryRatio,
    double GcPauseRatio,
    double Throughput,
    double MeanDurationMs,
    string Reason);
