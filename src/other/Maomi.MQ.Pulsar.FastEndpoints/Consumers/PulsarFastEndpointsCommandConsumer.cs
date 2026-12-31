// <copyright file="PulsarFastEndpointsCommandConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using FastEndpoints;

namespace Maomi.MQ.Pulsar.FastEndpoints;

/// <summary>
/// Invoke exactly one scoped FastEndpoints command handler. The Pulsar host owns settlement.<br />
/// 调用当前作用域中唯一的 FastEndpoints 命令处理器，由 Pulsar 宿主负责确认或重投.
/// </summary>
/// <typeparam name="TCommand">Command decoded from Pulsar.<br />从 Pulsar 解码的命令.</typeparam>
/// <param name="services">Existing delivery scope.<br />当前投递作用域.</param>
/// <param name="current">Scoped native metadata.<br />作用域内的原生消息信息.</param>
public sealed class PulsarFastEndpointsCommandConsumer<TCommand>(
    IServiceProvider services,
    PulsarFastEndpointsContext<TCommand> current) : IPulsarConsumer<TCommand>
    where TCommand : ICommand
{
    /// <inheritdoc/>
    public Task ConsumeAsync(PulsarConsumeContext<TCommand> context) =>
        current.DispatchAsync<ICommandHandler<TCommand>>(
            context,
            services,
            false,
            static (handler, command, token) => handler.ExecuteAsync(command, token));
}
