// <copyright file="PulsarEfCoreExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maomi.MQ;

/// <summary>
/// Use the same relational transaction for Pulsar message records and EF Core business changes.<br />
/// 在同一个关系数据库事务中写入 Pulsar 消息记录和 EF Core 业务变更.
/// </summary>
public static class PulsarEfCoreExtensions
{
    /// <summary>
    /// Enqueue a message in the current EF Core transaction. The caller owns the transaction.<br />
    /// 在 EF Core 当前事务中写入待发送消息，由调用方管理事务.
    /// </summary>
    /// <typeparam name="T">Message type.<br />消息类型.</typeparam>
    /// <param name="outbox">Pulsar outbox.<br />Pulsar 发件箱.</param>
    /// <param name="context">Business context with an explicit transaction.<br />已显式开启事务的业务上下文.</param>
    /// <param name="route">Configured route name.<br />已配置的路由名称.</param>
    /// <param name="value">Message value.<br />消息内容.</param>
    /// <param name="metadata">Optional message metadata.<br />可选的消息元数据.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>The enqueued event ID.<br />已写入发件箱的事件标识.</returns>
    /// <exception cref="InvalidOperationException">The context has no active local transaction.<br />上下文没有有效的本地事务.</exception>
    public static Task<Guid> EnqueueAsync<T>(
        this IPulsarOutbox outbox,
        DbContext context,
        string route,
        T value,
        PulsarOutboxMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        cancellationToken.ThrowIfCancellationRequested();
        return outbox.EnqueueAsync(CurrentTransaction(context), route, value, metadata, cancellationToken);
    }

    /// <summary>
    /// Attempt to register an event in the caller's current EF Core transaction.<br />
    /// 尝试在调用方当前的 EF Core 事务中登记消费记录.
    /// </summary>
    /// <param name="inbox">Pulsar inbox.<br />Pulsar 收件箱.</param>
    /// <param name="context">Business context with an explicit transaction.<br />已显式开启事务的业务上下文.</param>
    /// <param name="scope">Stable deduplication scope.<br />稳定的消费去重范围.</param>
    /// <param name="eventId">Original event ID.<br />原始事件标识.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>True if this transaction registered the event, false for a duplicate.<br />登记成功时返回 true，重复事件返回 false.</returns>
    /// <exception cref="InvalidOperationException">The context has no active local transaction.<br />上下文没有有效的本地事务.</exception>
    public static Task<bool> TryEnterAsync(
        this IPulsarInbox inbox,
        DbContext context,
        string scope,
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        cancellationToken.ThrowIfCancellationRequested();
        return inbox.TryEnterAsync(CurrentTransaction(context), scope, eventId, cancellationToken);
    }

    /// <summary>
    /// Deduplicate an event and save its business changes in a single local transaction.<br />
    /// 在同一个本地事务中完成事件去重并保存业务变更.
    /// </summary>
    /// <typeparam name="TContext">Business context type.<br />业务上下文类型.</typeparam>
    /// <param name="inbox">Pulsar inbox.<br />Pulsar 收件箱.</param>
    /// <param name="factory">Factory providing a fresh context for this delivery.<br />为本次投递创建独立上下文的工厂.</param>
    /// <param name="scope">Stable deduplication scope.<br />稳定的消费去重范围.</param>
    /// <param name="eventId">Original event ID.<br />原始事件标识.</param>
    /// <param name="handle">Apply changes through the supplied context without ending its transaction.<br />使用传入的上下文修改业务数据，保留其事务供框架提交.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>True after commit, false when a duplicate is skipped.<br />提交成功返回 true，跳过重复事件返回 false.</returns>
    /// <remarks>The context is disposed after every attempt. Acknowledge the message only after a successful return.<br />每次尝试结束后都会释放上下文，仅在方法正常返回后确认消息.</remarks>
    /// <exception cref="InvalidOperationException">The factory returned a used context or the handler changed the transaction.<br />工厂返回了已使用的上下文，或处理器更换了事务.</exception>
    public static async Task<bool> ConsumeOnceAsync<TContext>(
        this IPulsarInbox inbox,
        IDbContextFactory<TContext> factory,
        string scope,
        Guid eventId,
        Func<TContext, CancellationToken, Task> handle,
        CancellationToken cancellationToken = default)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(inbox);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(handle);
        cancellationToken.ThrowIfCancellationRequested();

        await using var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (context.Database.CurrentTransaction != null || context.ChangeTracker.Entries().Any())
        {
            throw new InvalidOperationException("Pulsar inbox processing requires a fresh DbContext with no tracked entities or active transaction.");
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await inbox.TryEnterAsync(context, scope, eventId, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await handle(context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(context.Database.CurrentTransaction, transaction))
            {
                throw new InvalidOperationException("The Pulsar inbox handler must leave its EF Core transaction active.");
            }

            await context.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception failure)
        {
            if (ReferenceEquals(context.Database.CurrentTransaction, transaction))
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackFailure)
                {
                    throw new AggregateException(failure, rollbackFailure);
                }
            }

            throw;
        }
    }

    private static DbTransaction CurrentTransaction(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var transaction = context.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Begin an explicit EF Core transaction before using the Pulsar outbox or inbox.");
        if (transaction.Connection is not { State: ConnectionState.Open } connection ||
            !ReferenceEquals(connection, context.Database.GetDbConnection()))
        {
            throw new InvalidOperationException("The transaction must belong to this DbContext's open database connection.");
        }

        return transaction;
    }
}
