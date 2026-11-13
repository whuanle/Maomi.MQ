# Maomi.MQ.RabbitMQ.FastEndpoints 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包把 FastEndpoints 的 `IEvent` / `ICommand` handler 接入 Maomi.MQ 消费流程。它依赖 `Maomi.MQ.RabbitMQ`。

## 功能清单

- 扫描带 `[FastEndpointsConsumer]` 的 FastEndpoints `IEvent` / `ICommand` 消息类型。
- 将事件/命令映射为 Maomi.MQ consumer，并调用 FastEndpoints 对应的 handler。
- 提供 `FastEndpointsTypeFilter`，可与基础消费者、事件总线 filter 一起注册。
- 提供 FastEndpoints 风格的 MQ Event/Command 包装器用于发布消息。
- 支持消费者拦截器和事件 middleware 扩展点。
- 依赖 `Maomi.MQ.RabbitMQ`；Web 管道、FastEndpoints handler 注册及 endpoint hosting 仍由应用负责。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.RabbitMQ.FastEndpoints
```

## 注册 type filter

将 `FastEndpointsTypeFilter` 与 RabbitMQ 包的默认消费者过滤器一起传给 `AddMaomiMQ`：

```csharp
using FastEndpoints;
using Maomi.MQ;
using Maomi.MQ.Consumer;
using Maomi.MQ.EventBus;

builder.Services.AddFastEndpoints();

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
}, [typeof(Program).Assembly],
[
    new ConsumerTypeFilter(),
    new EventBusTypeFilter(),
    new FastEndpointsTypeFilter()
]);
```

ASP.NET Core 管道还需按 FastEndpoints 本身要求调用 `app.UseFastEndpoints()`。

## 定义消息和 handler

```csharp
using FastEndpoints;

[FastEndpointsConsumer("orders.created", Qos = 1)]
public sealed class OrderCreated : IEvent
{
    public long OrderId { get; set; }
}

public sealed class OrderCreatedHandler : IEventHandler<OrderCreated>
{
    public Task HandleAsync(OrderCreated eventModel, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Order {eventModel.OrderId}");
        return Task.CompletedTask;
    }
}
```

可使用该包提供的 `FastEndpointsMqEvent<TEvent>` / `FastEndpointsMqCommand<TCommand>` 包装器按 FastEndpoints 风格发布。也可以通过 `IMessagePublisher` 使用 RabbitMQ 主包的发布 API。请根据当前 FastEndpoints 版本，采用相应的 handler 和发布 API。

更多过滤器及 middleware 说明参阅 [集成文档](https://docs.whuanle.cn/zh/maomi_mq/10.other_support.html)。
