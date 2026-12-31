# Maomi.MQ.Primitives

此包只提供序列化与雪花 ID 工具，可以独立使用。RabbitMQ 应用通过新版 Core 自动获得这些类型。Kafka 的键值编解码和 Pulsar 的 Schema 可直接使用各自 SDK。

```csharp
using Maomi.MQ;
using Maomi.MQ.Default;
using Maomi.MQ.Defaults;

IIdProvider ids = new DefaultIdProvider(7);
IMessageSerializer json = new DefaultJsonMessageSerializer();
var data = json.Serializer(new { OrderId = ids.NextId() });
```

节点号范围为 0 到 63。同一进程内使用同一节点号的实例共享序列。多个进程要分配不同的节点号，随机默认值无法保证跨进程唯一。

如果项目通过旧版 RabbitMQ 或其插件间接依赖旧 Core，先升级到带类型转发的 Core，再引入此包或新版序列化包。否则两个程序集会定义同名类型。

## 在三种 MQ 中复用序列化器

| 消息类型 | 编码包 | 序列化器 |
| --- | --- | --- |
| 一般 .NET 对象 | Maomi.MQ.Primitives | `Maomi.MQ.Defaults.DefaultJsonMessageSerializer` |
| .proto 生成的 IMessage | Maomi.MQ.Message.Protobuf | `GoogleProtobufMessageSerializer` |
| 标有 ProtoContract 的类型 | Maomi.MQ.Message.Protobuf-net | `ProtobufNetMessageSerializer` |
| 标有 MessagePackObject 或 Union 的类型 | Maomi.MQ.Message.MessagePack | `Maomi.MQ.MessagePackSerializer` |
| 实现 TBase 的类型 | Maomi.MQ.Message.Thrift | `ThriftMessageSerializer` |

Kafka 项目加装 `Maomi.MQ.Kafka.Serialization`，Pulsar 项目加装 `Maomi.MQ.Pulsar.Serialization`。下面用同一份配置处理 Protobuf 订单和普通 JSON 对象。示例中的 `rabbit`、`kafka`、`pulsar` 分别来自各自的服务注册回调。

```csharp
using Maomi.MQ;
using Maomi.MQ.Defaults;

IMessageSerializer[] codecs = [new GoogleProtobufMessageSerializer(), new DefaultJsonMessageSerializer()];
var orderCodec = codecs.ResolveSerializer<OrderCreated>();

// RabbitMQ 默认已有 JSON，优先匹配 Protobuf。
rabbit.MessageSerializers = list => list.Insert(0, codecs[0]);

kafka.AddProducer<string, OrderCreated>(orderCodec);
kafka.Subscribe<string, OrderCreated, OrderSink>("orders", "billing", orderCodec);

var schema = orderCodec.AsPulsarSchema<OrderCreated>();
pulsar.Producer("orders", "orders", schema);
pulsar.Subscribe<OrderCreated, OrderHandler>("orders", "billing", schema);
```

`ResolveSerializer<T>()` 按顺序选取首个通过 `SerializerVerify<T>()` 的实现。JSON 可匹配任意类型，应放在最后。已知格式时可直接传入实现实例。自定义实现需支持并发调用，且收发双方要约定相同的消息类型和格式。

两个 Protobuf 包都保留旧名称 `ProtobufMessageSerializer`。同时引用时用表中的独立名称。两者的 ContentType 都是 `application/x-protobuf`，RabbitMQ 消费端无法仅凭该值区分它们。
