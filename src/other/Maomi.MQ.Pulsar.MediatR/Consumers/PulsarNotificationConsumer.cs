// <copyright file="PulsarNotificationConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using MediatR;

namespace Maomi.MQ.Pulsar.MediatR;

/// <summary>
/// Dispatches the decoded notification directly through MediatR in the delivery scope.<br />
/// 在本次投递的作用域内通过 MediatR 直接分发解码后的通知.
/// </summary>
/// <typeparam name="TNotification">Decoded MediatR notification.<br />解码后的 MediatR 通知.</typeparam>
/// <param name="publisher">MediatR publisher from the delivery scope.<br />当前投递作用域的 MediatR 通知分发器.</param>
public sealed class PulsarNotificationConsumer<TNotification>(IPublisher publisher) : IPulsarConsumer<TNotification>
    where TNotification : INotification
{
    /// <inheritdoc/>
    public Task ConsumeAsync(PulsarConsumeContext<TNotification> context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        return publisher.Publish(context.Message.Value(), context.CancellationToken);
    }
}
