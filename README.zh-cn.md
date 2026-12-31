# Maomi.MQ

**中文文档**　<https://docs.whuanle.cn/zh/maomi_mq>

**更新日志**　<https://docs.whuanle.cn/zh/maomi_mq/changelog>

English　<https://docs.whuanle.cn/en/maomi_mq>

Maomi.MQ 是一套开源的 .NET 消息队列框架，为 RabbitMQ、Kafka 和 Pulsar 分别提供独立的库。可以用 RabbitMQ 可靠地投递业务消息，用 Kafka 批量采集日志和同步数据库变更，也可以用 Pulsar 将同一批事件分发给多个业务系统。

三个库可以按需安装，也可以在同一个应用中使用。发布和消费时可以直接配置 RabbitMQ 的交换器和路由键、Kafka 的分区和位点、Pulsar 的消息键和订阅模式。

## 框架架构

![.NET 应用通过三个独立的库和各自的原生客户端连接 RabbitMQ、Kafka、Pulsar，可选用同一个 OpenTelemetry 扩展采集链路和指标。](docs/images/architecture-zh.png)

实线表示服务注册和消息收发，虚线表示 `Maomi.MQ.Instrumentation` 对三个库的链路和指标采集。消息由各自的客户端直接收发。

系列库简介与多库集成示例　<https://docs.whuanle.cn/zh/maomi_mq/overview>

## RabbitMQ · 业务消息与可靠投递

`Maomi.MQ.RabbitMQ` 根据消费者配置声明队列、绑定交换器，支持发布确认、失败重试、死信和动态订阅。使用本地事务消息表，可以把订单和待发消息一起提交。服务恢复后自动补发，消费端可以在扣减库存的同一事务中登记消费记录，避免重复扣减。

```bash
dotnet add package Maomi.MQ.RabbitMQ
```

快速开始　<https://docs.whuanle.cn/zh/maomi_mq/rabbitmq/1.start>

本地事务消息表　<https://docs.whuanle.cn/zh/maomi_mq/rabbitmq/8.transcation>

## Kafka · 日志采集与流式处理

`Maomi.MQ.Kafka` 支持批量收发、分区并发和位点管理。写入日志库时，可以按条数、字节数和等待时间组批，也可以根据下游处理速度自动调整批量大小。从 Kafka 读取数据并写回 Kafka 时，输出消息和输入位点可以在同一个 Kafka 事务中提交。

```bash
dotnet add package Maomi.MQ.Kafka
```

快速开始　<https://docs.whuanle.cn/zh/maomi_mq/kafka/README>

同步数据库变更（CDC）　<https://docs.whuanle.cn/zh/maomi_mq/kafka/6.cdc>

## Pulsar · 事件分发与顺序消费

`Maomi.MQ.Pulsar` 支持 Shared、KeyShared、Exclusive 和 Failover 四种订阅模式。同一个订单主题下，仓库可以按订单号顺序处理状态变化，审计服务可以并行写入日志，两个订阅各自确认消息。还支持延迟投递、Reader 回读、自动调节并发数和本地事务消息表。

```bash
dotnet add package Maomi.MQ.Pulsar
```

快速开始　<https://docs.whuanle.cn/zh/maomi_mq/pulsar/README>

按消息键顺序消费　<https://docs.whuanle.cn/zh/maomi_mq/pulsar/2.1.keyshared>

## 性能与可靠性测试

| 测试场景 | 实测结果 | 测试环境与原始数据 |
| --- | --- | --- |
| RabbitMQ 事务消息 | 116,000 笔订单，含回滚和提交后重投，库存差异为 0 | <https://docs.whuanle.cn/zh/maomi_mq/rabbitmq/8.1.transaction-benchmarks> |
| Kafka 数据库变更 | 三阶段 CDC 测试中，自动调节批量大小的吞吐中位数为 56,106 条/秒 | <https://docs.whuanle.cn/zh/maomi_mq/kafka/benchmarks> |
| Pulsar 按键顺序消费 | 300,000 条订单事件，同键并发执行和顺序错误均为 0 | <https://docs.whuanle.cn/zh/maomi_mq/pulsar/benchmarks> |

## 集成与运行环境

三个库共用 `Maomi.MQ.Instrumentation` 采集链路和指标，沿用应用已有的日志配置。RabbitMQ 和 Pulsar 可以接入 EF Core、MediatR 和 FastEndpoints。RabbitMQ 支持 JSON、Protobuf、MessagePack 和 Thrift 等格式，Kafka 和 Pulsar 可使用各自客户端的序列化和压缩配置。

Kafka 和 Pulsar 可以分别通过 `Maomi.MQ.Kafka.Serialization` 和 `Maomi.MQ.Pulsar.Serialization` 复用已有的 `IMessageSerializer` 实现。

序列化与反序列化　<https://docs.whuanle.cn/zh/maomi_mq/serializer>

链路追踪、指标与日志　<https://docs.whuanle.cn/zh/maomi_mq/opentelemetry>

NuGet 包支持 .NET 8、9、10 和 11。编译全部目标框架需要 .NET 11 SDK。

## 项目信息

作者　痴者工良（whuanle） · MIT 许可证

项目源码　<https://github.com/whuanle/Maomi.MQ>

英文 README　<https://github.com/whuanle/Maomi.MQ/blob/main/README.md>

作者博客　<https://www.whuanle.cn/> · <https://www.cnblogs.com/whuanle>
