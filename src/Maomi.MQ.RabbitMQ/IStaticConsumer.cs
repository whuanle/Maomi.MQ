// <copyright file="IStaticConsumer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// A thread-safe singleton consumer shared by all deliveries of this type in one root service provider.<br />
/// 静态消费者在同一根容器内只创建一个实例。消息可能并发到达，框架不会为每条消息创建 DI 作用域.
/// </summary>
/// <remarks>
/// Inject <see cref="Microsoft.Extensions.DependencyInjection.IServiceScopeFactory"/> to create scopes on demand.
/// Keep message data and tracing context local to each invocation.
/// </remarks>
/// <typeparam name="TMessage">Event model.</typeparam>
public interface IStaticConsumer<TMessage> : IConsumer<TMessage>
    where TMessage : class
{
}
