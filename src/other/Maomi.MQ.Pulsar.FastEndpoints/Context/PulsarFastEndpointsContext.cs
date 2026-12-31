// <copyright file="PulsarFastEndpointsContext.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.Pulsar.FastEndpoints;

/// <summary>
/// Read-only delivery metadata available from handler construction until dispatch finishes.<br />
/// 当前消息的只读投递信息，从构造处理器开始到本次分发结束均可访问.
/// </summary>
/// <typeparam name="T">Message decoded by the Pulsar schema.<br />由 Pulsar Schema 解码的消息类型.</typeparam>
public sealed class PulsarFastEndpointsContext<T>
{
    private PulsarConsumeContext<T>? _current;

    /// <summary>
    /// Native Pulsar message, including the message ID, key, properties and redelivery count.<br />
    /// 原生 Pulsar 消息，包含消息 ID、键、属性和重投次数.
    /// </summary>
    public IMessage<T> Message => Current.Message;

    /// <summary>
    /// Subscription receiving the message.<br />
    /// 接收此消息的订阅名称.
    /// </summary>
    public string Subscription => Current.Subscription;

    /// <summary>
    /// Native subscription mode.<br />
    /// 原生订阅模式.
    /// </summary>
    public SubscriptionType SubscriptionType => Current.SubscriptionType;

    /// <summary>
    /// Cancellation token supplied to the handler by the hosted consumer.<br />
    /// 托管消费者传给处理器的取消令牌.
    /// </summary>
    public CancellationToken CancellationToken => Current.CancellationToken;

    private PulsarConsumeContext<T> Current => Volatile.Read(ref _current)
        ?? throw new InvalidOperationException("No Pulsar delivery is active in this scope.");

    /// <summary>
    /// Bind the delivery before resolving scoped handlers and release it on every exit path.<br />
    /// 在解析作用域处理器前绑定本次投递，并在调用结束时清除绑定.
    /// </summary>
    /// <typeparam name="THandler">FastEndpoints handler interface.<br />FastEndpoints 处理器接口.</typeparam>
    /// <param name="delivery">Current delivery.<br />当前投递.</param>
    /// <param name="services">Existing delivery scope.<br />已有的投递作用域.</param>
    /// <param name="allowMultiple">Whether several handlers may process one message.<br />是否允许多个处理器接收同一条消息.</param>
    /// <param name="invoke">Typed handler invocation.<br />调用指定类型处理器的委托.</param>
    /// <returns>Completion of all required handlers.<br />所有必要处理器结束时完成的任务.</returns>
    internal async Task DispatchAsync<THandler>(
        PulsarConsumeContext<T> delivery,
        IServiceProvider services,
        bool allowMultiple,
        Func<THandler, T, CancellationToken, Task> invoke)
        where THandler : class
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var token = delivery.CancellationToken;
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _current, delivery, null) != null)
        {
            throw new InvalidOperationException("A scoped Pulsar context cannot process overlapping deliveries.");
        }

        try
        {
            var value = delivery.Message.Value();
            ArgumentNullException.ThrowIfNull(value);
            var registered = services.GetServices<THandler>();
            var handlers = registered as THandler[] ?? registered.ToArray();
            if (handlers.Length == 0 || (!allowMultiple && handlers.Length != 1))
            {
                throw new InvalidOperationException($"Expected {(allowMultiple ? "at least one" : "exactly one")} {typeof(THandler)} registration, found {handlers.Length}.");
            }

            // Handlers may share a scoped DbContext. Do not overlap their work.
            // 处理器可能共用作用域内的 DbContext，因此同一条消息的处理器依次执行.
            foreach (var handler in handlers)
            {
                token.ThrowIfCancellationRequested();
                await invoke(handler, value, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
        }
        finally
        {
            Volatile.Write(ref _current, null);
        }
    }
}
