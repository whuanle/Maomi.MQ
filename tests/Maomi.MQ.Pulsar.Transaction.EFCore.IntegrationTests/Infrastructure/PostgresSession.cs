// <copyright file="PostgresSession.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests;

/// <summary>
/// Opt in to PostgreSQL tests only when a test connection has been configured.<br />
/// 仅在已配置测试连接时运行 PostgreSQL 集成测试.
/// </summary>
internal sealed class PostgresFactAttribute : FactAttribute
{
    internal const string Variable = "MAOMI_PULSAR_TX_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to run PostgreSQL transaction tests.";
    }
}

/// <summary>
/// A dedicated, unpooled session owns all three temporary tables.<br />
/// 独立的非池化会话独占三个临时表，关闭连接时由 PostgreSQL 自动清理.
/// </summary>
internal sealed class PostgresSession : IDbContextFactory<BusinessContext>, IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    internal PostgresSession()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable))
        {
            Pooling = false,
            SearchPath = "pg_temp",
        };
        ConnectionString = settings.ConnectionString;
        _connection = new NpgsqlConnection(ConnectionString);
    }

    internal string ConnectionString { get; }

    internal async Task OpenAsync()
    {
        await _connection.OpenAsync();
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            CREATE TEMP TABLE ef_effect (id uuid PRIMARY KEY);
            CREATE TEMP TABLE maomi_pulsar_outbox (
                id varchar(32) PRIMARY KEY, route text NOT NULL, body text NOT NULL,
                status smallint NOT NULL, attempts int NOT NULL, created_at bigint NOT NULL, retry_at bigint);
            CREATE TEMP TABLE maomi_pulsar_inbox (
                scope_id varchar(64) NOT NULL, id varchar(32) NOT NULL, consumed_at bigint NOT NULL,
                PRIMARY KEY (scope_id, id));
            """;
        await command.ExecuteNonQueryAsync();
    }

    public BusinessContext CreateDbContext() => new(_connection);

    internal async Task<(long Effects, long Outbox, long Inbox)> CountsAsync()
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM pg_temp.ef_effect),
                   (SELECT COUNT(*) FROM pg_temp.maomi_pulsar_outbox),
                   (SELECT COUNT(*) FROM pg_temp.maomi_pulsar_inbox);
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

internal sealed class BusinessContext(NpgsqlConnection connection)
    : DbContext(new DbContextOptionsBuilder<BusinessContext>().UseNpgsql(connection).Options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Effect>().ToTable("ef_effect", "pg_temp")
            .Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
    }
}

internal sealed record Effect(Guid Id);
