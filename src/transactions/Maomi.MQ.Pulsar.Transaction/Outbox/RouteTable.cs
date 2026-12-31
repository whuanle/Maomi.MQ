// <copyright file="RouteTable.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// Immutable route lookup shared by writers and workers.<br />
/// 写入方和调度器共享的只读路由表.
/// </summary>
internal sealed class RouteTable(PulsarTransactionOptions options, IServiceProvider services)
{
    private readonly Dictionary<string, OutboxRouteBase> _routes = options.Routes.ToDictionary(x => x.Key, x => x.Value(services), StringComparer.Ordinal);

    /// <summary>
    /// Resolve the durable name without falling back to another producer.<br />
    /// 按持久化名称解析路由，禁止回退到其他生产者.
    /// </summary>
    /// <param name="route">Route name.<br />路由名.</param>
    /// <returns>Configured binding.<br />已配置的路由绑定.</returns>
    internal OutboxRouteBase Get(string route) => _routes.TryGetValue(route, out var binding)
        ? binding
        : throw new InvalidOperationException($"Unknown Pulsar outbox route '{route}'.");
}
