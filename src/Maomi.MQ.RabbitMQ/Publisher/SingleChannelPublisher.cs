// <copyright file="SingleChannelPublisher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable CS1591
#pragma warning disable SA1401
#pragma warning disable SA1600

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Maomi.MQ;

/// <summary>
/// <inheritdoc cref="DefaultMessagePublisher"/>
/// </summary>
public class SingleChannelPublisher : DefaultMessagePublisher, IMessagePublisher, ISingleChannelPublisher, IDisposable
{
    protected readonly Lazy<IChannel> _channel;
    protected readonly CreateChannelOptions _createChannelOptions;

    protected bool disposedValue = false;

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleChannelPublisher"/> class.
    /// </summary>
    /// <param name="publisher"></param>
    /// <param name="createChannelOptions"></param>
    internal SingleChannelPublisher(DefaultMessagePublisher publisher, CreateChannelOptions? createChannelOptions = null)
        : base(publisher)
    {
        if (createChannelOptions == null)
        {
            createChannelOptions = new CreateChannelOptions(publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false);
        }

        _createChannelOptions = createChannelOptions;

        // GetChannel serializes initialization. A later explicit publish can retry a failed
        // factory, but a transaction must never silently switch to a new channel.
        var mode = this is ITransactionPublisher
            ? LazyThreadSafetyMode.ExecutionAndPublication
            : LazyThreadSafetyMode.PublicationOnly;
        _channel = new Lazy<IChannel>(CreateChannel, mode);

        IChannel CreateChannel()
        {
            var channel = _connectionObject.Connection.CreateChannelAsync(_createChannelOptions).Result;
            try
            {
                var breakdown = _serviceProvider.GetRequiredService<IBreakdown>();
                channel.BasicReturnAsync += breakdown.BasicReturnAsync;
                return channel;
            }
            catch
            {
                // Lazy cannot expose the channel to Dispose when its factory fails.
                try
                {
                    channel.Dispose();
                }
                catch (Exception cleanupError)
                {
                    _logger.LogWarning(cleanupError, "Failed to dispose channel after publisher initialization failed.");
                }

                throw;
            }
        }
    }

    public override Task CustomPublishAsync<TMessage>(string exchange, string routingKey, TMessage message, BasicProperties? properties = null, CancellationToken cancellationToken = default)
    {
        if (properties == null)
        {
            properties = new BasicProperties()
            {
                DeliveryMode = DeliveryModes.Persistent
            };
        }

        return PublishChannelAsync(GetChannel(), exchange, routingKey, message, properties, cancellationToken);
    }

    /// <inheritdoc />
    public virtual void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    internal IChannel GetChannel()
    {
        if (_channel.IsValueCreated)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposedValue), this);
            return _channel.Value;
        }

        // Only first use needs to synchronize with disposal.
        lock (_channel)
        {
            ObjectDisposedException.ThrowIf(disposedValue, this);
            return _channel.Value;
        }
    }

    /// <inheritdoc cref="IDisposable.Dispose"/>
    protected virtual void Dispose(bool disposing)
    {
        lock (_channel)
        {
            if (disposedValue)
            {
                return;
            }

            Volatile.Write(ref disposedValue, true);
        }

        if (disposing && _channel.IsValueCreated)
        {
            _channel.Value.Dispose();
        }
    }
}
