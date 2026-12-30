# Maomi.MQ.Core 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

`Maomi.MQ.Core` 是 RabbitMQ 的基础包，保留消费契约、重试策略、诊断和原有注册入口。Kafka 和 Pulsar 各有独立 API，均不依赖此包。

## 升级序列化器与 ID 生成器

`IMessageSerializer`、`DefaultJsonMessageSerializer`、`IIdProvider` 和 `DefaultIdProvider` 的定义已移入 `Maomi.MQ.Primitives`。Core 传递引用该包并转发这四个类型，原命名空间不变。使用新版 `Maomi.MQ.Message.*` 的 RabbitMQ 应用需同步升级 Core。若构建出现 `MAOMIMQ001`，请检查直接引用、锁文件及 Core 的 buildTransitive 资产。仅添加 Kafka 或 Pulsar 无此要求。

## 功能清单

- 定义消费者处理契约：`IConsumer<TMessage>`、`IBasicMessageHandler<TMessage>`。
- 定义消息元数据：`MessageHeader`，承载消息 ID、时间戳、ContentType、消息类型、来源应用及路由信息。
- 通过 Primitives 提供 `IMessageSerializer`，支持验证类型、序列化和反序列化消息。
- 提供 ID 生成和重试策略的基础接口及默认实现，供 RabbitMQ 使用或替换。
- 提供消息诊断名称等基础类型，供运行时和 OpenTelemetry 扩展集成。
- 不包含 RabbitMQ 连接管理、exchange/queue 声明、消息发布、消费者托管、死信队列等功能。

## 包含什么

- 消息处理抽象：`IConsumer<TMessage>`、`IBasicMessageHandler<TMessage>`、`MessageHeader`。
- 序列化契约：`IMessageSerializer`。
- 通用基础服务注册：`AddMaomiMQCore(ushort? workId)`。

`AddMaomiMQCore(null)` 与 RabbitMQ 共用进程启动后首次随机选取的节点号，范围为 0 至 63。显式传入 `0` 会固定使用 0。随机值可能在不同进程间重复，需要避免节点号冲突时，请为各实例指定不同的值。

本包不包含 RabbitMQ 连接、队列声明、发布端或消费者托管服务。需要 RabbitMQ 集成时安装：

```bash
dotnet add package Maomi.MQ.RabbitMQ
```

## 实现消息处理器

`IConsumer<TMessage>` 继承 `IBasicMessageHandler<TMessage>`，消息类型必须是引用类型。完整实现需提供处理、失败通知和最终补偿逻辑：

```csharp
using Maomi.MQ;

public sealed class OrderCreated
{
    public long OrderId { get; set; }
}

public sealed class OrderHandler : IConsumer<OrderCreated>
{
    public Task ExecuteAsync(MessageHeader header, OrderCreated message)
    {
        Console.WriteLine($"Order: {message.OrderId}, message: {header.Id}");
        return Task.CompletedTask;
    }

    public Task FaildAsync(MessageHeader header, Exception exception, int retryCount, OrderCreated message)
        => Task.CompletedTask;

    public Task<ConsumerState> FallbackAsync(MessageHeader header, OrderCreated? message, Exception? exception)
        => Task.FromResult(ConsumerState.Ack);
}
```

在 RabbitMQ 应用中还要用 `[Consumer("queue-name")]` 标记处理器，并调用 `AddMaomiMQ` 扫描处理器程序集；见 `Maomi.MQ.RabbitMQ` 包的 `USAGE.md`。

## 自定义序列化器

为消息格式扩展 `IMessageSerializer`，并在 RabbitMQ 包的 `MqOptionsBuilder.MessageSerializers` 中注册：

```csharp
using Maomi.MQ;

public sealed class CustomSerializer : IMessageSerializer
{
    public string ContentType => "application/x-custom";
    public bool SerializerVerify<T>(T value) => value is MyMessage;
    public bool SerializerVerify<T>() => typeof(T) == typeof(MyMessage);
    public byte[] Serializer<T>(T value) => Encode((MyMessage)(object)value!);
    public T? Deserialize<T>(ReadOnlySpan<byte> bytes) => (T)(object)Decode(bytes);

    private static byte[] Encode(MyMessage value) => throw new NotImplementedException();
    private static MyMessage Decode(ReadOnlySpan<byte> bytes) => throw new NotImplementedException();
}
```

上例中的 `Encode` / `Decode` 需替换为应用选定的编码实现。自定义格式应使用稳定且唯一的 `ContentType`，并确保发送端和接收端都注册兼容的实现。若只需常见格式，请使用对应的 `Maomi.MQ.Message.*` 包。

## 自定义重试策略迁移

重试策略已从 Polly 迁移到 `Paramore.Fences`。使用默认策略的应用无需修改消费者。自定义 `IRetryPolicyFactory` 或继承重试工厂的项目需要更新以下类型并重新编译，旧版策略程序集与新版接口不兼容。

| 使用位置 | 原类型 | 新类型 |
|---|---|---|
| `CreatePolicy` 返回的任务结果、`CreateRetryPolicy` 返回值 | `Polly.Retry.AsyncRetryPolicy` | `Paramore.Fences.Retry.AsyncRetryPolicy` |
| 重试工厂的 `FaildAsync` 上下文参数 | `Polly.Context` | `Paramore.Fences.Context` |

在重试工厂中引入 `Paramore.Fences` 和 `Paramore.Fences.Retry`。默认策略仍按队列复用，首次执行失败后依次等待 2、4、8 秒，最多重试 3 次。

## API 边界

- `IConsumer<TMessage>` 的三个方法名为 `ExecuteAsync`、`FaildAsync`、`FallbackAsync`（`Faild` 是当前 API 拼写）。
- Core 不负责发现消费者；发现和 RabbitMQ 队列配置由 RabbitMQ 包处理。
- 若需要替换重试策略，可实现 `IRetryPolicyFactory` 并在 DI 中注册自定义实现。
