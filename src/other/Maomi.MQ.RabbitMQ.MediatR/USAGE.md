# Maomi.MQ.RabbitMQ.MediatR 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包将 MediatR 的 `IRequest` 命令映射为 Maomi.MQ 消费者。它依赖 `Maomi.MQ.RabbitMQ`；使用前需完成 RabbitMQ 主包的配置。

## 功能清单

- 扫描带 `[MediatRConsumer]` 的 MediatR `IRequest` 类型，并映射到 Maomi.MQ consumer。
- 消费时通过 MediatR 将请求转交给对应 `IRequestHandler<TRequest>`。
- 提供 `MediatRTypeFilter`，可与基础消费者、事件总线 filter 一起传给 `AddMaomiMQ`。
- 提供包装命令用于经 MediatR 发布到 MQ，并支持自定义 exchange/routing key 的包装方式。
- 支持消费者拦截器和事件 middleware 扩展点。
- 不替代 RabbitMQ 主包配置，也不负责业务 handler 的扫描配置和 MediatR 本身的注册。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.RabbitMQ.MediatR
```

## 注册 MediatR 和消费者过滤器

```csharp
using Maomi.MQ;
using Maomi.MQ.Consumer;
using Maomi.MQ.EventBus;
using Maomi.MQ.MediatR;
using MediatR;
using System.Reflection;

builder.Services.AddMediatR(options =>
    options.RegisterServicesFromAssemblies(typeof(Program).Assembly));

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
}, [typeof(Program).Assembly],
[
    new ConsumerTypeFilter(),
    new EventBusTypeFilter(),
    new MediatRTypeFilter()
]);
```

`MediatRTypeFilter` 负责扫描带 `[MediatRConsumer]` 的请求类型并创建 MQ consumer。使用与项目中 MediatR 版本匹配的 handler 注册方式。

## 定义请求和 handler

```csharp
using Maomi.MQ.MediatR;
using MediatR;

[MediatRConsumer("orders.sync", Qos = 1)]
public sealed class SyncOrder : IRequest
{
    public long OrderId { get; set; }
}

public sealed class SyncOrderHandler : IRequestHandler<SyncOrder>
{
    public Task Handle(SyncOrder request, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Sync order {request.OrderId}");
        return Task.CompletedTask;
    }
}
```

发布端可用 `IMediator` 发送包装请求：

```csharp
await mediator.Send(new MediatRMqCommand<SyncOrder>
{
    Message = new SyncOrder { OrderId = 42 }
}, cancellationToken);
```

若需显式指定 exchange/routing key，可使用 `MediatRMqCustomCommand<TCommand>`。消息投递端和消费端都需采用兼容的命令类型及序列化配置。

更多 interceptor、middleware 和自定义过滤器信息参阅 [集成文档](https://docs.whuanle.cn/zh/maomi_mq/10.other_support.html)。
