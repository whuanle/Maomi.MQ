# Maomi.MQ.Message.Protobuf 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包适配 Google.Protobuf 生成的消息类型，供 Maomi.MQ 发布和消费 Protobuf 二进制消息。

## 功能清单

- 实现 `IMessageSerializer`，对 Google.Protobuf `IMessage` 类型进行 Protobuf 二进制序列化和反序列化。
- 从生成类型的静态 `Parser` 读取消息；通常与 `.proto` 文件生成代码配合使用。
- 使用 `application/x-protobuf` 作为消息 ContentType。
- 可通过 `MessageSerializers` 与 JSON 或其他格式组合，并设置匹配顺序。
- 适合需要 Protobuf schema 和多语言工具链的服务；本包不包含 `.proto` 编译流程或 schema 版本治理。

## 安装和注册

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Message.Protobuf
```

将 `ProtobufMessageSerializer` 加入 Maomi.MQ serializer 列表：

```csharp
using Maomi.MQ;
using Google.Protobuf;

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
    options.MessageSerializers = serializers =>
        serializers.Insert(0, new ProtobufMessageSerializer());
}, [typeof(Program).Assembly]);
```

## 消息类型

消息类型必须实现 `Google.Protobuf.IMessage`，通常由 `.proto` 文件生成。示例中 `OrderCreated` 假设为生成代码中的消息类：

```csharp
IMessage message = new OrderCreated
{
    OrderId = 42,
    Status = "created"
};

await publisher.PublishAsync("", "orders.created", message);
```

序列化器会通过生成类型的静态 `Parser` 解析接收字节。保留 `.proto` 字段编号，不要为新字段复用旧编号。

## 互操作注意事项

- 发送和接收服务都必须注册兼容的 serializer；消息 `ContentType` 为 `application/x-protobuf`。
- 默认 JSON serializer 仍然存在；该 serializer 只匹配 `IMessage`。
- 不要在同一进程中无差别地同时注册 Google.Protobuf 和 protobuf-net serializer：二者默认 ContentType 相同，接收端不能仅凭该值区分格式。

更多序列化器配置与选型参阅 [序列化文档](https://docs.whuanle.cn/zh/maomi_mq/9.serializer.html)。
