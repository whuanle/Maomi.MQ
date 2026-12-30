// <copyright file="Program.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);
var topic = builder.Configuration["MAOMI_PULSAR_TOPIC"] ?? "persistent://public/default/maomi-orders";
var url = builder.Configuration["MAOMI_PULSAR_URL"] ?? "pulsar://127.0.0.1:6650";

builder.Services.AddMaomiPulsar("events", options =>
{
    options.Client.ServiceUrl(new Uri(url));
    options.Producer("orders", topic, Schema.String, producer => producer.MaxPendingMessages = 1024);
    options.Subscribe<string, OrderConsumer>(topic, "order-history", Schema.String, maxConcurrency: 4, configure: consumer =>
    {
        consumer.SubscriptionType = SubscriptionType.KeyShared;
        consumer.AllowOutOfOrderDeliver = false;
    }, autoAcknowledge: false);
});
builder.Services.AddHostedService<OrderPublisher>();
await builder.Build().RunAsync();

internal sealed class OrderPublisher(
    [FromKeyedServices("events")] IPulsarConnection connection,
    ILogger<OrderPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var producer = connection.GetProducer<string>("orders");
        var orders = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        foreach (var state in new[] { "created", "paid", "shipped" })
        {
            await Task.WhenAll(orders.Select(async order =>
            {
                var metadata = new MessageMetadata { Key = order, ["origin"] = "order-service" };
                var id = await producer.SendAsync(state, metadata, stoppingToken);
                logger.LogInformation("Published {Order} {State} as {MessageId}", order, state, id);
            }));
        }
    }
}

internal sealed class OrderConsumer(ILogger<OrderConsumer> logger) : IPulsarConsumer<string>
{
    public async Task ConsumeAsync(PulsarConsumeContext<string> context)
    {
        var message = context.Message;
        message.Properties.TryGetValue("origin", out var origin);
        logger.LogInformation("Observed {Order} {State} from {Origin}, message {MessageId}",
            message.Key, message.Value(), origin, message.MessageId);
        await context.AcknowledgeAsync();
    }
}
