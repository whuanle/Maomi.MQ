// <copyright file="ConnectionObject.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable CS1591
#pragma warning disable SA1401
#pragma warning disable SA1600

using RabbitMQ.Client;

namespace Maomi.MQ.Pool;

/// <summary>
/// IConnection,IChannel pool.<br />
/// TCP 连接和通道.
/// </summary>
public class ConnectionObject : IDisposeConnectionObject
{
    protected Lazy<IConnection> _connection;
    protected Lazy<IChannel> _channel;
    private readonly Func<IConnection> _createConnection;
    private readonly Func<IChannel> _createChannel;
    private bool disposedValue;

    /// <summary>
    /// IConnection.
    /// </summary>
    public IConnection Connection => GetOrRetry(ref _connection, _createConnection);

    /// <summary>
    /// IChannel.
    /// </summary>
    public IChannel DefaultChannel => GetOrRetry(ref _channel, _createChannel);

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionObject"/> class.
    /// </summary>
    /// <param name="mqOptions"></param>
    public ConnectionObject(MqOptions mqOptions)
    {
        _createConnection = () => mqOptions.ConnectionFactory.CreateConnectionAsync().GetAwaiter().GetResult();
        _createChannel = () => Connection.CreateChannelAsync().GetAwaiter().GetResult();
        _connection = new Lazy<IConnection>(_createConnection);
        _channel = new Lazy<IChannel>(_createChannel);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionObject"/> class.
    /// </summary>
    /// <param name="connectionObject"></param>
    protected ConnectionObject(ConnectionObject connectionObject)
    {
        _createConnection = connectionObject._createConnection;
        _createChannel = connectionObject._createChannel;
        _connection = connectionObject._connection;
        _channel = connectionObject._channel;
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (disposing)
            {
                if (_channel.IsValueCreated)
                {
                    _channel.Value.Dispose();
                }

                if (_connection.IsValueCreated)
                {
                    _connection.Value.Dispose();
                }
            }

            disposedValue = true;
        }
    }

    private static T GetOrRetry<T>(ref Lazy<T> resource, Func<T> create)
    {
        var current = Volatile.Read(ref resource);
        try
        {
            return current.Value;
        }
        catch
        {
            // Lazy caches factory exceptions. Let the next dispatch retry the initial connection.
            Interlocked.CompareExchange(ref resource, new Lazy<T>(create), current);
            throw;
        }
    }

    ~ConnectionObject()
    {
        Dispose(disposing: false);
    }
}
