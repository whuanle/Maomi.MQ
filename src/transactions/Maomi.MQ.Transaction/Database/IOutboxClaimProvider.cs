// <copyright file="IOutboxClaimProvider.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;

namespace Maomi.MQ.Transaction.Database;

/// <summary>Optional support for returning claimed rows directly from the lease update.</summary>
public interface IOutboxClaimProvider
{
    /// <summary>Claims due messages in the caller's transaction. Publish only after commit.</summary>
    /// <param name="command">Command enlisted in the claim transaction.</param>
    /// <param name="lockId">Unique lease identifier.</param>
    /// <param name="now">Current UTC time.</param>
    /// <param name="lockTimeout">Lease duration.</param>
    /// <param name="maxRetry">Attempt limit.</param>
    /// <param name="take">Maximum number of messages.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The messages claimed by this update.</returns>
    Task<IReadOnlyList<OutboxMessageEntity>> ClaimOutboxBatchAsync(
        DbCommand command,
        string lockId,
        DateTimeOffset now,
        TimeSpan lockTimeout,
        int maxRetry,
        int take,
        CancellationToken cancellationToken = default);
}
