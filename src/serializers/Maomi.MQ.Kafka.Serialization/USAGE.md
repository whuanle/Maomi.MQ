# Maomi.MQ.Kafka.Serialization

安装 `Maomi.MQ.Kafka.Serialization` 和需要的编码包。例如 `Maomi.MQ.Message.Protobuf` 可处理从 .proto 生成的 `OrderCreated`。JSON 实现随 Primitives 提供。项目无需引用 RabbitMQ 或 Pulsar。

```csharp
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;

var codec = new GoogleProtobufMessageSerializer();
services.AddMaomiKafka("events", kafka =>
{
    kafka.Client.BootstrapServers = "localhost:9092";
    kafka.AddProducer<string, OrderCreated>(codec, p => p.EnableIdempotence = true);
    kafka.Subscribe<string, OrderCreated, Billing>("orders", "billing", codec);
    kafka.SubscribeBatch<string, OrderCreated, Audit>("orders", "audit", codec, s =>
    {
        s.BatchSize = 100;
        s.MaxBatchBytes = 1024 * 1024;
        s.EstimateBytes = record => record.Message.Value?.CalculateSize() ?? 0;
    });
});
```

`Billing` 实现 `IKafkaConsumer<string, OrderCreated>`，`Audit` 实现 `IKafkaBatchConsumer<string, OrderCreated>`。处理器直接从记录的 `Message.Value` 取得对象。只按条数组批时可省略 `MaxBatchBytes` 和 `EstimateBytes`。

以上重载只配置 Value。自定义 Key 时可将 `new KafkaMessageSerializer<OrderKey>(codec)` 分别传给原生 Builder 的 `SetKeySerializer` 和 `SetKeyDeserializer`。同一连接内，每对键值类型只注册一个生产者。原生 Builder 不应重复设置同一侧的序列化器。

记录正文直接使用 `IMessageSerializer` 输出的字节。收发双方约定消息类型和格式，不读取 Content-Type 选择格式。Kafka null 值保留为 tombstone，接收类型应可空。零字节的 Protobuf 消息仍会解码。使用 Confluent Schema Registry 的主题应通过原生 Builder 配置配套 SerDes。
