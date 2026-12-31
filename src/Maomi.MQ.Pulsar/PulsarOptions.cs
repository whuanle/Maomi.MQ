// <copyright file="PulsarOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Hosts;
using Maomi.MQ.Pulsar.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maomi.MQ;

/// <summary>
/// Configuration for one named Pulsar cluster.<br />
/// 命名 Pulsar 集群的配置.
/// </summary>
public sealed class PulsarOptions
{
    /// <summary>
    /// Configure the service URL, authentication and client settings.<br />
    /// 配置服务地址、身份验证和其他客户端选项.
    /// </summary>
    public IPulsarClientBuilder Client { get; } = PulsarClient.Builder();

    /// <summary>
    /// Registered producer aliases and factories.<br />
    /// 已注册的生产者别名及对应的工厂.
    /// </summary>
    internal Dictionary<string, ProducerRegistration> Producers { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Deferred hosted consumer registrations.<br />
    /// 稍后执行的托管消费者注册操作.
    /// </summary>
    internal List<Action<IServiceCollection, string>> Subscriptions { get; } = new();

    /// <summary>
    /// Register a lazily created producer. Different names may target the same topic.<br />
    /// 注册按需创建的生产者，不同别名的生产者可以向同一主题发送消息.
    /// </summary>
    /// <typeparam name="T">Type encoded by the schema.<br />Schema 要编码的消息类型.</typeparam>
    /// <param name="name">Producer alias within this connection.<br />当前连接内的生产者别名.</param>
    /// <param name="topic">Pulsar topic.<br />Pulsar 主题.</param>
    /// <param name="schema">Native encoding and schema.<br />用于编码消息的原生 Schema.</param>
    /// <param name="configure">Producer name, compression, routing, pending queue and other native options.<br />设置生产者名称、压缩方式、消息路由、待发送队列及其他原生选项的回调.</param>
    /// <exception cref="ArgumentException">The producer alias or topic is blank, or the pending queue capacity is zero.<br />生产者别名或主题为空白，或待发送队列的容量为零.</exception>
    /// <exception cref="InvalidOperationException">The producer alias is already registered on this connection.<br />当前连接已注册此生产者别名.</exception>
    public void Producer<T>(string name, string topic, ISchema<T> schema, Action<ProducerOptions<T>>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(schema);
        var options = new ProducerOptions<T>(topic, schema) { MaxPendingMessages = 1000 };
        configure?.Invoke(options);
        if (options.MaxPendingMessages == 0)
        {
            throw new ArgumentException("MaxPendingMessages must be greater than zero.", nameof(configure));
        }

        var registration = new ProducerRegistration(typeof(T), options.Topic, options.Schema, client =>
            new PulsarProducer<T>(client.CreateProducer(options), options.Topic));
        if (!Producers.TryAdd(name, registration))
        {
            throw new InvalidOperationException($"Pulsar producer '{name}' is already registered on this connection.");
        }
    }

    /// <summary>
    /// Host a sequential consumer. Shared, KeyShared and Failover subscriptions support multiple members.<br />
    /// 注册逐条处理消息的托管消费者，Shared、KeyShared 和 Failover 订阅可注册多个成员.
    /// </summary>
    /// <typeparam name="T">Type decoded by the schema.<br />Schema 解码后的消息类型.</typeparam>
    /// <typeparam name="TConsumer">Handler resolved from a per-delivery scope.<br />每次投递时从独立作用域解析的处理器类型.</typeparam>
    /// <param name="topic">Pulsar topic.<br />Pulsar 主题.</param>
    /// <param name="subscription">Subscription name.<br />订阅名称.</param>
    /// <param name="schema">Native decoding and schema.<br />用于解码消息的原生 Schema.</param>
    /// <param name="configure">Native consumer options. New subscriptions default to Shared and Earliest.<br />设置原生消费者选项的回调，新订阅默认采用 Shared 模式并从 Earliest 位置开始消费.</param>
    /// <param name="autoAcknowledge">Confirm successful deliveries unless the handler already settled them.<br />是否在处理成功后自动确认消息，处理器已确认或请求重投时跳过自动确认.</param>
    /// <param name="failureDelay">Delay before requesting redelivery after a handler failure or missing manual acknowledgement.<br />处理失败或漏掉手动确认时，请求重投前的等待时间.</param>
    /// <exception cref="ArgumentOutOfRangeException">The redelivery delay is outside the supported range.<br />重投前的等待时间超出支持范围.</exception>
    public void Subscribe<T, TConsumer>(
        string topic,
        string subscription,
        ISchema<T> schema,
        Action<ConsumerOptions<T>>? configure = null,
        bool autoAcknowledge = true,
        TimeSpan? failureDelay = null)
        where TConsumer : class, IPulsarConsumer<T>
        => Subscribe<T, TConsumer>(topic, subscription, schema, 1, configure, autoAcknowledge, failureDelay);

    /// <summary>
    /// Host a consumer with bounded concurrency. KeyShared processes messages with the same ordering key or message key sequentially.<br />
    /// 注册并发度受限的托管消费者，KeyShared 模式下排序键或消息键相同的消息会按顺序处理.
    /// </summary>
    /// <typeparam name="T">Type decoded by the schema.<br />Schema 解码后的消息类型.</typeparam>
    /// <typeparam name="TConsumer">Handler resolved from a per-delivery scope.<br />每次投递时从独立作用域解析的处理器类型.</typeparam>
    /// <param name="topic">Pulsar topic.<br />Pulsar 主题.</param>
    /// <param name="subscription">Subscription name.<br />订阅名称.</param>
    /// <param name="schema">Native decoding and schema.<br />用于解码消息的原生 Schema.</param>
    /// <param name="maxConcurrency">Number of processing workers. Exclusive and Failover require one.<br />并发处理任务数，Exclusive 和 Failover 模式下必须为 1.</param>
    /// <param name="configure">Native consumer options. New subscriptions default to Shared and Earliest.<br />设置原生消费者选项的回调，新订阅默认采用 Shared 模式并从 Earliest 位置开始消费.</param>
    /// <param name="autoAcknowledge">Confirm successful deliveries unless the handler already settled them.<br />是否在处理成功后自动确认消息，处理器已确认或请求重投时跳过自动确认.</param>
    /// <param name="failureDelay">Delay before requesting redelivery after a handler failure or missing manual acknowledgement.<br />处理失败或漏掉手动确认时，请求重投前的等待时间.</param>
    /// <exception cref="ArgumentOutOfRangeException">The worker count is less than one or the redelivery delay is outside the supported range.<br />并发处理任务数小于 1，或重投前的等待时间超出支持范围.</exception>
    /// <exception cref="ArgumentException">Concurrent processing was requested for Exclusive or Failover.<br />为 Exclusive 或 Failover 订阅设置了大于 1 的并发度.</exception>
    public void Subscribe<T, TConsumer>(
        string topic,
        string subscription,
        ISchema<T> schema,
        int maxConcurrency,
        Action<ConsumerOptions<T>>? configure = null,
        bool autoAcknowledge = true,
        TimeSpan? failureDelay = null)
        where TConsumer : class, IPulsarConsumer<T>
        => Register<T, TConsumer>(topic, subscription, schema, maxConcurrency, null, configure, autoAcknowledge, failureDelay);

    /// <summary>
    /// Register a Shared subscription with adaptive concurrency and a fixed upper limit.<br />
    /// 注册可自动调节并发度的 Shared 订阅，并设置固定的并发度上限.
    /// </summary>
    /// <typeparam name="T">Message type decoded by the schema.<br />Schema 解码后的消息类型.</typeparam>
    /// <typeparam name="TConsumer">Scoped delivery handler.<br />从作用域中解析的消息处理器类型.</typeparam>
    /// <param name="topic">Pulsar topic.<br />Pulsar 主题.</param>
    /// <param name="subscriptionName">Shared subscription name.<br />Shared 订阅的名称.</param>
    /// <param name="schema">Native schema.<br />原生 Schema.</param>
    /// <param name="maxConcurrency">Maximum concurrent handler invocations.<br />处理器的最大并发调用数.</param>
    /// <param name="tuning">Feedback and startup settings, copied at registration.<br />反馈调节和启动选项，注册时会复制这些设置.</param>
    /// <param name="configure">Optional native consumer settings. Only Shared subscriptions are supported.<br />可选的原生消费者配置回调，仅支持 Shared 模式.</param>
    /// <param name="autoAcknowledge">Confirm successful deliveries when not manually settled.<br />是否在处理成功且处理器未手动确认或请求重投时自动确认消息.</param>
    /// <param name="failureDelay">Delay before requesting redelivery after a handler failure or a missing manual acknowledgement.<br />处理失败或漏掉手动确认时，请求重投前的等待时间.</param>
    /// <exception cref="ArgumentException">The selected subscription mode is not Shared.<br />所选的订阅模式不是 Shared.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The concurrency limits, sampling settings or redelivery delay are outside the supported range.<br />并发度限制、采样设置或重投前的等待时间超出支持范围.</exception>
    public void SubscribeAdaptive<T, TConsumer>(
        string topic,
        string subscriptionName,
        ISchema<T> schema,
        int maxConcurrency,
        PulsarAutoTuneOptions tuning,
        Action<ConsumerOptions<T>>? configure = null,
        bool autoAcknowledge = true,
        TimeSpan? failureDelay = null)
        where TConsumer : class, IPulsarConsumer<T>
    {
        ArgumentNullException.ThrowIfNull(tuning);
        var snapshot = tuning with { };
        snapshot.Validate(maxConcurrency);
        Register<T, TConsumer>(topic, subscriptionName, schema, maxConcurrency, snapshot, configure, autoAcknowledge, failureDelay);
    }

    private void Register<T, TConsumer>(
        string topic,
        string subscription,
        ISchema<T> schema,
        int maxConcurrency,
        PulsarAutoTuneOptions? tuning,
        Action<ConsumerOptions<T>>? configure,
        bool autoAcknowledge,
        TimeSpan? failureDelay)
        where TConsumer : class, IPulsarConsumer<T>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        var delay = failureDelay ?? TimeSpan.FromSeconds(1);
        if (delay < TimeSpan.Zero || delay.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(failureDelay));
        }

        var options = new ConsumerOptions<T>(subscription, topic, schema)
        {
            SubscriptionType = SubscriptionType.Shared,
            InitialPosition = SubscriptionInitialPosition.Earliest,
        };
        configure?.Invoke(options);
        if (tuning != null && options.SubscriptionType != SubscriptionType.Shared)
        {
            throw new ArgumentException($"Adaptive concurrency only supports Shared subscriptions. Use Subscribe for {options.SubscriptionType}.", nameof(configure));
        }

        if (maxConcurrency > 1 && options.SubscriptionType is not (SubscriptionType.Shared or SubscriptionType.KeyShared))
        {
            throw new ArgumentException($"{options.SubscriptionType} requires a sequential consumer to preserve cumulative acknowledgement and redelivery semantics.", nameof(maxConcurrency));
        }

        Subscriptions.Add((services, name) =>
        {
            services.TryAddScoped<TConsumer>();
            services.AddSingleton<IHostedService>(sp => new PulsarConsumerService<T, TConsumer>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredKeyedService<IPulsarClient>(name),
                options,
                autoAcknowledge,
                delay,
                sp.GetService<ILogger<PulsarConsumerService<T, TConsumer>>>() ?? NullLogger<PulsarConsumerService<T, TConsumer>>.Instance,
                maxConcurrency,
                tuning));
        });
    }

    /// <summary>
    /// Pairs a schema type with its configured factory.<br />
    /// 将 Schema 对应的消息类型与已配置的生产者工厂关联.
    /// </summary>
    internal sealed record ProducerRegistration(Type MessageType, string Topic, object Schema, Func<IPulsarClient, IAsyncDisposable> Create);
}
