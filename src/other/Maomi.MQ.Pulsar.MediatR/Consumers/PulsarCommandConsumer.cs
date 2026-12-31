// <copyright file="PulsarCommandConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using MediatR;

namespace Maomi.MQ.Pulsar.MediatR;

/// <summary>
/// Dispatches the decoded command directly through MediatR in the delivery scope.<br />
/// 在本次投递的作用域内通过 MediatR 直接分发解码后的命令.
/// </summary>
/// <typeparam name="TCommand">Decoded MediatR command.<br />解码后的 MediatR 命令.</typeparam>
/// <param name="sender">MediatR sender from the delivery scope.<br />当前投递作用域的 MediatR 命令分发器.</param>
public sealed class PulsarCommandConsumer<TCommand>(ISender sender) : IPulsarConsumer<TCommand>
    where TCommand : IRequest
{
    /// <inheritdoc/>
    public Task ConsumeAsync(PulsarConsumeContext<TCommand> context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        return sender.Send(context.Message.Value(), context.CancellationToken);
    }
}
