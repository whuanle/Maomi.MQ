# Maomi.MQ.Message.MessagePack 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包为 Maomi.MQ 添加 MessagePack 二进制消息序列化器，适用于希望在 .NET 服务间减少消息体积或序列化开销的场景。

## 功能清单

- 实现 `IMessageSerializer`，使用 MessagePack 二进制格式编码和解码消息。
- 只匹配带 `[MessagePackObject]` 或 `[Union]` 特性的消息类型。
- 使用 `application/x-msgpack` 作为消息 ContentType。
- 可与默认 JSON serializer 同时使用；未匹配该 serializer 的消息仍可使用 JSON。
- 支持通过 `MessageSerializers` 列表控制匹配优先级。
- 不负责定义业务消息契约、自动生成 schema 或在不同语言间管理兼容策略。

## 安装和注册

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Message.MessagePack
```

在 `AddMaomiMQ` 的 `MessageSerializers` 列表前插入序列化器：

```csharp
using Maomi.MQ;
using MessagePack;

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
    options.MessageSerializers = serializers =>
        serializers.Insert(0, new Maomi.MQ.MessagePackSerializer());
}, [typeof(Program).Assembly]);
```

## 消息模型

该序列化器只选择标有 `[MessagePackObject]` 或 `[Union]` 的类型。显式键可保持字段编号稳定：

```csharp
[MessagePackObject]
public sealed class OrderCreated
{
    [Key(0)] public long OrderId { get; set; }
    [Key(1)] public string Status { get; set; } = "created";
}
```

默认 JSON 序列化器仍保留在列表里；没有通过 MessagePack 类型检查的消息继续使用 JSON。若同一服务配置多个 serializer，列表顺序决定发布时优先尝试哪个 serializer。

## 互操作注意事项

- 发布端和消费端均需安装并注册兼容的 MessagePack serializer。
- 代码中消息类型的键号和类型定义必须兼容；不要随意复用已发布的 `[Key(n)]`。
- serializer 的 `ContentType` 是 `application/x-msgpack`，接收端需要注册匹配的 serializer。
- MessagePack 格式不等于任意跨语言 schema 契约；跨语言时还需统一 schema 和兼容规则。

更多序列化器配置与选型参阅 [序列化文档](https://docs.whuanle.cn/zh/maomi_mq/9.serializer.html)。
