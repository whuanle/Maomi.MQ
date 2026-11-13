# Maomi.MQ.Message.Thrift 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包把 Apache Thrift 消息接入 Maomi.MQ serializer 流程。适合已有 Thrift IDL/生成代码的系统；新项目选型时应结合团队 schema 维护与性能测试决定是否采用。

## 功能清单

- 实现 `IMessageSerializer`，使用 Apache Thrift Binary Protocol 读写消息。
- 识别实现 Thrift `TBase` 的生成类型；反序列化要求类型有公开无参构造函数。
- 使用 `application/x-thrift` 作为消息 ContentType。
- 可在 `MessageSerializers` 中与默认 JSON serializer 组合使用。
- 适配已有 Thrift IDL 和代码生成结果；本包不包含 IDL 编译器、代码生成或 schema 演进管理。

## 安装和注册

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Message.Thrift
```

```csharp
using Maomi.MQ;

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders";
    options.Rabbit = rabbit => rabbit.HostName = "localhost";
    options.MessageSerializers = serializers =>
        serializers.Insert(0, new ThriftMessageSerializer());
}, [typeof(Program).Assembly]);
```

## 消息类型要求

serializer 仅匹配 Apache Thrift 的 `TBase` 类型。生成类必须可以被实例化，且包含公开无参构造函数，以便接收端创建对象：

```csharp
// 假设 OrderCreated 是 Thrift IDL 生成并实现 TBase 的类型。
await publisher.PublishAsync("", "orders.created", new OrderCreated
{
    OrderId = 42
});
```

serializer 使用 Thrift Binary Protocol，ContentType 为 `application/x-thrift`。发送和接收服务须使用兼容的 IDL/生成代码并注册同一 serializer。

## 注意事项

- 默认 JSON serializer 仍会处理未被 Thrift serializer 匹配的消息。
- Thrift serializer 的读写通过同步等待其异步 API 完成；请在自己的负载、消息大小和吞吐条件下进行基准测试。
- schema 字段编号和演进规则由 Thrift IDL 契约决定。

更多序列化器配置与选型参阅 [序列化文档](https://docs.whuanle.cn/zh/maomi_mq/9.serializer.html)。
