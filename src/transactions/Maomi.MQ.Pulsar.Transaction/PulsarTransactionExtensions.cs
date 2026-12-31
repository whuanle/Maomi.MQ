// <copyright file="PulsarTransactionExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Transaction.Database;
using Maomi.MQ.Pulsar.Transaction.Hosts;
using Maomi.MQ.Pulsar.Transaction.Inbox;
using Maomi.MQ.Pulsar.Transaction.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maomi.MQ;

/// <summary>
/// Registers Pulsar transaction services and identifies repeated deliveries.<br />
/// 注册 Pulsar 本地事务服务并识别重复投递的事件.
/// </summary>
public static class PulsarTransactionExtensions
{
    /// <summary>
    /// Stable application event ID propagated in Pulsar properties.<br />
    /// 通过 Pulsar 消息属性传递的稳定业务事件 ID.
    /// </summary>
    public const string EventIdProperty = "maomi.event.id";

    /// <summary>
    /// Build the same unambiguous deduplication scope for ADO.NET and EF Core.<br />
    /// 为 ADO.NET 和 EF Core 生成一致的去重范围，避免来源与订阅拼接后冲突.
    /// </summary>
    /// <typeparam name="T">Message type.<br />消息类型.</typeparam>
    /// <param name="context">Current delivery.<br />当前投递上下文.</param>
    /// <param name="source">Stable cluster and topic identity.<br />集群和主题的稳定标识.</param>
    /// <returns>Scope including the subscription.<br />包含订阅名的去重范围.</returns>
    public static string GetPulsarInboxScope<T>(this PulsarConsumeContext<T> context, string source)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        return FormattableString.Invariant($"{source.Length}:{source}{context.Subscription}");
    }

    /// <summary>
    /// Read the required stable ID. Missing or malformed values fail the delivery.<br />
    /// 读取稳定事件 ID，属性缺失或无效时本次消费失败.
    /// </summary>
    /// <param name="message">Native Pulsar message.<br />原生 Pulsar 消息.</param>
    /// <returns>Event ID shared by retries.<br />重试时保持不变的事件 ID.</returns>
    public static Guid GetPulsarEventId(this IMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Properties.TryGetValue(EventIdProperty, out var text) || !Guid.TryParse(text, out var id) || id == Guid.Empty)
        {
            throw new InvalidOperationException($"A non-empty GUID in '{EventIdProperty}' is required for the Pulsar inbox.");
        }

        return id;
    }

    /// <summary>
    /// Register one business database and its Pulsar routes per service provider.<br />
    /// 为当前服务容器注册一个业务数据库及其 Pulsar 路由.
    /// </summary>
    /// <param name="services">Application services.<br />应用服务集合.</param>
    /// <param name="database">SQL dialect.<br />数据库方言.</param>
    /// <param name="connectionFactory">Create a new closed connection for each call. Use the same database as the business transaction.<br />每次创建新的未打开连接，须与业务事务指向同一数据库.</param>
    /// <param name="configure">Configure producers, dispatch and retries.<br />配置生产者路由、调度和重试.</param>
    /// <returns>The service collection.<br />服务集合.</returns>
    public static IServiceCollection AddMaomiPulsarTransactions(
        this IServiceCollection services,
        PulsarDatabase database,
        Func<DbConnection> connectionFactory,
        Action<PulsarTransactionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(configure);
        if (!Enum.IsDefined(database))
        {
            throw new ArgumentOutOfRangeException(nameof(database));
        }

        if (services.Any(x => x.ServiceType == typeof(PulsarSession)))
        {
            throw new InvalidOperationException("A Pulsar transaction database is already registered.");
        }

        var settings = new PulsarTransactionOptions();
        configure(settings);
        var options = settings.Snapshot();
        services.AddSingleton(options);
        services.AddSingleton(new PulsarStore(database));
        services.AddSingleton(_ => new PulsarSession(connectionFactory));
        services.AddSingleton(sp => new RouteTable(options, sp));
        services.AddSingleton<IPulsarOutbox, PulsarOutbox>();
        services.AddSingleton<IPulsarInbox, PulsarInbox>();
        services.AddSingleton<IPulsarOutboxDispatcher, PulsarDispatcher>();
        if (options.AutoCreateTables || options.EnableDispatcher || options.Retention.HasValue)
        {
            services.AddSingleton<IHostedService, PulsarPublisherService>();
        }

        return services;
    }
}
