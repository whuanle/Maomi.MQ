// <copyright file="PulsarFastEndpointsExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maomi.MQ.Pulsar.FastEndpoints;

/// <summary>
/// Adds FastEndpoints support to existing Pulsar subscriptions.<br />
/// 为现有 Pulsar 订阅添加 FastEndpoints 支持.
/// </summary>
public static class PulsarFastEndpointsExtensions
{
    /// <summary>
    /// Register the scoped delivery context. Register typed command and event handlers separately.<br />
    /// 注册投递作用域上下文，命令与事件处理器由应用按接口类型单独注册.
    /// </summary>
    /// <param name="services">Host services.<br />宿主的服务集合.</param>
    /// <returns>The same service collection.<br />原服务集合.</returns>
    public static IServiceCollection AddPulsarFastEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped(typeof(PulsarFastEndpointsContext<>));
        return services;
    }
}
