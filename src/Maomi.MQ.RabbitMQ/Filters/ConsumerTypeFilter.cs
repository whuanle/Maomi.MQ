// <copyright file="ConsumerTypeFilter.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Attributes;
using Maomi.MQ.Consumer;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

namespace Maomi.MQ.Filters;

/// <summary>
/// Add the consumers with the [<see cref="ConsumerAttribute"/>] feature to the container.<br />
/// 将带有 [<see cref="ConsumerAttribute"/>] 特性的消费者添加到容器中.
/// </summary>
public class ConsumerTypeFilter : ITypeFilter
{
    private readonly HashSet<ConsumerType> _consumers = new();
    private readonly Dictionary<string, Type> _regularQueues = new(StringComparer.Ordinal);

    private readonly ConsumerInterceptor? _consumerInterceptor;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsumerTypeFilter"/> class.
    /// </summary>
    /// <param name="consumerInterceptor">Filter.</param>
    public ConsumerTypeFilter(ConsumerInterceptor? consumerInterceptor = null)
    {
        _consumerInterceptor = consumerInterceptor;
    }

    /// <inheritdoc/>
    public IEnumerable<ConsumerType> Build(IServiceCollection services)
    {
        return _consumers.ToList();
    }

    /// <inheritdoc/>
    public void Filter(IServiceCollection services, Type type)
    {
        if (!type.IsClass || type.IsAbstract)
        {
            return;
        }

        var consumerInterface = type.GetInterfaces().Where(x => x.IsGenericType)
            .FirstOrDefault(x => x.GetGenericTypeDefinition() == typeof(IConsumer<>));

        if (consumerInterface == null)
        {
            return;
        }

        IConsumerOptions? consumerAttribute = type.GetCustomAttribute<ConsumerAttribute>();

        if (consumerAttribute == null || string.IsNullOrEmpty(consumerAttribute.Queue))
        {
            return;
        }

        if (_consumerInterceptor != null)
        {
            var register = _consumerInterceptor.Invoke(consumerAttribute, type);
            if (!register.IsRegister)
            {
                return;
            }

            consumerAttribute = register.ConsumerOptions.Clone();
        }

        if (!consumerAttribute.IsBroadcast && _regularQueues.TryGetValue(consumerAttribute.Queue, out var existing))
        {
            throw new ArgumentException($"Multiple consumers are bound to the same queue. queue: [{consumerAttribute.Queue}],consumer: {existing.Name} and {type.Name}");
        }

        var eventType = consumerInterface.GenericTypeArguments[0];
        _consumers.Add(RegisterConsumer(services, type, eventType, consumerAttribute));
        if (!consumerAttribute.IsBroadcast)
        {
            _regularQueues.Add(consumerAttribute.Queue, type);
        }
    }

    /// <summary>
    /// Applies the same lifetime for scanned and explicitly configured consumers.
    /// </summary>
    /// <param name="services">Application services.</param>
    /// <param name="type">Consumer implementation.</param>
    /// <param name="eventType">Message type handled by the consumer.</param>
    /// <param name="options">Queue binding and delivery options.</param>
    /// <returns>The binding used by the consumer host.</returns>
    internal static ConsumerType RegisterConsumer(IServiceCollection services, Type type, Type eventType, IConsumerOptions options)
    {
        if (typeof(IStaticConsumer<>).MakeGenericType(eventType).IsAssignableFrom(type))
        {
            // Multiple queues can bind the same singleton implementation.
            var registration = services.LastOrDefault(s => s.ServiceType == type && !s.IsKeyedService);
            if (registration == null)
            {
                services.AddSingleton(type);
            }
            else if (registration.Lifetime != ServiceLifetime.Singleton)
            {
                throw new InvalidOperationException($"Static consumer '{type}' must be registered as a singleton.");
            }
        }
        else
        {
            services.AddScoped(type);
        }

        return new ConsumerType
        {
            Queue = options.Queue,
            Consumer = type,
            Event = eventType,
            ConsumerOptions = options
        };
    }
}
