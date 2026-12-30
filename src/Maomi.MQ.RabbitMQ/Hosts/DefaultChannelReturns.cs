// <copyright file="DefaultChannelReturns.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Runtime.CompilerServices;

namespace Maomi.MQ.Hosts;

/// <summary>
/// Share one return handler per default channel. A running host takes precedence
/// over the fallback used by standalone dynamic consumers.
/// </summary>
internal sealed class DefaultChannelReturns
{
    private static readonly ConditionalWeakTable<IChannel, DefaultChannelReturns> Channels = new();
    private readonly LinkedList<AsyncEventHandler<BasicReturnEventArgs>> _handlers = new();

    /// <summary>
    /// Keeps the callback available until the caller disposes its registration.
    /// </summary>
    /// <param name="channel">Shared channel to observe.</param>
    /// <param name="handler">Callback for an unroutable publication.</param>
    /// <param name="isHost">Whether the callback belongs to a running host.</param>
    /// <returns>The registration owned by the calling service.</returns>
    internal static IDisposable Subscribe(IChannel channel, AsyncEventHandler<BasicReturnEventArgs> handler, bool isHost)
    {
        var state = Channels.GetValue(channel, static _ => new DefaultChannelReturns());
        lock (state._handlers)
        {
            if (state._handlers.Count == 0)
            {
                channel.BasicReturnAsync += state.DispatchAsync;
            }

            var node = isHost ? state._handlers.AddFirst(handler) : state._handlers.AddLast(handler);
            return new Subscription(channel, state, node);
        }
    }

    private Task DispatchAsync(object sender, BasicReturnEventArgs args)
    {
        AsyncEventHandler<BasicReturnEventArgs>? handler;
        lock (_handlers)
        {
            handler = _handlers.First?.Value;
        }

        return handler?.Invoke(sender, args) ?? Task.CompletedTask;
    }

    private sealed class Subscription(
        IChannel channel,
        DefaultChannelReturns state,
        LinkedListNode<AsyncEventHandler<BasicReturnEventArgs>> node) : IDisposable
    {
        public void Dispose()
        {
            lock (state._handlers)
            {
                if (node.List == null)
                {
                    return;
                }

                state._handlers.Remove(node);
                if (state._handlers.Count == 0)
                {
                    channel.BasicReturnAsync -= state.DispatchAsync;
                }
            }
        }
    }
}
