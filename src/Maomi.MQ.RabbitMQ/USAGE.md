# Maomi.MQ.RabbitMQ 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

`Maomi.MQ.RabbitMQ` 为 RabbitMQ.Client 提供消息发布、消费者托管、路由、重试、Qos 和死信配置。

## 功能清单

- **消息发布：** `IMessagePublisher` 手动指定 exchange/routing key；通过 `[RouterKey]` 和 `AutoPublishAsync` 自动路由；支持配置 RabbitMQ `BasicProperties`。
- **发布通道：** 支持创建独立 channel publisher、RabbitMQ publisher confirms，以及原生事务发布接口。
- **消费者：** 基础 `IConsumer<TMessage>`、静态单例 `IStaticConsumer<TMessage>`、事件总线中间件、运行时动态订阅，以及可通过 `ITypeFilter` 接入自定义消费模式。
- **队列与路由：** 扫描程序集注册消费者；配置队列自动声明、exchange 绑定、routing key、Fanout/Direct/Topic/Headers 类型和广播模式。
- **可靠性：** 失败通知与 fallback、重试策略、失败重回队列控制、死信 exchange/routing key、消息/队列过期配置。
- **并发与顺序：** 每个消费者独立 channel；可设置 Qos 预取数量，并结合 RabbitMQ consumer dispatch concurrency 调优吞吐或顺序。
- **运行时扩展：** `IDynamicConsumer` 动态启动/停止消费者；`IRoutingProvider` 统一改写发布及消费路由；拦截器可修改或跳过消费者注册。
- **故障处理与诊断：** `IBreakdown` 接收不可路由消息或找不到消费者等通知；提供发布/消费诊断数据，可接入 OpenTelemetry instrumentation 包。
- **连接管理：** 复用 RabbitMQ connection，并可按需使用 `ConnectionPool` 取得连接对象或创建独立连接。
- **多格式消息：** 默认 JSON；可组合 MessagePack、Google Protobuf、protobuf-net、Thrift 或自定义 `IMessageSerializer`。
- **应用托管：** 通过 `AddMaomiMQ` 注册依赖、扫描程序集并以 hosted service 启动消费者。

## 安装和服务注册

```bash
dotnet add package Maomi.MQ.RabbitMQ
```

在 ASP.NET Core 或 Generic Host 的 `IServiceCollection` 中注册服务。RabbitMQ 连接配置沿用 RabbitMQ.Client 的 `ConnectionFactory`：

```csharp
using Maomi.MQ;
using RabbitMQ.Client;
using System.Reflection;

builder.Services.AddMaomiMQ(options =>
{
    // 可选。多实例部署时可给每个实例指定不同的节点号。
    options.WorkId = 1;
    options.AppName = "orders-api";
    options.Rabbit = rabbit =>
    {
        rabbit.HostName = "localhost";
        rabbit.Port = 5672;
        rabbit.UserName = "guest";
        rabbit.Password = "guest";
    };
}, [typeof(Program).Assembly]);
```

`AddMaomiMQ` 会注册连接、发布服务和 hosted consumer，并扫描传入的程序集。默认扫描 `[Consumer]` 消费者和事件总线类型。生产环境请从安全配置读取 RabbitMQ 凭据。

省略 `WorkId` 时，框架在进程内随机选取一次 0 至 63 的节点号，重启后可能变化。显式设置 `WorkId = 0` 会固定使用 0。不同进程可能随机选到相同的节点号，需要避免冲突时，请为各实例配置不同的 `WorkId`。超出范围的值会在注册时抛出 `ArgumentOutOfRangeException`。

## 发布消息

注入 `IMessagePublisher`。可以显式提供 exchange/routing key：

```csharp
public sealed class OrderPublisher(IMessagePublisher publisher)
{
    public Task PublishAsync(CancellationToken ct) =>
        publisher.PublishAsync(
            exchange: "",
            routingKey: "orders.created",
            message: new OrderCreated { OrderId = 42 },
            cancellationToken: ct);
}

public sealed class OrderCreated
{
    public long OrderId { get; set; }
}
```

若消息类型使用 `[RouterKey("orders.created")]`，可调用 `AutoPublishAsync(message)` 使用自动路由。也可通过 `BasicProperties` 设置 RabbitMQ 消息属性；消息发布调用成功不等价于业务消费者已处理，可靠性要求较高时请另外配置确认/事务策略或使用事务 Outbox 包。

## 定义消费者

在扫描程序集的类型上实现 `IConsumer<T>` 并标记队列：

```csharp
using Maomi.MQ;
using Maomi.MQ.Attributes;

[Consumer("orders.created", Qos = 10, RetryFaildRequeue = false)]
public sealed class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    public Task ExecuteAsync(MessageHeader header, OrderCreated message)
    {
        Console.WriteLine($"Processing order {message.OrderId}");
        return Task.CompletedTask;
    }

    public Task FaildAsync(MessageHeader header, Exception exception, int retryCount, OrderCreated message)
        => Task.CompletedTask;

    public Task<ConsumerState> FallbackAsync(MessageHeader header, OrderCreated? message, Exception? exception)
        => Task.FromResult(ConsumerState.Ack);
}
```

`ExecuteAsync` 执行业务；异常时会按重试策略再次执行并调用 `FaildAsync`；重试结束后调用 `FallbackAsync` 决定最终消息状态。避免在消费者中吞掉需要触发重试的异常。

## 静态消费者与按需作用域

普通 `IConsumer<T>` 每次投递都会创建 DI 作用域并解析消费者。如果大多数消息只需要内存计算，少数消息才需要访问数据库，可以将接口换成 `IStaticConsumer<T>`。程序集扫描和 `CustomConsumerTypeFilter.AddConsumer<T>()` 都支持这个接口。

例如，下面的消费者统计执行次数，只为需要复核的订单创建作用域。将业务实现注册为 `AddScoped<IOrderReview, OrderReview>()`，再按前文配置扫描消费者所在的程序集。

```csharp
using Maomi.MQ;
using Maomi.MQ.Attributes;
using Microsoft.Extensions.DependencyInjection;

public sealed record OrderSubmitted(long OrderId, bool NeedsReview);

public interface IOrderReview
{
    Task ReviewAsync(long orderId);
}

[Consumer("orders.review", RetryFaildRequeue = false)]
public sealed class OrderReviewConsumer(IServiceScopeFactory scopeFactory)
    : IStaticConsumer<OrderSubmitted>
{
    private long _attempts;

    public async Task ExecuteAsync(MessageHeader header, OrderSubmitted message)
    {
        Interlocked.Increment(ref _attempts);
        if (!message.NeedsReview)
        {
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var review = scope.ServiceProvider.GetRequiredService<IOrderReview>();
        await review.ReviewAsync(message.OrderId);
    }

    public Task FaildAsync(MessageHeader header, Exception ex, int retryCount, OrderSubmitted message)
        => Task.CompletedTask;

    public Task<ConsumerState> FallbackAsync(MessageHeader header, OrderSubmitted? message, Exception? ex)
        => Task.FromResult(ConsumerState.Nack);
}
```

- **实例生命周期**　每个根容器为同一实现类型创建一个实例，多个队列可以复用它。框架在订阅前解析实例，由容器负责释放。多个服务进程各有自己的实例。
- **依赖与重试**　构造函数只注入适合单例持有的依赖。像 `DbContext`、`IMessagePublisher` 这样的 Scoped 服务应从临时作用域解析。上例每次重试都会重新进入 `ExecuteAsync`，复核操作应保持幂等，计数器记录的是执行次数。
- **并发与追踪**　同一实例可能并发处理多条消息。将消息头、业务上下文和作用域保存在局部变量中。在处理方法内读取 `Activity.Current`，不要在构造函数或实例字段里缓存它。每次投递都有独立的日志作用域，启用追踪后，执行、重试和补偿都归属本次消费，ACK 或 NACK 完成或发生异常后结束追踪。

## 常用队列配置

- `Qos` 是 RabbitMQ 预取数量，不等同于业务线程数；需要严格顺序时从 `Qos = 1` 开始。
- 失败消息需要进入死信路由时，配置 `RetryFaildRequeue = false`，并设置 `DeadExchange` 与 `DeadRoutingKey`。
- 绑定交换器时配置 `BindExchange`、`ExchangeType`、`RoutingKey`。
- 多实例都要收到同一事件时配置 `IsBroadcast = true`。
- `AutoQueueDeclare` 用于控制队列自动声明策略。

示例：

```csharp
[Consumer(
    "orders.created",
    Qos = 1,
    RetryFaildRequeue = false,
    DeadExchange = "",
    DeadRoutingKey = "orders.created.dead")]
public sealed class ReliableOrderConsumer : IConsumer<OrderCreated>
{
    // 实现 IConsumer<OrderCreated> 的三个方法。
}
```

## 扩展能力

- 动态订阅：注入 `IDynamicConsumer`，运行时调用 `ConsumerAsync` / `StopConsumerAsync`。
- 序列化：默认使用 JSON；其他序列化器通过 `MessageSerializers` 列表添加，见对应 serializer 包的 `USAGE.md`。
- 重试和 Redis 重试状态：见 `Maomi.MQ.RedisRetry` 包的 `USAGE.md`。
- OpenTelemetry：见 `OpenTelemetry.Instrumentation.MaomiMQ` 包的 `USAGE.md`。
- Outbox/Inbox Barrier：见 `Maomi.MQ.Transaction` 及数据库 provider 包的 `USAGE.md`。
- MediatR、FastEndpoints 集成：见对应扩展包的 `USAGE.md`。

完整主题说明可参阅 [Maomi.MQ 文档](https://docs.whuanle.cn/zh/maomi_mq)。
