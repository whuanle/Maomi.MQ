// <copyright file="TransactionProbe.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests;

/// <summary>
/// Resolve production inbox and outbox services without starting a dispatcher or contacting a broker.<br />
/// 使用正式的收发件箱服务，测试期间关闭调度器，不连接消息服务器.
/// </summary>
internal sealed class TransactionProbe : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    internal TransactionProbe(string connectionString = "Host=localhost;Database=maomi_ef_offline")
    {
        _services = new ServiceCollection()
            .AddMaomiPulsar("shop", pulsar =>
                pulsar.Producer("events", "persistent://public/default/ef-orders", Schema.String))
            .AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(connectionString), options =>
            {
                options.AutoCreateTables = false;
                options.EnableDispatcher = false;
                options.Route<string>("orders", "shop", "events");
                options.Route<string>("receipts", "shop", "events");
            })
            .BuildServiceProvider();
    }

    internal IPulsarInbox Inbox => _services.GetRequiredService<IPulsarInbox>();

    internal IPulsarOutbox Outbox => _services.GetRequiredService<IPulsarOutbox>();

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}
