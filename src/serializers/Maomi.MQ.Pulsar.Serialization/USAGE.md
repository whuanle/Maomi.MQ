# Maomi.MQ.Pulsar.Serialization

安装 `Maomi.MQ.Pulsar.Serialization` 和需要的编码包。例如 `Maomi.MQ.Message.Protobuf` 可处理从 .proto 生成的 `OrderCreated`。项目无需引用 RabbitMQ 或 Kafka。

```csharp
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;

const string topic = "persistent://public/default/orders";
var schema = new GoogleProtobufMessageSerializer().AsPulsarSchema<OrderCreated>();
services.AddMaomiPulsar("events", pulsar =>
{
    pulsar.Client.ServiceUrl(new Uri("pulsar://localhost:6650"));
    pulsar.Producer("orders", topic, schema);
    pulsar.Subscribe<OrderCreated, Billing>(topic, "billing", schema);
});
```

`Billing` 实现 `IPulsarConsumer<OrderCreated>`。同一份 `ISchema<OrderCreated>` 也可传给 `SubscribeAdaptive` 或 `new ReaderOptions<OrderCreated>(id, topic, schema)`。

适配器按 DotPulsar 的 Bytes 类型处理原始字节。SchemaInfo 中的 `content-type` 供本地识别编码格式，例如 Outbox 检查重放路由。消息不会自动附加同名属性。收发双方约定类型和编码，适配器不会注册 Protobuf 描述文件。要求 Broker 校验结构的主题请使用对应的原生 Schema。
