// <copyright file="KafkaExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ;

/// <summary>
/// Kafka service registration.<br />
/// Kafka 服务注册扩展.
/// </summary>
public static class KafkaExtensions
{
    /// <summary>
    /// Add one Kafka cluster, its keyed producers and its hosted subscriptions.<br />
    /// 注册一个 Kafka 集群、按连接名区分的生产者及由宿主运行的订阅.
    /// </summary>
    /// <param name="services">Application services.<br />应用程序的服务集合.</param>
    /// <param name="name">Kafka connection name, case-sensitive.<br />Kafka 连接名称，区分大小写.</param>
    /// <param name="configure">Cluster and topic bindings.<br />配置集群及主题绑定的委托.</param>
    /// <returns>The service collection.<br />服务集合.</returns>
    public static IServiceCollection AddMaomiKafka(this IServiceCollection services, string name, Action<KafkaOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(s => s.ServiceType == typeof(KafkaOptions) && Equals(s.ServiceKey, name)))
        {
            throw new InvalidOperationException($"Kafka connection '{name}' already exists.");
        }

        var options = new KafkaOptions();
        configure(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Client.BootstrapServers);
        options.Register(services, name);
        return services.AddKeyedSingleton(name, options);
    }
}
