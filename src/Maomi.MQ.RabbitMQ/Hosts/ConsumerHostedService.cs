// <copyright file="ConsumerHostedService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable SA1401
#pragma warning disable SA1600
#pragma warning disable CS1591

using Maomi.MQ.Consumer;
using Maomi.MQ.Default;
using Maomi.MQ.Pool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Maomi.MQ.Hosts;

/// <summary>
/// Base consumer service.Initialize the queue and build the consumer application.<br />
/// 初始化队列和构建消费者程序.
/// </summary>
public partial class ConsumerHostedService : ConsumerBaseService
{
    protected readonly IHostApplicationLifetime _hostApplicationLifetime;

    protected readonly IConnectionObject _connectionObject;

    protected readonly IRetryPolicyFactory _policyFactory;

    protected readonly IReadOnlyList<ConsumerType> _consumerTypes;
    protected readonly Dictionary<string, IChannel> _consumers = new();
    private volatile bool _stopping;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsumerHostedService"/> class.
    /// </summary>
    /// <param name="hostApplicationLifetime"></param>
    /// <param name="serviceFactory"></param>
    /// <param name="connectionPool"></param>
    /// <param name="consumerTypes"></param>
    public ConsumerHostedService(
        IHostApplicationLifetime hostApplicationLifetime,
        ServiceFactory serviceFactory,
        ConnectionPool connectionPool,
        IReadOnlyList<ConsumerType> consumerTypes)
        : base(serviceFactory, serviceFactory.ServiceProvider.GetRequiredService<ILoggerFactory>())
    {
        _hostApplicationLifetime = hostApplicationLifetime;

        _connectionObject = connectionPool.Get();

        _policyFactory = serviceFactory.RetryPolicyFactory;
        _consumerTypes = consumerTypes;
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        await base.StopAsync(cancellationToken);
        await CleanupConsumersAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForHostStartedAsync(stoppingToken);

        if (stoppingToken.IsCancellationRequested || _stopping)
        {
            return;
        }

        _logger.LogWarning("Detects queue information and initializes it.");

        try
        {
            using var returns = DefaultChannelReturns.Subscribe(_connectionObject.DefaultChannel, BasicReturnAsync, isHost: true);
            using var stopRegistration = stoppingToken.Register(returns.Dispose);
            await WaitReadyInitQueueAsync();
            stoppingToken.ThrowIfCancellationRequested();
            _logger.LogWarning("The consumer host has been started.");

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "An error occurred while declaring the queue.Consumer services have been withdrawn.");
            throw;
        }
        finally
        {
            // Also roll back earlier subscriptions when startup fails partway through.
            await CleanupConsumersAsync(CancellationToken.None);
        }
    }

    protected virtual Task BasicReturnAsync(object sender, BasicReturnEventArgs @event)
    {
        return HandleBasicReturnAsync(sender, @event);
    }

    protected virtual async Task WaitReadyInitQueueAsync()
    {
        var idGen = _serviceProvider.GetRequiredService<IIdProvider>();

        foreach (var consumerType in _consumerTypes)
        {
            if (_stopping)
            {
                return;
            }

            var routingProvider = _serviceProvider.GetRequiredService<IRoutingProvider>();
            var consumerOptions = routingProvider.Get(consumerType.ConsumerOptions);

            if (consumerOptions.IsBroadcast == true)
            {
                // 复制属性并修改 Queue 名称，避免广播消费者之间互相干扰
                var newConsumerOptions = new ConsumerOptions();
                newConsumerOptions.CopyFrom(consumerOptions);
                newConsumerOptions.Queue = consumerOptions.Queue + "_" + idGen.NextId();
                consumerOptions = newConsumerOptions;
            }

            await InitQueueAsync(_connectionObject.DefaultChannel, consumerOptions);

            if (_stopping)
            {
                return;
            }

            if (consumerType.Consumer.GetInterfaces().Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEmptyConsumer<>)))
            {
                continue;
            }

            var createConsumer = BuildCreateConsumerHandler(consumerType.Event);
            var currentChannel = await _connectionObject.Connection.CreateChannelAsync();
            if (_stopping)
            {
                await currentChannel.DisposeAsync();
                return;
            }

            try
            {
                var consumerTag = await createConsumer(this, currentChannel, consumerType.Consumer, consumerType.Event, consumerOptions);
                lock (_consumers)
                {
                    _consumers.Add(consumerTag, currentChannel);
                }
            }
            catch
            {
                // A failed singleton constructor leaves no subscription for StopAsync to clean up.
                await DisposeFailedChannelAsync(currentChannel);
                throw;
            }
        }
    }

    // 避免阻塞 Web 启动，在 ASP.NET Core 启动完毕后才会启动此后台服务
    private async Task WaitForHostStartedAsync(CancellationToken cancellationToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = _hostApplicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(cancellationToken);
    }

    private async Task CleanupConsumersAsync(CancellationToken cancellationToken)
    {
        KeyValuePair<string, IChannel>[] subscriptions;
        lock (_consumers)
        {
            if (_consumers.Count == 0)
            {
                return;
            }

            subscriptions = _consumers.ToArray();
            _consumers.Clear();
        }

        foreach (var item in subscriptions)
        {
            try
            {
                await item.Value.BasicCancelAsync(item.Key, true, cancellationToken);
            }
            catch
            {
            }
            finally
            {
                try
                {
                    item.Value.Dispose();
                }
                catch
                {
                }
            }
        }
    }
}
