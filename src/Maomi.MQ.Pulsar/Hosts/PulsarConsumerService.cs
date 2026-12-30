// <copyright file="PulsarConsumerService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Threading.Channels;
using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Diagnostics;
using Maomi.MQ.Pulsar.Tuning;
using Maomi.MQ.Tuning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Pulsar.Hosts;

/// <summary>
/// Runs one native Pulsar subscription member with bounded processing concurrency.<br />
/// 运行一个原生 Pulsar 订阅成员，并限制并发处理的消息数.
/// </summary>
/// <typeparam name="T">Decoded message type.<br />解码后的消息类型.</typeparam>
/// <typeparam name="TConsumer">Registered handler.<br />已注册的消息处理器类型.</typeparam>
internal sealed class PulsarConsumerService<T, TConsumer>(
    IServiceScopeFactory scopes,
    IPulsarClient client,
    ConsumerOptions<T> options,
    bool autoAcknowledge,
    TimeSpan failureDelay,
    ILogger<PulsarConsumerService<T, TConsumer>> logger,
    int maxConcurrency = 1,
    PulsarAutoTuneOptions? tuning = null) : BackgroundService
    where TConsumer : class, IPulsarConsumer<T>
{
    /// <summary>
    /// Process a delivery in its own dependency injection scope and acknowledge it or request redelivery.<br />
    /// 在独立的依赖注入作用域中处理一条消息，并根据处理结果确认消息或请求重投.
    /// </summary>
    /// <param name="consumer">Native consumer.<br />原生消费者.</param>
    /// <param name="message">Received message.<br />收到的消息.</param>
    /// <param name="token">Host shutdown token.<br />宿主停止时触发的取消令牌.</param>
    /// <param name="controller">Optional feedback controller for Shared processing.<br />Shared 订阅可选的并发反馈控制器.</param>
    /// <param name="saturated">Whether additional processing capacity was needed.<br />是否需要更多并发处理能力.</param>
    /// <returns>A task that completes after processing and acknowledgement or redelivery.<br />消息处理及确认或重投操作结束时完成的任务.</returns>
    internal async Task ProcessAsync(
        DotPulsar.Abstractions.IConsumer<T> consumer,
        IMessage<T> message,
        CancellationToken token,
        AdaptiveHillClimber? controller = null,
        bool saturated = false)
    {
        token.ThrowIfCancellationRequested();
        message.Properties.TryGetValue("traceparent", out var traceParent);
        message.Properties.TryGetValue("tracestate", out var traceState);
        ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var parent);
        using var activity = PulsarDiagnostics.Start("process", ActivityKind.Consumer, options.Topic, parent);
        activity?.SetTag("messaging.destination.subscription.name", options.SubscriptionName);
        activity?.SetTag("messaging.message.id", message.MessageId.ToString());
        var context = new PulsarConsumeContext<T>(consumer, message, token);
        var shared = tuning?.SharedHandlerSlots;
        if (shared != null)
        {
            await shared.WaitAsync(token).ConfigureAwait(false);
        }

        var start = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var success = false;
            try
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<TConsumer>().ConsumeAsync(context);
                }
                finally
                {
                    shared?.Release();
                }

                success = true;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                PulsarDiagnostics.Error(activity, ex);
                logger.LogError(ex, "Pulsar handler failed on {Topic} / {Subscription}, message {MessageId}. Settlement started: {Settled}", options.Topic, options.SubscriptionName, message.MessageId, context.Settlement != null);
            }

            token.ThrowIfCancellationRequested();
            if (context.Settlement is { } settlement)
            {
                // Observe failures even if the handler caught the exception. Never send a conflicting second command.
                // 即使处理器已捕获异常，也要检查原生命令的执行结果，避免再次发送冲突的命令.
                await settlement;
                if (success)
                {
                    outcome = context.RedeliveryRequested ? "redelivered" : "acknowledged";
                }
            }
            else if (success && autoAcknowledge)
            {
                await context.AcknowledgeAsync();
                outcome = "acknowledged";
            }
            else
            {
                if (success)
                {
                    logger.LogWarning("Missing manual acknowledgement on {Topic} / {Subscription}. Requesting redelivery.", options.Topic, options.SubscriptionName);
                }

                await Task.Delay(failureDelay, token);
                await context.RedeliverAsync();
                outcome = success ? "redelivered" : "error";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            PulsarDiagnostics.Error(activity, ex);
            throw;
        }
        finally
        {
            if (controller != null && !token.IsCancellationRequested)
            {
                controller.Observe(1, Stopwatch.GetElapsedTime(start).TotalMilliseconds, outcome != "acknowledged", saturated);
            }

            PulsarDiagnostics.Record("process", outcome, start);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var consumer = client.CreateConsumer(options);
        logger.LogInformation("Starting Pulsar subscription {Subscription} ({Mode}) on {Topic} with {Concurrency} workers", options.SubscriptionName, options.SubscriptionType, options.Topic, tuning?.InitialConcurrency ?? maxConcurrency);
        if (tuning != null && consumer.SubscriptionType != SubscriptionType.Shared)
        {
            throw new InvalidOperationException("Adaptive concurrency requires a Shared subscription.");
        }

        if (maxConcurrency > 1 || tuning != null)
        {
            await RunParallelAsync(consumer, stoppingToken);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var message = await consumer.Receive(stoppingToken);
            await ProcessAsync(consumer, message, stoppingToken);
        }
    }

    private static int GetLane(IMessage<T> message, int count)
    {
        // Pulsar gives the explicit ordering key precedence. Missing keys always share one lane.
        // Pulsar 优先使用显式指定的排序键，未设置任何键的消息共用同一条处理队列.
        if (message.HasOrderingKey)
        {
            return (int)(Hash(message.OrderingKey) % (uint)count);
        }

        if (!message.HasKey)
        {
            return 0;
        }

        if (message.HasBase64EncodedKey)
        {
            return (int)(Hash(message.KeyBytes) % (uint)count);
        }

        // DotPulsar's KeyBytes getter expects a base64 key. Hash ordinary text as UTF-8 instead.
        // DotPulsar 的 KeyBytes 属性按 Base64 解码消息键，普通文本键应按 UTF-8 字节计算哈希值.
        var key = message.Key.AsSpan();
        var length = System.Text.Encoding.UTF8.GetByteCount(key);
        Span<byte> bytes = length <= 256 ? stackalloc byte[length] : new byte[length];
        System.Text.Encoding.UTF8.GetBytes(key, bytes);
        return (int)(Hash(bytes) % (uint)count);

        static uint Hash(ReadOnlySpan<byte> key)
        {
            // FNV-1a keeps the same bytes on one worker without retaining arbitrary user keys.
            // 用 FNV-1a 将字节相同的键分配给同一处理任务，无需保存用户提供的所有键.
            uint hash = 2166136261;
            foreach (var value in key)
            {
                hash = unchecked((hash ^ value) * 16777619);
            }

            return hash;
        }
    }

    private async Task RunParallelAsync(DotPulsar.Abstractions.IConsumer<T> consumer, CancellationToken stoppingToken)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var token = shutdown.Token;
        var keyed = consumer.SubscriptionType == SubscriptionType.KeyShared;
        var queues = new Channel<IMessage<T>>[keyed ? maxConcurrency : 1];
        for (var i = 0; i < queues.Length; i++)
        {
            queues[i] = Channel.CreateBounded<IMessage<T>>(new BoundedChannelOptions(keyed ? 1 : maxConcurrency)
            {
                SingleReader = keyed,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        using var adaptive = tuning == null ? null : new PulsarAdaptiveSlots(
            tuning,
            maxConcurrency,
            options.SubscriptionName,
            logger,
            tuning.UseResourceFeedback ? () => queues[0].Reader.Count : null);
        var tasks = new Task[maxConcurrency + (adaptive == null ? 1 : 2)];
        for (var i = 0; i < maxConcurrency; i++)
        {
            tasks[i] = ProcessQueueAsync(queues[keyed ? i : 0].Reader);
        }

        if (adaptive != null)
        {
            tasks[maxConcurrency + 1] = adaptive.EvaluateAsync(shutdown);
        }

        tasks[maxConcurrency] = ReceiveAsync();
        await Task.WhenAll(tasks);

        async Task ReceiveAsync()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var message = await consumer.Receive(token);
                    var lane = keyed ? GetLane(message, maxConcurrency) : 0;
                    await queues[lane].Writer.WriteAsync(message, token);
                }
            }
            finally
            {
                // A receive failure must stop in-flight handlers before disposing the native consumer.
                // 接收失败时，先停止正在执行的处理任务，再释放原生消费者.
                shutdown.Cancel();
                foreach (var queue in queues)
                {
                    queue.Writer.TryComplete();
                }
            }
        }

        async Task ProcessQueueAsync(ChannelReader<IMessage<T>> reader)
        {
            try
            {
                if (adaptive != null)
                {
                    while (await reader.WaitToReadAsync(token))
                    {
                        await adaptive.EnterAsync(token);
                        try
                        {
                            if (reader.TryRead(out var next))
                            {
                                var saturated = adaptive.Saturated || reader.TryPeek(out _);
                                await ProcessAsync(consumer, next, token, adaptive.Controller, saturated);
                            }
                        }
                        finally
                        {
                            adaptive.Exit();
                        }
                    }

                    return;
                }

                await foreach (var message in reader.ReadAllAsync(token))
                {
                    await ProcessAsync(consumer, message, token);
                }
            }
            finally
            {
                // A failed settlement must also unblock a receiver waiting on a full lane or the network.
                // 确认或重投失败时，还要让正在等待队列空位或网络数据的接收循环退出.
                shutdown.Cancel();
            }
        }
    }
}
