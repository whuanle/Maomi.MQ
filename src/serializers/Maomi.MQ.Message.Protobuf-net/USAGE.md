# Maomi.MQ.Message.Protobuf-net 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包使用 protobuf-net 序列化带 `[ProtoContract]` 标记的 .NET 类型，适用于采用 protobuf-net 的应用。

## 功能清单

- 实现 `IMessageSerializer`，使用 protobuf-net 对消息类型编码和解码。
- 通过 `[ProtoContract]` 识别可处理的消息类型，成员可通过 `[ProtoMember(n)]` 指定稳定字段编号。
- 使用 `application/x-protobuf` 作为消息 ContentType。
- 可与默认 JSON serializer 一起注册，仅对匹配的 protobuf-net 类型生效。
- 适用于已有 protobuf-net 模型的 .NET 系统；本包不提供 `.proto` 文件生成代码，也不负责 schema 管理。
- 与 Google.Protobuf serializer 的 ContentType 相同，不应在接收端依赖该值区分两种 protobuf 实现。

## 安装和注册

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Message.Protobuf-net
```

```csharp
using Maomi.MQ;
using ProtoBuf;

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
    options.MessageSerializers = serializers =>
        serializers.Insert(0, new ProtobufMessageSerializer());
}, [typeof(Program).Assembly]);
```

`ProtobufMessageSerializer` 位于 `Maomi.MQ` 命名空间；`ProtoBuf` 命名空间用于 protobuf-net 特性。

## 消息模型

```csharp
[ProtoContract]
public sealed class OrderCreated
{
    [ProtoMember(1)] public long OrderId { get; set; }
    [ProtoMember(2)] public string Status { get; set; } = string.Empty;
}
```

该 serializer 通过 `[ProtoContract]` 识别消息。发送端和接收端应使用兼容的成员编号与类型定义；已使用的 `[ProtoMember(n)]` 编号不要复用。

## 互操作注意事项

- 发送和接收服务均须注册此 serializer；ContentType 为 `application/x-protobuf`。
- protobuf-net 与 Google.Protobuf serializer 默认使用相同 ContentType。不要在同一服务同时注册两者并期待接收端通过 ContentType 自动区分。
- 默认 JSON serializer 仍可处理未标记 `[ProtoContract]` 的消息。

更多序列化器配置与选型参阅 [序列化文档](https://docs.whuanle.cn/zh/maomi_mq/9.serializer.html)。
