// <copyright file="PulsarAdaptiveSlots.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Pulsar.Diagnostics;
using Maomi.MQ.Tuning;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Pulsar.Tuning;

/// <summary>
/// Limits Shared processing without holding messages while waiting for a processing slot.<br />
/// 限制 Shared 订阅的处理并发度，取得并发名额后再从队列取出消息.
/// </summary>
internal sealed class PulsarAdaptiveSlots(
    PulsarAutoTuneOptions tuning,
    int maximum,
    string subscription,
    ILogger logger,
    Func<int>? localQueueDepth = null) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(tuning.InitialConcurrency, maximum);
    private readonly object _gate = new();
    private int _retiring;
    private bool _usingLocalBacklog;

    /// <summary>
    /// Feedback state private to this hosted consumer.<br />
    /// 当前托管消费者独享的反馈控制器.
    /// </summary>
    internal AdaptiveHillClimber Controller { get; } = new(
        tuning.MinConcurrency,
        maximum,
        tuning.InitialConcurrency,
        tuning.SampleInterval,
        tuning.TargetHandlerDuration,
        tuning.MinSamples,
        useResourceFeedback: tuning.UseResourceFeedback);

    /// <summary>
    /// Whether all currently available slots are occupied.<br />
    /// 当前可用的并发名额是否已全部占用.
    /// </summary>
    internal bool Saturated => _slots.CurrentCount == 0;

    /// <inheritdoc/>
    public void Dispose() => _slots.Dispose();

    /// <summary>
    /// Wait asynchronously for processing capacity before dequeuing.<br />
    /// 在消息出队前异步等待可用的并发名额.
    /// </summary>
    /// <param name="token">Member shutdown token.<br />订阅成员停止时触发的取消令牌.</param>
    /// <returns>A task that completes when a slot becomes available.<br />取得并发名额时完成的任务.</returns>
    internal Task EnterAsync(CancellationToken token) => _slots.WaitAsync(token);

    /// <summary>
    /// Release one slot or retire it after a downshift.<br />
    /// 释放一个并发名额，若已下调并发度则按需收回该名额.
    /// </summary>
    internal void Exit()
    {
        lock (_gate)
        {
            if (_retiring > 0)
            {
                _retiring--;
            }
            else
            {
                _slots.Release();
            }
        }
    }

    /// <summary>
    /// Evaluate measurements periodically until the member shuts down.<br />
    /// 定期评估采样结果，直至当前订阅成员停止.
    /// </summary>
    /// <param name="shutdown">Cancellation source shared with the receiver and all workers.<br />接收循环与所有处理任务共用的取消令牌源.</param>
    /// <returns>A task that completes when the evaluation loop ends.<br />评估循环结束时完成的任务.</returns>
    internal async Task EvaluateAsync(CancellationTokenSource shutdown)
    {
        try
        {
            // Timer jitter can put a tick just before the sample boundary. The controller owns elapsed time.
            // 定时器可能在采样窗口结束前提前触发，是否到期由控制器按实际经过的时间判断.
            using var timer = new PeriodicTimer(tuning.SampleInterval / 4);
            Func<long?>? readBacklog = tuning.UseResourceFeedback ? ReadBacklog : null;
            PulsarDiagnostics.RecordConcurrency(Controller.Current);
            while (await timer.WaitForNextTickAsync(shutdown.Token))
            {
                AdaptiveHillClimber.FeedbackSample? sample = null;
                var decision = readBacklog == null ? Controller.Evaluate() : Controller.Evaluate(readBacklog, out sample);
                if (decision != null)
                {
                    Resize(decision.Current - decision.Previous);
                    PulsarDiagnostics.RecordConcurrency(decision.Current);
                    logger.LogInformation(
                        "Pulsar Shared subscription {Subscription} concurrency {Previous} -> {Current}, {Reason}, {Throughput} messages/s, {MeanDurationMs} ms",
                        subscription,
                        decision.Previous,
                        decision.Current,
                        decision.Reason,
                        decision.Throughput,
                        decision.MeanDurationMs);
                    try
                    {
                        tuning.OnChanged?.Invoke(decision.Current);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Pulsar concurrency callback failed on {Subscription}", subscription);
                    }
                }

                if (sample != null)
                {
                    PublishSample(sample);
                }
            }
        }
        finally
        {
            shutdown.Cancel();
        }
    }

    /// <summary>
    /// Apply one adjustment from the controller.<br />
    /// 应用控制器给出的一次并发度调整.
    /// </summary>
    /// <param name="change">New target minus previous target.<br />新的目标并发度与原目标并发度之差.</param>
    internal void Resize(int change)
    {
        lock (_gate)
        {
            if (change < 0)
            {
                // Retire free slots immediately. Busy ones are retired on release without cancelling a handler.
                // 立即收回空闲名额，已占用的名额在释放时收回，让当前处理任务继续执行.
                _retiring -= change;
                while (_retiring > 0 && _slots.Wait(0))
                {
                    _retiring--;
                }

                return;
            }

            int keep = Math.Min(change, _retiring);
            _retiring -= keep;
            if (change > keep)
            {
                _slots.Release(change - keep);
            }
        }
    }

    private long? ReadBacklog()
    {
        try
        {
            var cached = tuning.BacklogProvider?.Invoke();
            if (cached is >= 0)
            {
                _usingLocalBacklog = false;
                return cached;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pulsar backlog callback failed on {Subscription}, using local queue depth", subscription);
        }

        _usingLocalBacklog = true;
        return localQueueDepth?.Invoke();
    }

    private void PublishSample(AdaptiveHillClimber.FeedbackSample sample)
    {
        PulsarDiagnostics.RecordSample(sample, _usingLocalBacklog);
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Pulsar Shared {Subscription} feedback {Reason}, {Source} backlog {Backlog}, CPU {CpuRatio}, memory {MemoryRatio}, GC pauses {GcPauseRatio}",
                subscription,
                sample.Reason,
                _usingLocalBacklog ? "local" : "subscription",
                sample.Backlog,
                sample.CpuRatio,
                sample.MemoryRatio,
                sample.GcPauseRatio);
        }

        try
        {
            tuning.OnSample?.Invoke(new PulsarTuningSample(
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
            logger.LogWarning(ex, "Pulsar tuning sample callback failed on {Subscription}", subscription);
        }
    }
}
