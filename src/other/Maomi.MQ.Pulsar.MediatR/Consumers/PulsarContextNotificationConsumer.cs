// <copyright file="PulsarContextNotificationConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using MediatR;

namespace Maomi.MQ.Pulsar.MediatR;

/// <summary>
/// Wraps a native delivery in a <see cref="PulsarNotification{T}"/> through MediatR in the delivery scope.<br />
/// 在本次投递的作用域内将原生消息封装为 <see cref="PulsarNotification{T}"/> 交给 MediatR 处理.
/// </summary>
/// <typeparam name="T">Type decoded by the subscription schema.<br />订阅所用 Schema 解码后的消息类型.</typeparam>
/// <param name="publisher">MediatR publisher from the delivery scope.<br />当前投递作用域的 MediatR 通知分发器.</param>
public sealed class PulsarContextNotificationConsumer<T>(IPublisher publisher) : IPulsarConsumer<T>
{
    /// <inheritdoc/>
    public Task ConsumeAsync(PulsarConsumeContext<T> context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        return publisher.Publish(new PulsarNotification<T>(context), context.CancellationToken);
    }
}
