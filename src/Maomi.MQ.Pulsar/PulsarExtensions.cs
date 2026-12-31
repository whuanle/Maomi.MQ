// <copyright file="PulsarExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Connection;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ;

/// <summary>
/// Registers named Pulsar connections.<br />
/// 注册命名 Pulsar 连接.
/// </summary>
public static class PulsarExtensions
{
    /// <summary>
    /// Add a client, its producer catalog and its hosted subscriptions.<br />
    /// 注册客户端、生产者和托管订阅.
    /// </summary>
    /// <param name="services">Application services.<br />应用的服务集合.</param>
    /// <param name="name">Unique Pulsar connection name.<br />唯一的 Pulsar 连接名称.</param>
    /// <param name="configure">Client and topic bindings.<br />配置客户端及主题绑定的回调.</param>
    /// <returns>The service collection.<br />完成注册后的服务集合.</returns>
    /// <exception cref="InvalidOperationException">A Pulsar client or connection already uses this name.<br />已有 Pulsar 客户端或连接使用此名称.</exception>
    public static IServiceCollection AddMaomiPulsar(this IServiceCollection services, string name, Action<PulsarOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => (d.ServiceType == typeof(IPulsarConnection) || d.ServiceType == typeof(IPulsarClient)) && Equals(d.ServiceKey, name)))
        {
            throw new InvalidOperationException($"Pulsar connection '{name}' is already registered.");
        }

        var options = new PulsarOptions();
        configure(options);
        services.AddKeyedSingleton<IReadOnlyDictionary<string, PulsarOptions.ProducerRegistration>>(name, options.Producers);
        services.AddKeyedSingleton<IPulsarClient>(name, (_, _) => options.Client.Build());
        services.AddKeyedSingleton<IPulsarConnection>(name, (sp, _) =>
            new PulsarConnection(sp.GetRequiredKeyedService<IPulsarClient>(name), options.Producers));
        foreach (var register in options.Subscriptions)
        {
            register(services, name);
        }

        return services;
    }
}
