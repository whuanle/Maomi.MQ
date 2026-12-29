// <copyright file="IOutboxBatchProvider.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;

namespace Maomi.MQ.Transaction.Database;

/// <summary>Optional, atomic write-back for a group of broker-confirmed messages.</summary>
public interface IOutboxBatchProvider
{
    /// <summary>Completes only confirmed IDs still owned by the given dispatch lease.</summary>
    /// <param name="command">An open database command.</param>
    /// <param name="lockId">Unique lease for this batch.</param>
    /// <param name="messageIds">Confirmed message IDs.</param>
    /// <param name="now">UTC completion time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of rows updated.</returns>
    Task<int> MarkConfirmedAsync(
        DbCommand command,
        string lockId,
        IReadOnlyList<long> messageIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}
