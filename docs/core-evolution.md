# Maomi.MQ 包结构与迁移

## 依赖边界

箭头表示主要直接依赖，省略了 Microsoft.Extensions 等基础包。

```text
Maomi.MQ.Transaction.* → Maomi.MQ.Transaction → Maomi.MQ.RabbitMQ
Maomi.MQ.RabbitMQ → RabbitMQ.Client + Maomi.MQ.Core
Maomi.MQ.RedisRetry → Maomi.MQ.Core + RabbitMQ.Client + StackExchange.Redis
Maomi.MQ.Core → Maomi.MQ.Primitives + Paramore.Fences
Maomi.MQ.Message.* → Maomi.MQ.Primitives + 各自的编码库
Maomi.MQ.Primitives → Yitter.IdGenerator

Maomi.MQ.Kafka → Confluent.Kafka
Maomi.MQ.Kafka.Serialization → Maomi.MQ.Kafka + Maomi.MQ.Primitives
Maomi.MQ.Pulsar → DotPulsar
Maomi.MQ.Pulsar.Serialization → Maomi.MQ.Pulsar + Maomi.MQ.Primitives
Maomi.MQ.Pulsar.Transaction → Maomi.MQ.Pulsar + System.Data.Common
Maomi.MQ.Pulsar.Transaction.EFCore → Maomi.MQ.Pulsar.Transaction + EF Core Relational
Maomi.MQ.Pulsar.MediatR → Maomi.MQ.Pulsar + MediatR
Maomi.MQ.Pulsar.FastEndpoints → Maomi.MQ.Pulsar + FastEndpoints
Maomi.MQ.Instrumentation → OpenTelemetry.Api
```

已有应用和扩展在编译时引用 `Maomi.MQ.Core.dll`。保留原 NuGet ID 和程序集名，可以让 RabbitMQ 用户沿用 `AddMaomiMQ`、`IMessagePublisher` 和 `IConsumer<T>`。当前没有额外引入 `Maomi.MQ.Core.RabbitMQ`，也没有让 Kafka 和 Pulsar 依赖 RabbitMQ 的基础包。

### 为什么确认和重试留在各自的库

- **RabbitMQ** 的 `ConsumerState` 对应 ACK、NACK 和是否重新入队。`MessageHeader`、队列重试工厂、死信、发布确认和数据库 Outbox 仍服务 RabbitMQ。
- **Kafka** 按实际投递顺序推进每个分区。若 40 和 42 已完成，41 尚未完成，可提交的位置最多为 41。若 Broker 实际只投递了 40 和 42，两者均完成即可提交 43。撤销分区后，旧任务的完成不会推进新分配。批次重试意味着整批业务逻辑可能再次执行。
- **Pulsar** 把订阅模式和 MessageId 暴露给处理器。Shared 与 KeyShared 按 ID 确认或重投，禁止累计确认。Exclusive 与 Failover 可累计确认，重投会影响所有未确认消息。Reader 使用独立游标。

Pulsar 的可选[本地消息表](../src/transactions/Maomi.MQ.Pulsar.Transaction/USAGE.md)使用专属表，保存生产者路由、Schema 编码结果和 Pulsar 元数据。数据库驱动由应用选择。既有 RabbitMQ 事务表、消息格式和依赖关系不变。

三套库独立管理客户端和处理器生命周期。[同进程示例](./multi-mq.md)展示了相同连接名和独立生产者的用法。

## 从已有应用升级

| 当前使用方式 | 升级动作 |
| --- | --- |
| 只在旧 RabbitMQ 项目中添加 Kafka 或 Pulsar | 直接引入新主包。两者不引入 Primitives、旧 Core、重试工厂或数据库事务包 |
| 升级 RabbitMQ 和配套扩展 | 同步升级直接引用的 Core 和相关包，检查项目及锁文件。原有消费和发布接口保留 |
| 开发通用序列化器或使用 ID 生成器 | 可只引用 [Primitives](../src/Maomi.MQ.Primitives/USAGE.md)。不要同时引用仍定义同名类型的旧 Core |
| 同时使用旧 Core 和新版 MessagePack、Protobuf、protobuf-net 或 Thrift 包 | 先升级 Core。NuGet 引入的构建检查会对缺少转发标记的 Core 报 `MAOMIMQ001`。若已升级，检查是否排除了 Core 的 `buildTransitive` 资产 |
| 实现旧版 Polly 重试工厂或覆盖其方法 | 依照 [Core 迁移说明](../src/Maomi.MQ.Core/USAGE.md)把策略类型和上下文更新为 Paramore.Fences 并重新编译 |
| 只需要追踪、指标或日志 | 按需使用 [Instrumentation](../src/OpenTelemetry.Instrumentation.MaomiMQ/USAGE.md)。不需要安装其余消息库。日志仍走宿主配置 |

### 保留原有类型身份

[Core 的类型转发声明](../src/Maomi.MQ.Core/TypeForwards.cs)指向 Primitives 内的唯一实现。原有命名空间保持不变。

| 类型 | 用途 |
| --- | --- |
| `Maomi.MQ.IMessageSerializer` 与 `Maomi.MQ.Defaults.DefaultJsonMessageSerializer` | 原序列化扩展契约和 JSON 默认实现 |
| `Maomi.MQ.IIdProvider` 与 `Maomi.MQ.Default.DefaultIdProvider` | 同一进程同一节点共享雪花 ID 序列。生产部署应给不同节点分配不同编号，范围 0–63 |

旧插件通过 CLR 的转发机制找到这些类型。按程序集枚举定义类型的反射代码还需考虑转发类型或直接扫描 Primitives。类型转发只覆盖上表四种类型，无法改变自定义重试工厂的返回签名。

### 一个独立的观测包

各运行时和观测包通过链接编译共享[来源名称](../src/Shared/Diagnostics/MqTelemetryNames.cs)。RabbitMQ 继续使用既有名称，Kafka 和 Pulsar 分别使用 `Maomi.MQ.Kafka`、`Maomi.MQ.Pulsar`。各客户端在自己的消息头或 Properties 中处理 W3C 上下文，Kafka 的多条批次使用 ActivityLink 保留多个来源。直接调用原生 SDK 时需要自行确认对应的埋点与上下文传播。

[实测范围和已知限制](./multi-mq-validation.md)
