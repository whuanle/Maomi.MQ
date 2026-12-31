// <copyright file="PulsarTransactionOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Pulsar.Transaction.Outbox;

namespace Maomi.MQ;

/// <summary>
/// Local transaction settings for a single business database.<br />
/// 单个业务数据库的本地事务配置.
/// </summary>
public sealed class PulsarTransactionOptions
{
    /// <summary>
    /// Create missing tables on host startup. Disable when migrations are managed externally.<br />
    /// 宿主启动时自动建表，使用外部迁移时可关闭.
    /// </summary>
    public bool AutoCreateTables { get; set; } = true;

    /// <summary>
    /// Start the background publisher. Disable for manual dispatch or inbox-only processes.<br />
    /// 启用后台发布，手动调度或仅消费时可关闭.
    /// </summary>
    public bool EnableDispatcher { get; set; } = true;

    /// <summary>
    /// Concurrent send loops. Multiple workers may publish out of insertion order.<br />
    /// 并行发送任务数，多个任务可能改变发送顺序.
    /// </summary>
    public int Workers { get; set; } = 1;

    /// <summary>
    /// Delay between empty polls or database failures.<br />
    /// 无待发消息或数据库异常后的轮询间隔.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Maximum time to wait for a broker receipt per send.<br />
    /// 单次发送等待 Broker 回执的最长时间.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Time until another instance may reclaim a row, longer than SendTimeout.<br />
    /// 其他实例可重新领取消息前的租约时长，须大于发送超时.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Maximum attempts including the first send.<br />
    /// 含首次发送的最大尝试次数.
    /// </summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>
    /// Initial retry delay, doubled on each failure up to the configured cap.<br />
    /// 首次重试间隔，之后每次翻倍至上限.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Upper bound for retry backoff.<br />
    /// 重试退避的最大间隔.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Optional retention for successful sends and inbox entries. Keep longer than any possible replay window.<br />
    /// 已发送消息和收件记录的可选保留期，必须覆盖可能的重放窗口，默认不自动清理.
    /// </summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>
    /// Time between bounded cleanup batches when retention is enabled.<br />
    /// 开启自动清理后，每两批清理之间的间隔.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Maximum successful entries removed per table on each cleanup pass.<br />
    /// 单次自动清理在每张表最多删除的成功记录数.
    /// </summary>
    public int CleanupBatchSize { get; set; } = 500;

    /// <summary>
    /// Route factories resolved without opening a broker connection.<br />
    /// 无需访问 Broker 即可解析的路由工厂.
    /// </summary>
    internal Dictionary<string, Func<IServiceProvider, OutboxRouteBase>> Routes { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Bind a durable route to an existing named producer and its native schema.<br />
    /// 将持久化路由绑定到已注册的命名生产者及其原生 Schema.
    /// </summary>
    /// <typeparam name="T">Producer value type.<br />生产者消息类型.</typeparam>
    /// <param name="route">Stable versioned name persisted in the outbox.<br />存入发件箱的稳定路由名，建议带版本号.</param>
    /// <param name="connection">Named Pulsar connection.<br />Pulsar 连接名.</param>
    /// <param name="producer">Producer alias on this connection.<br />该连接下的生产者别名.</param>
    public void Route<T>(string route, string connection, string producer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(route.Length, 128);
        Routes.Add(route, sp => new OutboxRoute<T>(sp, connection, producer));
    }

    /// <summary>
    /// Validate and copy settings before registering services.<br />
    /// 注册服务前校验并复制配置.
    /// </summary>
    /// <returns>Validated settings.<br />已校验的配置副本.</returns>
    internal PulsarTransactionOptions Snapshot()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Workers, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Workers, 128);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
        if (Retention is { } retention)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(retention, DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch);
            ArgumentOutOfRangeException.ThrowIfLessThan(CleanupInterval, TimeSpan.FromSeconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(CleanupInterval, TimeSpan.FromMilliseconds(int.MaxValue));
            ArgumentOutOfRangeException.ThrowIfLessThan(CleanupBatchSize, 1);
        }

        foreach (var duration in new[] { PollInterval, SendTimeout, LeaseDuration, RetryDelay, MaxRetryDelay })
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(duration, TimeSpan.FromMilliseconds(int.MaxValue));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, SendTimeout);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetryDelay, RetryDelay);
        if (EnableDispatcher && Routes.Count == 0)
        {
            throw new InvalidOperationException("Register a Pulsar outbox route or disable the dispatcher.");
        }

        var copy = (PulsarTransactionOptions)MemberwiseClone();
        copy.Routes = new(Routes, StringComparer.Ordinal);
        return copy;
    }
}
