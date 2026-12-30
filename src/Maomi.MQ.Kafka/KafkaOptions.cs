// <copyright file="KafkaOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;
using Maomi.MQ.Kafka.Hosts;
using Maomi.MQ.Kafka.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maomi.MQ;

/// <summary>
/// Registration for a single named Kafka cluster.<br />
/// 单个具名 Kafka 集群的注册配置.
/// </summary>
public sealed class KafkaOptions
{
    private readonly HashSet<Type> _producers = new();
    private readonly HashSet<(string Topic, string Group)> _subscriptions = new();
    private readonly List<Action<IServiceCollection, string>> _registrations = new();

    /// <summary>
    /// Shared bootstrap servers, authentication and client settings.<br />
    /// 共享的引导服务器地址、身份验证和客户端配置.
    /// </summary>
    public ClientConfig Client { get; } = new();

    /// <summary>
    /// Register a long-lived keyed producer for one key and value pair.<br />
    /// 为指定的消息键和值类型组合注册长期复用的生产者，按连接名区分实例.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />Kafka 消息键类型.</typeparam>
    /// <typeparam name="TValue">Kafka payload type.<br />Kafka 消息值类型.</typeparam>
    /// <param name="configure">Producer settings such as linger, compression and idempotence.<br />生产者配置，包括批量发送等待时间、压缩方式和幂等性.</param>
    /// <param name="configureBuilder">Native serializers, partitioner and client hooks.<br />配置原生序列化器、分区器和客户端回调的委托.</param>
    public void AddProducer<TKey, TValue>(
        Action<ProducerConfig>? configure = null,
        Action<ProducerBuilder<TKey, TValue>>? configureBuilder = null)
    {
        if (!_producers.Add(typeof(IKafkaProducer<TKey, TValue>)))
        {
            throw new InvalidOperationException("Only one producer per key/value type pair and connection is allowed.");
        }

        _registrations.Add((services, name) =>
        {
            var config = new ProducerConfig(Client.ToDictionary());
            configure?.Invoke(config);
            if (config.EnableDeliveryReports == false || config.EnableBackgroundPoll == false)
            {
                throw new InvalidOperationException("Kafka asynchronous delivery requires delivery reports and background polling.");
            }

            services.AddKeyedSingleton<IKafkaProducer<TKey, TValue>>(name, (sp, _) =>
            {
                var builder = new ProducerBuilder<TKey, TValue>(config);
                configureBuilder?.Invoke(builder);
                return new KafkaPublisher<TKey, TValue>(
                    builder.Build(),
                    sp.GetService<ILogger<KafkaPublisher<TKey, TValue>>>() ?? NullLogger<KafkaPublisher<TKey, TValue>>.Instance);
            });
        });
    }

    /// <summary>
    /// Process one record per handler dispatch.<br />
    /// 每次调用处理器处理一条记录.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />Kafka 消息键类型.</typeparam>
    /// <typeparam name="TValue">Kafka payload type.<br />Kafka 消息值类型.</typeparam>
    /// <typeparam name="THandler">Scoped record handler.<br />在依赖注入作用域内解析的单条记录处理器.</typeparam>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="groupId">Consumer group.<br />消费组标识.</param>
    /// <param name="configure">Subscription settings.<br />订阅配置委托.</param>
    public void Subscribe<TKey, TValue, THandler>(string topic, string groupId, Action<KafkaSubscription<TKey, TValue>>? configure = null)
        where THandler : class, IKafkaConsumer<TKey, TValue>
        => RegisterSubscription<TKey, TValue, THandler>(
            topic,
            groupId,
            configure,
            false,
            static (handler, context, ct) => handler.ConsumeAsync(context, ct));

    /// <summary>
    /// Process ordered, single-partition batches, with one scope per batch attempt.<br />
    /// 按批处理同一分区内有序的记录，每次处理尝试均使用独立的依赖注入作用域.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />Kafka 消息键类型.</typeparam>
    /// <typeparam name="TValue">Kafka payload type.<br />Kafka 消息值类型.</typeparam>
    /// <typeparam name="THandler">Scoped batch handler.<br />在依赖注入作用域内解析的批次处理器.</typeparam>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="groupId">Consumer group.<br />消费组标识.</param>
    /// <param name="configure">Subscription settings.<br />订阅配置委托.</param>
    public void SubscribeBatch<TKey, TValue, THandler>(string topic, string groupId, Action<KafkaSubscription<TKey, TValue>>? configure = null)
        where THandler : class, IKafkaBatchConsumer<TKey, TValue>
        => RegisterSubscription<TKey, TValue, THandler>(
            topic,
            groupId,
            configure,
            true,
            static (handler, context, ct) => handler.ConsumeAsync(context, ct));

    /// <summary>
    /// Apply all client settings before constructing the services.<br />
    /// 在创建服务前应用全部客户端配置.
    /// </summary>
    /// <param name="services">Application services.<br />应用程序的服务集合.</param>
    /// <param name="name">Connection name.<br />连接名称.</param>
    internal void Register(IServiceCollection services, string name)
    {
        foreach (var register in _registrations)
        {
            register(services, name);
        }
    }

    private void RegisterSubscription<TKey, TValue, THandler>(
        string topic,
        string groupId,
        Action<KafkaSubscription<TKey, TValue>>? configure,
        bool batch,
        Func<THandler, KafkaBatchContext<TKey, TValue>, CancellationToken, Task> invoke)
        where THandler : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (!_subscriptions.Add((topic, groupId)))
        {
            throw new InvalidOperationException($"Duplicate Kafka subscription to '{topic}' in group '{groupId}'.");
        }

        _registrations.Add((services, name) =>
        {
            var options = new KafkaSubscription<TKey, TValue>(Client, groupId);
            configure?.Invoke(options);
            options.Validate(groupId, batch);
            services.TryAddScoped<THandler>();
            services.AddSingleton<IHostedService>(sp => new KafkaConsumerService<TKey, TValue>(
                name,
                topic,
                options,
                sp.GetService<ILogger<KafkaConsumerService<TKey, TValue>>>() ?? NullLogger<KafkaConsumerService<TKey, TValue>>.Instance,
                async (context, token) =>
                {
                    await using var scope = sp.CreateAsyncScope();
                    await invoke(scope.ServiceProvider.GetRequiredService<THandler>(), context, token).ConfigureAwait(false);
                }));
        });
    }
}
