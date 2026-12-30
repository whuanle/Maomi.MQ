// <copyright file="DynamicConsumerService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable SA1401
#pragma warning disable SA1600
#pragma warning disable CS1591

using Maomi.MQ.Default;
using Maomi.MQ.EventBus;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Maomi.MQ.Hosts;

/// <summary>
/// Dynamic consumer host.<br />
/// 动态消费者服务.
/// </summary>
public class DynamicConsumerService : ConsumerBaseService, IDynamicConsumer
{
    protected readonly IConsumerTypeProvider _consumerTypeProvider;
    protected readonly ConnectionPool _connectionPool;
    protected readonly IConnectionObject _connectionObject;

    // Update the queue and tag indexes together. Never await broker calls under this lock.
    private readonly object _gate = new();
    private readonly Dictionary<string, DynamicConsumerRegistration> _consumers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _consumerTags = new(StringComparer.Ordinal);
    private readonly HashSet<string> _starting = new(StringComparer.Ordinal);
    private readonly Dictionary<IChannel, ReturnSubscription> _returnSubscriptions = new(ReferenceEqualityComparer.Instance);

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="DynamicConsumerService"/> class.
    /// </summary>
    /// <param name="serviceFactory"></param>
    /// <param name="connectionPool"></param>
    /// <param name="consumerTypeProvider"></param>
    public DynamicConsumerService(
        ServiceFactory serviceFactory,
        ConnectionPool connectionPool,
        IConsumerTypeProvider consumerTypeProvider)
        : base(serviceFactory, serviceFactory.ServiceProvider.GetRequiredService<ILoggerFactory>())
    {
        _connectionPool = connectionPool;
        _connectionObject = _connectionPool.Get();
        _consumerTypeProvider = consumerTypeProvider;
    }

    internal override bool UsesSharedChannel => true;

    /// <inheritdoc />
    public virtual Task<string> EventBusAsync<TMessage>(IConsumerOptions consumerOptions)
        where TMessage : class
    {
        return ConsumerAsync<EventBusConsumer<TMessage>, TMessage>(consumerOptions);
    }

    /// <inheritdoc />
    public virtual async Task<string> ConsumerAsync<TConsumer, TMessage>(IConsumerOptions consumerOptions)
    where TMessage : class
    where TConsumer : class, IConsumer<TMessage>
    {
        using var reservation = ReserveQueue(consumerOptions.Queue);

        var consummerChannel = _connectionObject.DefaultChannel;
        await InitQueueAsync(consummerChannel, consumerOptions);

        var createConsumer = BuildCreateConsumerHandler(typeof(TMessage));
        var subscription = BeginSubscription(consummerChannel);
        string consumerTag;
        RegisterConsumerResult result;
        try
        {
            consumerTag = await createConsumer(this, consummerChannel, typeof(TConsumer), typeof(TMessage), consumerOptions);
            lock (_gate)
            {
                result = _disposed
                    ? RegisterConsumerResult.Disposed
                    : TryRegisterConsumer(consumerOptions.Queue, new DynamicConsumerRegistration(consumerTag, consummerChannel, ownsChannel: false));

                // The channel can still publish after the last consumer is cancelled.
                subscription.Retained |= result == RegisterConsumerResult.Success;
            }
        }
        finally
        {
            lock (_gate)
            {
                if (--subscription.Pending == 0 && !subscription.Retained && _returnSubscriptions.Remove(consummerChannel))
                {
                    subscription.Registration.Dispose();
                }
            }
        }

        if (result != RegisterConsumerResult.Success)
        {
            await consummerChannel.BasicCancelAsync(consumerTag, true);
            ObjectDisposedException.ThrowIf(result == RegisterConsumerResult.Disposed, this);
            ThrowRegisterConflict(result, consumerOptions.Queue, consumerTag);
        }

        return consumerTag;
    }

    /// <inheritdoc />
    public virtual async Task<string> ConsumerAsync<TMessage>(
        IConsumerOptions consumerOptions,
        ConsumerExecuteAsync<TMessage> execute,
        ConsumerFaildAsync<TMessage>? faild = null,
        ConsumerFallbackAsync<TMessage>? fallback = null)
        where TMessage : class
    {
        using var reservation = ReserveQueue(consumerOptions.Queue);

        var dynamicProxyConsumer = new DynamicProxyConsumer<TMessage>(execute, faild, fallback);
        var channel = await _connectionObject.Connection.CreateChannelAsync();
        try
        {
            await InitQueueAsync(channel, consumerOptions);
            var consumerTag = await CreateDynamicMessageConsumer<TMessage>(channel, consumerOptions, dynamicProxyConsumer);
            RegisterConsumerResult result;
            lock (_gate)
            {
                result = _disposed
                    ? RegisterConsumerResult.Disposed
                    : TryRegisterConsumer(consumerOptions.Queue, new DynamicConsumerRegistration(consumerTag, channel, ownsChannel: true));
            }

            if (result != RegisterConsumerResult.Success)
            {
                await channel.BasicCancelAsync(consumerTag, true);
                ObjectDisposedException.ThrowIf(result == RegisterConsumerResult.Disposed, this);
                ThrowRegisterConflict(result, consumerOptions.Queue, consumerTag);
            }

            return consumerTag;
        }
        catch
        {
            await DisposeFailedChannelAsync(channel);

            throw;
        }
    }

    /// <inheritdoc />
    public virtual async Task StopConsumerAsync(string queue)
    {
        DynamicConsumerRegistration? registration;
        lock (_gate)
        {
            if (!_consumers.Remove(queue, out registration))
            {
                return;
            }

            _consumerTags.Remove(registration.ConsumerTag);
            ReleaseQueuePolicy(queue);
        }

        await CancelAndDisposeConsumerAsync(registration);
    }

    /// <inheritdoc />
    public virtual async Task StopConsumerTagAsync(string consumerTag)
    {
        DynamicConsumerRegistration? registration = null;
        lock (_gate)
        {
            if (_consumerTags.Remove(consumerTag, out var queue))
            {
                _consumers.Remove(queue, out registration);
                ReleaseQueuePolicy(queue);
            }
        }

        if (registration != null)
        {
            await CancelAndDisposeConsumerAsync(registration);
            return;
        }

        await _connectionObject.DefaultChannel.BasicCancelAsync(consumerTag, true);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        DynamicConsumerRegistration[] registrations;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            registrations = _consumers.Values.ToArray();
            foreach (var queue in _consumers.Keys)
            {
                ReleaseQueuePolicy(queue);
            }

            _consumers.Clear();
            _consumerTags.Clear();
            foreach (var subscription in _returnSubscriptions.Values)
            {
                subscription.Registration.Dispose();
            }

            _returnSubscriptions.Clear();
        }

        foreach (var registration in registrations)
        {
            try
            {
                registration.Channel.BasicCancelAsync(registration.ConsumerTag, true).GetAwaiter().GetResult();
            }
            catch
            {
            }
            finally
            {
                if (registration.OwnsChannel)
                {
                    try
                    {
                        registration.Channel.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        base.Dispose();
    }

    protected virtual async Task<string> CreateDynamicMessageConsumer<TMessage>(IChannel consummerChannel, IConsumerOptions consumerOptions, DynamicProxyConsumer<TMessage> proxyConsumer)
        where TMessage : class
    {
        await consummerChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: consumerOptions.Qos, global: false);
        var consumer = new AsyncEventingBasicConsumer(consummerChannel);
        Func<IServiceProvider, object> resolveConsumer = _ => proxyConsumer;

        consumer.ReceivedAsync += async (sender, eventArgs) =>
        {
            try
            {
                Dictionary<string, object> loggerState = CreateLoggerState(eventArgs, consumerOptions);

                using (_logger.BeginScope(loggerState))
                {
                    await using var scope = _serviceProvider.CreateAsyncScope();
                    var serviceProvider = scope.ServiceProvider;

                    var messageConsumer = new MessageConsumer<TMessage>(serviceProvider, consumerOptions, resolveConsumer);
                    await messageConsumer.ConsumerAsync(consummerChannel, eventArgs);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while declaring the queue.Consumer services have been withdrawn.");
                throw;
            }
        };

        var consumerTag = await consummerChannel.BasicConsumeAsync(
            queue: consumerOptions.Queue,
            autoAck: false,
            consumer: consumer);

        return consumerTag;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.CompletedTask;
    }

    private void ReleaseQueuePolicy(string queue)
    {
        if (_serviceFactory.RetryPolicyFactory is DefaultRetryPolicyFactory policies)
        {
            policies.ReleaseQueue(queue);
        }
    }

    private ReturnSubscription BeginSubscription(IChannel channel)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_returnSubscriptions.TryGetValue(channel, out var subscription))
            {
                subscription = new ReturnSubscription(DefaultChannelReturns.Subscribe(channel, HandleBasicReturnAsync, isHost: false));
                _returnSubscriptions.Add(channel, subscription);
            }

            subscription.Pending++;
            return subscription;
        }
    }

    private QueueReservation ReserveQueue(string queue)
    {
        for (var i = 0; i < _consumerTypeProvider.Count; i++)
        {
            var existing = _consumerTypeProvider[i];
            if (existing.Queue == queue && existing.ConsumerOptions?.IsBroadcast != true)
            {
                throw new ArgumentException($"Queue[{queue}] have been used by consumer [{existing.Event.Name}]");
            }
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_consumers.ContainsKey(queue) || !_starting.Add(queue))
            {
                throw new ArgumentException($"Queue[{queue}] have been used by dynamic consumer");
            }

            return new QueueReservation(this, queue);
        }
    }

    private RegisterConsumerResult TryRegisterConsumer(string queue, DynamicConsumerRegistration registration)
    {
        if (!_consumers.TryAdd(queue, registration))
        {
            return RegisterConsumerResult.QueueConflict;
        }

        if (!_consumerTags.TryAdd(registration.ConsumerTag, queue))
        {
            _consumers.Remove(queue);
            return RegisterConsumerResult.ConsumerTagConflict;
        }

        return RegisterConsumerResult.Success;
    }

    private void ThrowRegisterConflict(RegisterConsumerResult registerResult, string queue, string consumerTag)
    {
        if (registerResult == RegisterConsumerResult.QueueConflict)
        {
            throw new ArgumentException($"Queue[{queue}] have been used by dynamic consumer");
        }

        if (registerResult == RegisterConsumerResult.ConsumerTagConflict)
        {
            throw new ArgumentException($"ConsumerTag[{consumerTag}] have been used by dynamic consumer");
        }

        throw new InvalidOperationException("Unknown dynamic consumer register result.");
    }

    private async Task CancelAndDisposeConsumerAsync(DynamicConsumerRegistration registration)
    {
        try
        {
            await registration.Channel.BasicCancelAsync(registration.ConsumerTag, true);
        }
        catch
        {
            if (registration.OwnsChannel)
            {
                await DisposeFailedChannelAsync(registration.Channel);
            }

            throw;
        }

        if (registration.OwnsChannel)
        {
            await registration.Channel.DisposeAsync();
        }
    }

    private enum RegisterConsumerResult
    {
        Success,
        QueueConflict,
        ConsumerTagConflict,
        Disposed
    }

    private readonly struct QueueReservation(DynamicConsumerService owner, string queue) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._starting.Remove(queue);
            }
        }
    }

    private sealed class ReturnSubscription(IDisposable registration)
    {
        public IDisposable Registration { get; } = registration;

        public int Pending { get; set; }

        public bool Retained { get; set; }
    }

    private sealed class DynamicConsumerRegistration
    {
        public DynamicConsumerRegistration(string consumerTag, IChannel channel, bool ownsChannel)
        {
            ConsumerTag = consumerTag;
            Channel = channel;
            OwnsChannel = ownsChannel;
        }

        public string ConsumerTag { get; }

        public IChannel Channel { get; }

        public bool OwnsChannel { get; }
    }
}
