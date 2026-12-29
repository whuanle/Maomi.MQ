// <copyright file="MQPublisherTransactionOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Transaction.Models;

/// <summary>
/// Publisher transaction options.
/// </summary>
public class MQPublisherTransactionOptions
{
    /// <summary>
    /// Outbox table name.
    /// </summary>
    public string TableName { get; init; } = "mq_publisher";

    /// <summary>
    /// Stop automatic delivery after this many failed attempts, including immediate publication.
    /// </summary>
    public int MaxRetry { get; init; } = 5;

    /// <summary>
    /// The message content will be recorded in the database. It is recommended to use this feature only in debug mode.
    /// </summary>
    public bool DisplayMessageText { get; init; } = false;

    /// <summary>
    /// Retry interval factory for publisher.
    /// </summary>
    public RetryPolicyFactory RetryInterval { get; init; } = static (_, _, _, retryCount) =>
        TimeSpan.FromSeconds(retryCount switch
        {
            <= 1 => 1,
            2 => 2,
            3 => 4,
            4 => 8,
            5 => 16,
            _ => 29,
        });

    /// <summary>
    /// Interval for scanning the database.
    /// </summary>
    public TimeSpan ScanDbInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Lock timeout for an outbox message in processing state.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum count of messages fetched per polling loop.
    /// </summary>
    public int MaxFetchCountPerLoop { get; init; } = 20;

    /// <summary>
    /// Number of independent dispatch loops, each with its own scope, connection and channel.
    /// </summary>
    public int DispatchConcurrency { get; init; } = 1;

    /// <summary>
    /// Maximum confirmed messages per database update on providers with batch support.
    /// A crash before this update can replay confirmed messages. Use one to minimize that window.
    /// </summary>
    public int ConfirmBatchSize { get; init; } = 8;

    /// <summary>
    /// Maximum length of the stored error message.
    /// </summary>
    public int MaxErrorLength { get; init; } = 512;
}
