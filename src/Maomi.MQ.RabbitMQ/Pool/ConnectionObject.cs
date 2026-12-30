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
    private readonly object _lifetime = new();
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
        lock (_lifetime)
        {
            if (disposedValue)
            {
                return;
            }

            Volatile.Write(ref disposedValue, true);
        }

        if (!disposing)
        {
            return;
        }

        try
        {
            if (_channel.IsValueCreated)
            {
                _channel.Value.Dispose();
            }
        }
        finally
        {
            if (_connection.IsValueCreated)
            {
                _connection.Value.Dispose();
            }
        }
    }

    private T GetOrRetry<T>(ref Lazy<T> resource, Func<T> create)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposedValue), this);
        var current = Volatile.Read(ref resource);
        if (current.IsValueCreated)
        {
            return current.Value;
        }

        // Serialize first use with disposal. An initialized channel needs no lock.
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(disposedValue, this);
            try
            {
                return resource.Value;
            }
            catch
            {
                // Lazy caches factory exceptions. Only retry on a subsequent request.
                Volatile.Write(ref resource, new Lazy<T>(create));
                throw;
            }
        }
    }

    ~ConnectionObject()
    {
        Dispose(disposing: false);
    }
}
