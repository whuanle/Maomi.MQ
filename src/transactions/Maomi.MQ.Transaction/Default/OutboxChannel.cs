// <copyright file="OutboxChannel.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Pool;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.Default;

/// <summary>
/// Owns a channel with publisher confirms for one immediate publish or sequential batch.
/// </summary>
/// <param name="pool">Shared RabbitMQ connection pool.</param>
internal sealed class OutboxChannel(ConnectionPool pool) : IAsyncDisposable
{
    private IChannel? _channel;

    /// <summary>Opens a new channel if the broker closed the previous one.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The channel for the next confirmed publish.</returns>
    public async Task<IChannel> GetAsync(CancellationToken cancellationToken)
    {
        if (_channel is not { IsOpen: true })
        {
            await DisposeAsync();
            _channel = await pool.Get().Connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                cancellationToken);
        }

        return _channel;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_channel != null)
        {
            await _channel.DisposeAsync();
            _channel = null;
        }
    }
}
