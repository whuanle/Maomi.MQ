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
