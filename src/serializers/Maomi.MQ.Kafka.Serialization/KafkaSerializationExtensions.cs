// <copyright file="KafkaSerializationExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ;

/// <summary>
/// Register typed Kafka values with a shared message serializer.<br />
/// 使用共享消息序列化器注册强类型 Kafka 消息值.
/// </summary>
public static class KafkaSerializationExtensions
{
    /// <summary>
    /// Register a producer with a value serializer.<br />
    /// 注册使用指定值序列化器的生产者.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />键类型.</typeparam>
    /// <typeparam name="TValue">Message type.<br />消息类型.</typeparam>
    /// <param name="options">Cluster options.<br />集群配置.</param>
    /// <param name="serializer">Value serializer.<br />值序列化器.</param>
    /// <param name="configure">Producer configuration.<br />生产者配置.</param>
    /// <param name="configureBuilder">Additional native settings such as key serialization.<br />键序列化等原生配置.</param>
    public static void AddProducer<TKey, TValue>(
        this KafkaOptions options,
        IMessageSerializer serializer,
        Action<ProducerConfig>? configure = null,
        Action<ProducerBuilder<TKey, TValue>>? configureBuilder = null)
    {
        var adapter = new KafkaMessageSerializer<TValue>(serializer);
        options.AddProducer<TKey, TValue>(configure, builder =>
        {
            builder.SetValueSerializer(adapter);
            configureBuilder?.Invoke(builder);
        });
    }

    /// <summary>
    /// Subscribe to individual records with a value deserializer.<br />
    /// 使用指定值反序列化器逐条消费.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />键类型.</typeparam>
    /// <typeparam name="TValue">Message type.<br />消息类型.</typeparam>
    /// <typeparam name="THandler">Handler type.<br />处理器类型.</typeparam>
    /// <param name="options">Cluster options.<br />集群配置.</param>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="groupId">Consumer group.<br />消费组.</param>
    /// <param name="serializer">Value serializer.<br />值序列化器.</param>
    /// <param name="configure">Subscription settings.<br />订阅配置.</param>
    public static void Subscribe<TKey, TValue, THandler>(
        this KafkaOptions options,
        string topic,
        string groupId,
        IMessageSerializer serializer,
        Action<KafkaSubscription<TKey, TValue>>? configure = null)
        where THandler : class, IKafkaConsumer<TKey, TValue>
        => options.Subscribe<TKey, TValue, THandler>(topic, groupId, WithSerializer<TKey, TValue>(serializer, configure));

    /// <summary>
    /// Subscribe to batches with a value deserializer.<br />
    /// 使用指定值反序列化器批量消费.
    /// </summary>
    /// <typeparam name="TKey">Kafka key type.<br />键类型.</typeparam>
    /// <typeparam name="TValue">Message type.<br />消息类型.</typeparam>
    /// <typeparam name="THandler">Handler type.<br />处理器类型.</typeparam>
    /// <param name="options">Cluster options.<br />集群配置.</param>
    /// <param name="topic">Topic name.<br />主题名称.</param>
    /// <param name="groupId">Consumer group.<br />消费组.</param>
    /// <param name="serializer">Value serializer.<br />值序列化器.</param>
    /// <param name="configure">Subscription settings.<br />订阅配置.</param>
    public static void SubscribeBatch<TKey, TValue, THandler>(
        this KafkaOptions options,
        string topic,
        string groupId,
        IMessageSerializer serializer,
        Action<KafkaSubscription<TKey, TValue>>? configure = null)
        where THandler : class, IKafkaBatchConsumer<TKey, TValue>
        => options.SubscribeBatch<TKey, TValue, THandler>(topic, groupId, WithSerializer<TKey, TValue>(serializer, configure));

    private static Action<KafkaSubscription<TKey, TValue>> WithSerializer<TKey, TValue>(
        IMessageSerializer serializer,
        Action<KafkaSubscription<TKey, TValue>>? configure)
    {
        var adapter = new KafkaMessageSerializer<TValue>(serializer);
        return subscription =>
        {
            configure?.Invoke(subscription);
            subscription.ConfigureBuilder += builder => builder.SetValueDeserializer(adapter);
        };
    }
}
