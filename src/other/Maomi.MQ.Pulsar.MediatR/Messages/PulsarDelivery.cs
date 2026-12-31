// <copyright file="PulsarDelivery.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;

namespace Maomi.MQ.Pulsar.MediatR;

/// <summary>
/// Read-only delivery information for a MediatR handler. The subscription owns acknowledgement and redelivery.<br />
/// 提供给 MediatR 处理器的只读投递信息，确认和重投由订阅宿主负责.
/// </summary>
/// <typeparam name="T">Type decoded by the subscription schema.<br />订阅所用 Schema 解码后的消息类型.</typeparam>
public abstract class PulsarDelivery<T>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PulsarDelivery{T}"/> class.<br />
    /// 初始化 <see cref="PulsarDelivery{T}"/> 类的新实例.
    /// </summary>
    /// <param name="context">Current delivery.<br />当前投递上下文.</param>
    internal PulsarDelivery(PulsarConsumeContext<T> context)
    {
        Message = context.Message;
        Subscription = context.Subscription;
        SubscriptionType = context.SubscriptionType;
        CancellationToken = context.CancellationToken;
    }

    /// <summary>
    /// Native message valid during handling. Call Value() to decode the payload.<br />
    /// 处理期间有效的原生消息，调用 Value() 解码消息体.
    /// </summary>
    public IMessage<T> Message { get; }

    /// <summary>
    /// Subscription name.<br />
    /// 订阅名称.
    /// </summary>
    public string Subscription { get; }

    /// <summary>
    /// Native subscription mode.<br />
    /// 原生订阅模式.
    /// </summary>
    public SubscriptionType SubscriptionType { get; }

    /// <summary>
    /// Cancellation token supplied by the subscription host.<br />
    /// 订阅宿主传入的取消令牌.
    /// </summary>
    public CancellationToken CancellationToken { get; }
}
