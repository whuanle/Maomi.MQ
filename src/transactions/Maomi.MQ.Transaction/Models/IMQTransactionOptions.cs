// <copyright file="MQTransactionOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data.Common;
using System.Text.Json;

namespace Maomi.MQ.Transaction.Models;

/// <summary>
/// Options.
/// </summary>
public interface IMQTransactionOptions
{
    /// <summary>
    /// Create database connection.
    /// </summary>
    public Func<IServiceProvider, DbConnection> Connection { get; }

    /// <summary>
    /// Provider name used to resolve SQL implementation.
    /// </summary>
    public string ProviderName { get; }

    /// <summary>
    /// Node id used for distributed lock records.
    /// </summary>
    public string NodeId { get; }

    /// <summary>
    /// Json serializer options for serializing and deserializing message properties.
    /// </summary>
    public JsonSerializerOptions JsonSerializerOptions { get; }

    /// <summary>
    /// Publisher options.
    /// </summary>
    public MQPublisherTransactionOptions Publisher { get; }

    /// <summary>
    /// Consumer options.
    /// </summary>
    public MQConsumerTransactionOptions Consumer { get; }

    /// <summary>
    /// Cleanup options.
    /// </summary>
    public MQTransactionCleanupOptions Cleanup { get; }

    /// <summary>
    /// Automatically create table.
    /// </summary>
    public bool AutoCreateTable { get; }
}

/// <summary>
/// Options.
/// </summary>
public class MQTransactionOptions : IMQTransactionOptions
{
    /// <summary>
    /// Create database connection.
    /// </summary>
    public Func<IServiceProvider, DbConnection> Connection { get; set; } = default!;

    /// <summary>
    /// Provider name used to resolve SQL implementation.
    /// </summary>
    public string ProviderName { get; set; } = string.Empty;

    /// <summary>
    /// Node id used for distributed lock records.
    /// </summary>
    public string NodeId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Json serializer options for serializing and deserializing message properties.
    /// </summary>
    public JsonSerializerOptions JsonSerializerOptions { get; set; } = new();

    /// <summary>
    /// Publisher options.
    /// </summary>
    public MQPublisherTransactionOptions Publisher { get; set; } = new();

    /// <summary>
    /// Consumer options.
    /// </summary>
    public MQConsumerTransactionOptions Consumer { get; set; } = new();

    /// <summary>
    /// Cleanup options.
    /// </summary>
    public MQTransactionCleanupOptions Cleanup { get; set; } = new();

    /// <summary>
    /// Automatically create table.
    /// </summary>
    public bool AutoCreateTable { get; set; } = false;
}

/// <summary>
/// Retry policy factory delegate.
/// </summary>
/// <param name="serviceProvider"></param>
/// <param name="queue"></param>
/// <param name="messageHeader"></param>
/// <param name="retryCount"></param>
/// <returns>The waiting time for retrying.</returns>
public delegate TimeSpan RetryPolicyFactory(IServiceProvider serviceProvider, string queue, MessageHeader messageHeader, int retryCount);
