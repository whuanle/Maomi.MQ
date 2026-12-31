// <copyright file="PulsarFastEndpointsEventConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using FastEndpoints;

namespace Maomi.MQ.Pulsar.FastEndpoints;

/// <summary>
/// Await one or more event handlers in registration order. The first failure propagates to Pulsar.<br />
/// 按注册顺序等待一个或多个事件处理器完成，首个异常会直接传回 Pulsar 消费服务.
/// </summary>
/// <typeparam name="TEvent">Event decoded from Pulsar.<br />从 Pulsar 解码的事件.</typeparam>
/// <param name="services">Existing delivery scope.<br />当前投递作用域.</param>
/// <param name="current">Scoped native metadata.<br />作用域内的原生消息信息.</param>
public sealed class PulsarFastEndpointsEventConsumer<TEvent>(
    IServiceProvider services,
    PulsarFastEndpointsContext<TEvent> current) : IPulsarConsumer<TEvent>
    where TEvent : IEvent
{
    /// <inheritdoc/>
    public Task ConsumeAsync(PulsarConsumeContext<TEvent> context) =>
        current.DispatchAsync<IEventHandler<TEvent>>(
            context,
            services,
            true,
            static (handler, notification, token) => handler.HandleAsync(notification, token));
}
