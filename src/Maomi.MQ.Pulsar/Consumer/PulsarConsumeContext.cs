// <copyright file="PulsarConsumeContext.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;

namespace Maomi.MQ;

/// <summary>
/// A delivery with at most one acknowledgement or redelivery request.<br />
/// 单次消息投递的上下文，每次投递最多可请求一次确认或重投.
/// </summary>
/// <typeparam name="T">Type decoded by the subscription schema.<br />订阅所用 Schema 解码后的消息类型.</typeparam>
public sealed class PulsarConsumeContext<T>
{
    private readonly DotPulsar.Abstractions.IConsumer<T> _consumer;
    private readonly object _gate = new();
    private Task? _settlement;

    /// <summary>
    /// Initializes a new instance of the <see cref="PulsarConsumeContext{T}"/> class.<br />
    /// 初始化 <see cref="PulsarConsumeContext{T}"/> 类的新实例.
    /// </summary>
    /// <param name="consumer">Native consumer.<br />原生消费者.</param>
    /// <param name="message">Received message.<br />收到的消息.</param>
    /// <param name="cancellationToken">Host shutdown token.<br />宿主停止时触发的取消令牌.</param>
    internal PulsarConsumeContext(DotPulsar.Abstractions.IConsumer<T> consumer, IMessage<T> message, CancellationToken cancellationToken)
    {
        _consumer = consumer;
        Message = message;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Native message including Value(), MessageId, Properties, Key and RedeliveryCount.<br />
    /// 原生消息，可通过 Value() 读取消息值，并访问 MessageId、Properties、Key 和 RedeliveryCount 等元数据.
    /// </summary>
    public IMessage<T> Message { get; }

    /// <summary>
    /// Host shutdown token.<br />
    /// 宿主停止时触发的取消令牌.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Current subscription name.<br />
    /// 当前订阅的名称.
    /// </summary>
    public string Subscription => _consumer.SubscriptionName;

    /// <summary>
    /// Current subscription mode.<br />
    /// 当前订阅的模式.
    /// </summary>
    public SubscriptionType SubscriptionType => _consumer.SubscriptionType;

    /// <summary>
    /// Native command started by the handler, if any.<br />
    /// 处理器发起的原生确认或重投操作，未发起时为空.
    /// </summary>
    internal Task? Settlement => Volatile.Read(ref _settlement);

    /// <summary>
    /// Whether the command requested redelivery.<br />
    /// 当前操作是否请求重投.
    /// </summary>
    internal bool RedeliveryRequested { get; private set; }

    /// <summary>
    /// Immediately acknowledge only this message.<br />
    /// 立即确认当前这条消息.
    /// </summary>
    /// <returns>A task that completes when the native operation finishes.<br />原生操作结束时完成的任务.</returns>
    /// <exception cref="InvalidOperationException">An acknowledgement or redelivery has already been requested for this delivery.<br />本次投递已请求确认或重投.</exception>
    /// <exception cref="OperationCanceledException">The host requested cancellation.<br />宿主已请求取消操作.</exception>
    public Task AcknowledgeAsync() => Settle(() => _consumer.Acknowledge(Message.MessageId, CancellationToken));

    /// <summary>
    /// Confirm this and all earlier messages. Only for Exclusive or Failover after processing the whole prefix.<br />
    /// 累计确认当前及之前的所有消息，仅适用于 Exclusive 或 Failover 订阅，调用前须确保这些消息均已处理完毕.
    /// </summary>
    /// <returns>A task that completes when the native operation finishes.<br />原生操作结束时完成的任务.</returns>
    /// <exception cref="InvalidOperationException">The subscription mode does not support cumulative acknowledgement, or this delivery already has a settlement request.<br />当前订阅模式不支持累计确认，或本次投递已请求确认或重投.</exception>
    /// <exception cref="OperationCanceledException">The host requested cancellation.<br />宿主已请求取消操作.</exception>
    public Task AcknowledgeCumulativeAsync()
    {
        if (SubscriptionType is not (SubscriptionType.Exclusive or SubscriptionType.Failover))
        {
            throw new InvalidOperationException($"Cumulative acknowledgement is invalid for {SubscriptionType}.");
        }

        return Settle(() => _consumer.AcknowledgeCumulative(Message.MessageId, CancellationToken));
    }

    /// <summary>
    /// Redeliver this ID in Shared and KeyShared, or all outstanding deliveries in Exclusive and Failover.<br />
    /// 在 Shared 和 KeyShared 模式下按当前消息 ID 请求重投，在 Exclusive 和 Failover 模式下请求重投所有未确认的消息.
    /// </summary>
    /// <returns>A task that completes when the native operation finishes.<br />原生操作结束时完成的任务.</returns>
    /// <exception cref="InvalidOperationException">An acknowledgement or redelivery has already been requested for this delivery.<br />本次投递已请求确认或重投.</exception>
    /// <exception cref="OperationCanceledException">The host requested cancellation.<br />宿主已请求取消操作.</exception>
    public Task RedeliverAsync() => Settle(
        () => SubscriptionType is SubscriptionType.Shared or SubscriptionType.KeyShared
            ? _consumer.RedeliverUnacknowledgedMessages([Message.MessageId], CancellationToken)
            : _consumer.RedeliverUnacknowledgedMessages(CancellationToken),
        true);

    private static async Task InvokeAsync(Func<ValueTask> operation) => await operation();

    private Task Settle(Func<ValueTask> operation, bool redeliver = false)
    {
        lock (_gate)
        {
            CancellationToken.ThrowIfCancellationRequested();
            if (_settlement != null)
            {
                throw new InvalidOperationException("This delivery already has a pending or completed acknowledgement or redelivery request.");
            }

            RedeliveryRequested = redeliver;
            _settlement = InvokeAsync(operation);
            return _settlement;
        }
    }
}
