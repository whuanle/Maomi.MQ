// <copyright file="PulsarConnection.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;

namespace Maomi.MQ.Pulsar.Connection;

/// <summary>
/// Owns the lazily created producer catalog for one client.<br />
/// 管理一个客户端按需创建的生产者实例.
/// </summary>
internal sealed class PulsarConnection(
    IPulsarClient client,
    IReadOnlyDictionary<string, PulsarOptions.ProducerRegistration> registrations) : IPulsarConnection, IAsyncDisposable
{
    private readonly Dictionary<string, IAsyncDisposable> _producers = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <inheritdoc/>
    public IPulsarClient Client => client;

    /// <inheritdoc/>
    public IPulsarProducer<T> GetProducer<T>(string name)
    {
        if (!registrations.TryGetValue(name, out var registration))
        {
            throw new KeyNotFoundException($"Unknown Pulsar producer '{name}'. Register the alias before resolving it.");
        }

        if (registration.MessageType != typeof(T))
        {
            throw new InvalidOperationException($"Pulsar producer '{name}' uses {registration.MessageType}, requested {typeof(T)}.");
        }

        lock (_producers)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_producers.TryGetValue(name, out var producer))
            {
                producer = registration.Create(client);
                _producers.Add(name, producer);
            }

            return (IPulsarProducer<T>)producer;
        }
    }

    /// <inheritdoc/>
    public IReader<T> CreateReader<T>(ReaderOptions<T> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_producers)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return client.CreateReader(options);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable[] producers;
        lock (_producers)
        {
            _disposed = true;
            producers = _producers.Values.ToArray();
            _producers.Clear();
        }

        await Task.WhenAll(producers.Select(async producer => await producer.DisposeAsync()));
    }
}
