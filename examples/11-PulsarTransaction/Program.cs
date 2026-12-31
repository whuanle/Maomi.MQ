// <copyright file="Program.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

var builder = Host.CreateApplicationBuilder(args);
var cs = builder.Configuration["MAOMI_PULSAR_TX_POSTGRES"] ?? throw new InvalidOperationException("Set MAOMI_PULSAR_TX_POSTGRES to a dedicated test database.");
var topic = builder.Configuration["MAOMI_PULSAR_TOPIC"] ?? "persistent://public/default/maomi-tx-orders";
var url = builder.Configuration["MAOMI_PULSAR_URL"] ?? "pulsar://127.0.0.1:6650";
var order = new Order(Guid.NewGuid(), topic);
builder.Services.AddSingleton(order);
builder.Services.AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(cs), options =>
{
    options.Route<string>("order.created.v1", "shop", "orders");
});
builder.Services.AddMaomiPulsar("shop", options =>
{
    options.Client.ServiceUrl(new Uri(url));
    options.Producer("orders", topic, Schema.String);
    options.Subscribe<string, OrderHandler>(topic, "fulfillment", Schema.String, maxConcurrency: 4,
        configure: consumer => consumer.SubscriptionType = SubscriptionType.KeyShared);
});

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var token = timeout.Token;
await using var db = new NpgsqlConnection(cs);
await db.OpenAsync(token);
await using var command = new NpgsqlCommand("""
    CREATE TABLE IF NOT EXISTS sample_pulsar_orders (
        id uuid PRIMARY KEY, processed integer NOT NULL DEFAULT 0
    )
    """, db);
await command.ExecuteNonQueryAsync(token);
using var host = builder.Build();
await host.StartAsync(token);
try
{
    // No Pulsar network calls in this transaction.
    // 本地事务内仅写业务表和发件箱，不访问 Pulsar.
    var outbox = host.Services.GetRequiredService<IPulsarOutbox>();
    await using (var tx = await db.BeginTransactionAsync(token))
    {
        command.Transaction = tx;
        command.CommandText = "INSERT INTO sample_pulsar_orders(id) VALUES (@id)";
        command.Parameters.AddWithValue("id", order.Id);
        await command.ExecuteNonQueryAsync(token);
        var id = order.Id.ToString("N");
        var eventId = await outbox.EnqueueAsync(tx, "order.created.v1", id, new PulsarOutboxMetadata { Key = id }, token);
        await tx.CommitAsync(token);
        Console.WriteLine($"Committed order {id}, event {eventId:N}");
    }

    await order.Processed.Task.WaitAsync(token);
    command.Transaction = null;
    command.CommandText = "SELECT processed FROM sample_pulsar_orders WHERE id=@id";
    var count = (int)(await command.ExecuteScalarAsync(token))!;
    Console.WriteLine($"Order {order.Id:N} processed {count} time(s).");
    if (count != 1)
    {
        throw new InvalidOperationException("The order must be processed once.");
    }
}
finally
{
    await host.StopAsync(TimeSpan.FromSeconds(10));
}

internal sealed record Order(Guid Id, string Topic)
{
    public TaskCompletionSource Processed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class OrderHandler(IPulsarInbox inbox, Order sample) : IPulsarConsumer<string>
{
    public async Task ConsumeAsync(PulsarConsumeContext<string> context)
    {
        var orderId = Guid.Parse(context.Message.Value());
        // Commit the counter and the inbox entry before allowing automatic acknowledgement.
        // 业务计数与收件箱标记一起提交，正常返回后由宿主确认消息.
        await inbox.ConsumeOnceAsync(context, $"shop/{sample.Topic}", async (tx, ct) =>
        {
            await using var command = tx.Connection!.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "UPDATE sample_pulsar_orders SET processed=processed+1 WHERE id=@id";
            command.Parameters.Add(new NpgsqlParameter("id", orderId));
            if (await command.ExecuteNonQueryAsync(ct) != 1)
            {
                throw new InvalidOperationException("Unknown order.");
            }
        });

        if (orderId == sample.Id)
        {
            sample.Processed.TrySetResult();
        }
    }
}
