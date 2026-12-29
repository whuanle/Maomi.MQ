// <copyright file="ITransactionCleanupLock.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;

namespace Maomi.MQ.Transaction.Database;

/// <summary>Serializes retention scans across processes sharing the same transaction tables.</summary>
public interface ITransactionCleanupLock
{
    /// <summary>Attempts to own this cleanup pass without waiting for another node.</summary>
    /// <param name="command">Command on a connection reserved for this pass.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if this session acquired the lock.</returns>
    Task<bool> TryAcquireCleanupLockAsync(DbCommand command, CancellationToken cancellationToken);

    /// <summary>Releases the cleanup lock on its original connection.</summary>
    /// <param name="command">Command on the connection that acquired the lock.</param>
    /// <returns>The asynchronous release operation.</returns>
    Task ReleaseCleanupLockAsync(DbCommand command);
}
