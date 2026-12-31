// <copyright file="IPulsarOutboxDispatcher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Operations for hosted or manually driven Pulsar message tables.<br />
/// Pulsar 消息表的托管或手动调度操作.
/// </summary>
public interface IPulsarOutboxDispatcher
{
    /// <summary>
    /// Create missing tables and indexes before accepting business traffic.<br />
    /// 在接收业务流量前创建缺失的表和索引.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>Task for table initialization.<br />初始化消息表的任务.</returns>
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Claim at most one ready row and await its send result. Returns false when no row is ready.<br />
    /// 至多领取一条到期消息并等待发送结果，没有可领取的消息时返回 false.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>Whether a row was claimed, including failed sends.<br />是否领取到记录，发送失败也计入.</returns>
    Task<bool> DispatchOnceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reset an exhausted event for another attempt without changing its ID.<br />
    /// 重置已耗尽重试次数的事件，保留原事件 ID.
    /// </summary>
    /// <param name="eventId">Stable event ID.<br />稳定事件 ID.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>True when a terminal event was reset.<br />重置终止事件成功时返回 true.</returns>
    Task<bool> ReplayAsync(Guid eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete at most take old successful rows per table. Keep the window longer than every possible replay.<br />
    /// 每张表至多删除指定条数的过期成功记录，保留期须覆盖全部可能的重放.
    /// </summary>
    /// <param name="before">Exclusive retention cutoff.<br />清理该时刻之前的记录.</param>
    /// <param name="take">Maximum deletions per table.<br />每张表最多删除的条数.</param>
    /// <param name="cancellationToken">Cancellation token.<br />取消令牌.</param>
    /// <returns>Total rows deleted.<br />删除的总行数.</returns>
    Task<int> CleanupAsync(DateTimeOffset before, int take = 500, CancellationToken cancellationToken = default);
}
