// <copyright file="PulsarSession.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Data;
using System.Data.Common;

namespace Maomi.MQ.Pulsar.Transaction.Database;

/// <summary>
/// Owns worker connections, never the caller's business connection.<br />
/// 管理调度器的连接，不接管业务方的连接.
/// </summary>
internal sealed class PulsarSession
{
    private readonly Func<DbConnection> _factory;
    private readonly Type _type;
    private readonly string _database;
    private readonly string _server;

    /// <summary>
    /// Initializes a new instance of the <see cref="PulsarSession"/> class.<br />
    /// 初始化 <see cref="PulsarSession"/> 类的新实例.
    /// </summary>
    /// <param name="factory">Factory for closed connections.<br />创建未打开连接的工厂.</param>
    internal PulsarSession(Func<DbConnection> factory)
    {
        _factory = factory;
        using var sample = factory();
        _type = sample.GetType();
        _database = sample.Database;
        _server = sample.DataSource;
        ArgumentException.ThrowIfNullOrWhiteSpace(_database);
    }

    /// <summary>
    /// Reject detached transactions and accidental cross-database writes.<br />
    /// 拒绝已结束的事务和误用其他数据库的写入.
    /// </summary>
    /// <param name="transaction">Business transaction.<br />业务事务.</param>
    internal void Check(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        CheckConnection(transaction.Connection);
    }

    /// <summary>
    /// Open a short-lived connection for an independent operation.<br />
    /// 为一次独立操作打开短生命周期连接.
    /// </summary>
    /// <param name="token">Cancellation token.<br />取消令牌.</param>
    /// <returns>Opened connection.<br />已打开的连接.</returns>
    internal async Task<DbConnection> OpenAsync(CancellationToken token)
    {
        var connection = _factory();
        try
        {
            await connection.OpenAsync(token);
            CheckConnection(connection);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void CheckConnection(DbConnection? connection)
    {
        if (connection?.State != ConnectionState.Open || connection.GetType() != _type ||
            connection.Database != _database || connection.DataSource != _server)
        {
            throw new InvalidOperationException("Use an active transaction on the configured Pulsar message database.");
        }
    }
}
