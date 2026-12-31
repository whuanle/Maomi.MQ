# Maomi.MQ.RabbitMQ.Mediator 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包将 [martinothamar/Mediator](https://github.com/martinothamar/Mediator) 的 `IMessage` 消息映射为 Maomi.MQ 消费者。它依赖 `Maomi.MQ.RabbitMQ`；使用前需完成 RabbitMQ 主包的配置。

## 功能清单

- 扫描带 `[MediatorConsumer]` 的 Mediator `ICommand`/`IRequest`/`INotification` 类型，并映射到 Maomi.MQ consumer。
- 消费时通过 Mediator 将消息转交给对应 handler：`ICommand`/`IRequest` 使用 `IMediator.Send`，`INotification` 使用 `IMediator.Publish`。
- 提供 `MediatorTypeFilter`，可与基础消费者、事件总线 filter 一起传给 `AddMaomiMQ`。
- 支持消费者拦截器和事件 middleware 扩展点。
- 不替代 RabbitMQ 主包配置，也不负责业务 handler 的扫描配置和 Mediator 本身的注册。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.RabbitMQ.Mediator
```

Mediator 采用源生成器方式，需要在应用（最外层可执行项目）中安装 `Mediator.SourceGenerator`，在定义消息和 handler 的项目中安装 `Mediator.Abstractions`：

```bash
dotnet add package Mediator.SourceGenerator --version 3.0.*
dotnet add package Mediator.Abstractions --version 3.0.*
```

> 不要在同一个部署产物的多个项目中安装 `Mediator.SourceGenerator`，只需安装在应用项目。

## 注册 Mediator 和消费者过滤器

```csharp
using Maomi.MQ;
using Maomi.MQ.Consumer;
using Maomi.MQ.EventBus;
using Maomi.MQ.Filters;
using Maomi.MQ.Mediator;
using Mediator;

builder.Services.AddMediator();

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
}, [typeof(Program).Assembly],
[
    new ConsumerTypeFilter(),
    new EventBusTypeFilter(),
    new MediatorTypeFilter()
]);
```

`MediatorTypeFilter` 负责扫描带 `[MediatorConsumer]` 的消息类型并创建 MQ consumer。

## 定义消息和 handler

```csharp
using Maomi.MQ.Mediator;
using Mediator;

[MediatorConsumer("orders.sync", Qos = 1)]
public sealed class SyncOrder : ICommand
{
    public long OrderId { get; set; }
}

public sealed class SyncOrderHandler : ICommandHandler<SyncOrder>
{
    // 无响应值的消息，Handle 返回 ValueTask<Unit>。
    public ValueTask<Unit> Handle(SyncOrder command, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Sync order {command.OrderId}");
        return default;
    }
}
```

事件型消息（一条消息触发多个 handler）使用 `INotification`，消费时会通过 `IMediator.Publish` 分发：

```csharp
[MediatorConsumer("orders.created")]
public sealed class OrderCreated : INotification
{
    public long OrderId { get; set; }
}

public sealed class SendEmailHandler : INotificationHandler<OrderCreated>
{
    public ValueTask Handle(OrderCreated notification, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Send email for order {notification.OrderId}");
        return ValueTask.CompletedTask;
    }
}
```

`IRequest`/`IRequestHandler<T>`、`IQuery`/`IQueryHandler<TQuery, TResponse>` 等其他 Mediator 消息类型同样会被扫描识别。

## 发布消息

由于 Mediator 的源生成器不支持泛型消息，本包不提供类似 `MediatRMqCommand<TCommand>` 的包装命令。发布到 RabbitMQ 请直接使用 Maomi.MQ 的 `IMessagePublisher`：

```csharp
public sealed class OrderService(IMessagePublisher messagePublisher)
{
    public async Task CreateOrderAsync(CancellationToken cancellationToken)
    {
        var message = new SyncOrder { OrderId = 42 };
        await messagePublisher.AutoPublishAsync(message, cancellationToken: cancellationToken);
    }
}
```

消息投递端和消费端都需采用兼容的消息类型及序列化配置。

更多 interceptor、middleware 和自定义过滤器信息参阅 [集成文档](https://docs.whuanle.cn/zh/maomi_mq/10.other_support.html)。
