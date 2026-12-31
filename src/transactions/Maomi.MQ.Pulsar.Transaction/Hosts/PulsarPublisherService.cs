// <copyright file="PulsarPublisherService.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Pulsar.Transaction.Hosts;

/// <summary>
/// Initializes message tables and drives the configured number of independent publishers.<br />
/// 初始化消息表并按配置启动独立发布任务.
/// </summary>
internal sealed class PulsarPublisherService(
    IPulsarOutboxDispatcher dispatcher,
    PulsarTransactionOptions options,
    ILogger<PulsarPublisherService>? logger = null) : BackgroundService
{
    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.AutoCreateTables)
        {
            await dispatcher.EnsureCreatedAsync(cancellationToken);
        }

        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tasks = new List<Task>();
        if (options.EnableDispatcher)
        {
            for (var i = 0; i < options.Workers; i++)
            {
                tasks.Add(PublishAsync(stoppingToken));
            }
        }

        if (options.Retention is { } retention)
        {
            tasks.Add(CleanupAsync(retention, stoppingToken));
        }

        return Task.WhenAll(tasks);
    }

    private async Task CleanupAsync(TimeSpan retention, CancellationToken token)
    {
        using var timer = new PeriodicTimer(options.CleanupInterval);
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                await dispatcher.CleanupAsync(DateTimeOffset.UtcNow - retention, options.CleanupBatchSize, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger?.LogError(ex, "Pulsar message table cleanup failed. Retrying on the next tick.");
            }
        }
    }

    private async Task PublishAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (await dispatcher.DispatchOnceAsync(token))
                {
                    continue;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger?.LogError(ex, "Pulsar outbox dispatch failed. Retrying after the poll interval.");
            }

            await Task.Delay(options.PollInterval, token);
        }
    }
}
