// <copyright file="ConsumerBaseService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

#pragma warning disable SA1401
#pragma warning disable SA1600
#pragma warning disable CS1591

using Maomi.MQ.Default;
using Maomi.MQ.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;

namespace Maomi.MQ.Hosts;

/// <summary>
/// Base consumer host service.
/// </summary>
public abstract class ConsumerBaseService : BackgroundService
{
    protected static Dictionary<string, object> CreateLoggerState(BasicDeliverEventArgs eventArgs, IConsumerOptions consumerOptions)
    {
        return new Dictionary<string, object>(capacity: 7)
        {
            { "Queue", consumerOptions.Queue },
            { "Exchange", eventArgs.Exchange },
            { "RoutingKey", eventArgs.RoutingKey },
            { "ConsumerTag", eventArgs.ConsumerTag },
            { "DeliveryTag", eventArgs.DeliveryTag },
            { "Redelivered", eventArgs.Redelivered },
            { "MessageId", eventArgs.BasicProperties.MessageId ?? string.Empty }
        };
    }

    protected delegate Task<string> CreateConsumerHandler(ConsumerBaseService consumer, IChannel consummerChannel, Type consumerType, Type messageType, IConsumerOptions consumerOptions);

    /// <summary>
    /// Consumer method.
    /// </summary>
    protected static readonly MethodInfo CreateMessageConsumerMethod = typeof(ConsumerBaseService)
        .GetMethod(nameof(ConsumerBaseService.CreateMessageConsumer), BindingFlags.Instance | BindingFlags.NonPublic)!;

    protected readonly ServiceFactory _serviceFactory;
    protected readonly IServiceProvider _serviceProvider;
    protected readonly MqOptions _mqOptions;
    protected readonly ILogger _logger;
    private readonly ConcurrentDictionary<Type, CreateConsumerHandler> _createConsumerHandlers = new();

    protected ConsumerBaseService(ServiceFactory serviceFactory, ILoggerFactory loggerFactory)
    {
        _serviceFactory = serviceFactory;
        _serviceProvider = serviceFactory.ServiceProvider;
        _mqOptions = _serviceFactory.Options;

        _logger = loggerFactory.CreateLogger(DiagnosticName.Consumer);
    }

    /// <summary>
    /// Create queue and bind properties, create exchange and bind RoutingKey.<br />
    /// 创建队列和绑定属性，创建交换器和绑定 RoutingKey.
    /// </summary>
    /// <param name="channel"></param>
    /// <param name="consumerOptions"></param>
    /// <returns><see cref="Task"/>.</returns>
    protected virtual async Task InitQueueAsync(IChannel channel, IConsumerOptions consumerOptions)
    {
        if (consumerOptions.AutoQueueDeclare == AutoQueueDeclare.Disable)
        {
            return;
        }
        else if (!_mqOptions.AutoQueueDeclare && consumerOptions.AutoQueueDeclare == AutoQueueDeclare.None)
        {
            return;
        }

        Dictionary<string, object?> arguments = new();

        /*
         https://www.rabbitmq.com/docs/stomp#queue-parameters
         */

        if (consumerOptions.Expiration != default)
        {
            arguments.Add("x-expires", consumerOptions.Expiration);
        }

        if (!string.IsNullOrEmpty(consumerOptions.DeadRoutingKey))
        {
            arguments.Add("x-dead-letter-exchange", consumerOptions.DeadExchange ?? string.Empty);
            arguments.Add("x-dead-letter-routing-key", consumerOptions.DeadRoutingKey);
        }

        if (consumerOptions.RetryFaildRequeue && !string.IsNullOrEmpty(consumerOptions.DeadRoutingKey))
        {
            _logger.LogWarning(
                "Queue name [{Queue}],because (RetryFaildRequeue == true) is configured, queue [{DeadQueue}] does not take effect.",
                consumerOptions.Queue,
                consumerOptions.DeadRoutingKey);
        }

        // Create queues based on consumers.
        // 根据消费者创建队列.
        if (consumerOptions.IsBroadcast == true)
        {
            // 广播消费者，队列设置为非持久、独占、自动删除，避免消费者之间互相干扰
            await channel.QueueDeclareAsync(
                queue: consumerOptions.Queue,
                durable: false,
                exclusive: true,
                autoDelete: true,
                arguments: arguments);
        }
        else
        {
            await channel.QueueDeclareAsync(
                queue: consumerOptions.Queue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: arguments);
        }

        if (!string.IsNullOrEmpty(consumerOptions.BindExchange))
        {
            await channel.ExchangeDeclareAsync(consumerOptions.BindExchange, consumerOptions.ExchangeType.ToString().ToLowerInvariant());
            await channel.QueueBindAsync(queue: consumerOptions.Queue, exchange: consumerOptions.BindExchange, routingKey: consumerOptions.RoutingKey ?? consumerOptions.Queue);
        }
    }

    /// <summary>
    /// Create a consumer for the queue, specify how to consume.<br />
    /// 为队列创建消费者，指定如何进行消费.
    /// </summary>
    /// <typeparam name="TMessage">Message type.</typeparam>
    /// <param name="consummerChannel"></param>
    /// <param name="consumerType"></param>
    /// <param name="messageType"></param>
    /// <param name="consumerOptions"></param>
    /// <returns>Consumer tag.</returns>
    protected virtual async Task<string> CreateMessageConsumer<TMessage>(IChannel consummerChannel, Type consumerType, Type messageType, IConsumerOptions consumerOptions)
    where TMessage : class
    {
        await consummerChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: consumerOptions.Qos, global: false);
        var consumer = new AsyncEventingBasicConsumer(consummerChannel);
        Func<IServiceProvider, object> resolveConsumer = provider => provider.GetRequiredService(consumerType);
        var staticConsumer = typeof(IStaticConsumer<TMessage>).IsAssignableFrom(consumerType)
            ? await CreateStaticConsumerAsync<TMessage>(consumerType, consumerOptions)
            : null;

        _logger.LogInformation("Start consuming queue [{Queue}] with consumer [{ConsumerType}]", consumerOptions.Queue, consumerType.Name);
        consumer.ReceivedAsync += async (sender, eventArgs) =>
        {
            try
            {
                // Only RabbitMQ's delivery span belongs to this message. Changes to Activity.Current
                // stay inside this async callback, including when no tracing listener is installed.
                if (staticConsumer != null && Activity.Current is { } current && current.Source.Name != RabbitMQActivitySource.SubscriberSourceName)
                {
                    Activity.Current = null;
                }

                Dictionary<string, object> loggerState = CreateLoggerState(eventArgs, consumerOptions);

                using (_logger.BeginScope(loggerState))
                {
                    if (staticConsumer != null)
                    {
                        await staticConsumer.ConsumerAsync(consummerChannel, eventArgs);
                        return;
                    }

                    await using var scope = _serviceProvider.CreateAsyncScope();
                    var messageConsumer = new MessageConsumer<TMessage>(scope.ServiceProvider, consumerOptions, resolveConsumer);
                    await messageConsumer.ConsumerAsync(consummerChannel, eventArgs);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Consumer service is abnormal.{@ConsumerOptions}", consumerOptions);
            }
        };

        if (!UsesSharedChannel)
        {
            consummerChannel.BasicReturnAsync += HandleBasicReturnAsync;
        }

        var consumerTag = await consummerChannel.BasicConsumeAsync(
            queue: consumerOptions.Queue,
            autoAck: false,
            consumer: consumer);

        return consumerTag;
    }

    internal virtual bool UsesSharedChannel => false;

    internal async Task HandleBasicReturnAsync(object sender, BasicReturnEventArgs args)
    {
        await using var scope = _serviceProvider.CreateAsyncScope();
        var breakdown = scope.ServiceProvider.GetRequiredService<IBreakdown>();
        await breakdown.BasicReturnAsync(sender, args);
    }

    internal async Task DisposeFailedChannelAsync(IChannel channel)
    {
        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose consumer channel after a broker or initialization error.");
        }
    }

    /// <summary>
    /// Build delegate.
    /// </summary>
    /// <param name="messageType"></param>
    /// <returns>Delegate.</returns>
    protected virtual CreateConsumerHandler BuildCreateConsumerHandler(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);

        if (_createConsumerHandlers.TryGetValue(messageType, out var handler))
        {
            return handler;
        }

        lock (_createConsumerHandlers)
        {
            return _createConsumerHandlers.GetOrAdd(messageType, BuildCreateConsumerHandlerCore);
        }
    }

    private static CreateConsumerHandler BuildCreateConsumerHandlerCore(Type messageType)
    {
        ParameterExpression service = Expression.Variable(typeof(ConsumerBaseService), "service");
        ParameterExpression channel = Expression.Parameter(typeof(IChannel), "consummerChannel");
        ParameterExpression consumer = Expression.Parameter(typeof(Type), "consumerType");
        ParameterExpression message = Expression.Parameter(typeof(Type), "messageType");
        ParameterExpression consumerOptions = Expression.Parameter(typeof(IConsumerOptions), "consumerOptions");
        MethodCallExpression method = Expression.Call(
            service,
            CreateMessageConsumerMethod.MakeGenericMethod(messageType),
            channel,
            consumer,
            message,
            consumerOptions);

        return Expression.Lambda<CreateConsumerHandler>(method, service, channel, consumer, message, consumerOptions).Compile();
    }

    private Task<MessageConsumer<TMessage>> CreateStaticConsumerAsync<TMessage>(Type consumerType, IConsumerOptions options)
        where TMessage : class
    {
        // Resolve once before subscribing, without flowing startup Activity or AsyncLocal values
        // into the singleton constructor. No thread-pool dispatch is needed per delivery.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return Task.Run(() =>
        {
            var instance = (IStaticConsumer<TMessage>)_serviceProvider.GetRequiredService(consumerType);
            return new MessageConsumer<TMessage>(_serviceProvider, options, _ => instance);
        });
    }
}
