# Maomi.MQ

**Documentation** · <https://docs.whuanle.cn/en/maomi_mq>

**Changelog** · <https://docs.whuanle.cn/en/maomi_mq/changelog>

中文文档 · <https://docs.whuanle.cn/zh/maomi_mq>

Maomi.MQ provides three open-source messaging libraries for .NET. Use RabbitMQ for reliable business messaging, Kafka for high-volume logs and database change streams, and Pulsar to deliver events to multiple services with independent subscriptions.

Install the libraries independently or use them together in one application. Each exposes its broker’s native controls, including RabbitMQ exchanges and routing keys, Kafka partitions and offsets, and Pulsar message keys and subscription types.

## Architecture

![A .NET application connects independently to RabbitMQ, Kafka and Pulsar through their native clients. One optional OpenTelemetry package observes all three libraries.](docs/images/architecture-en.png)

Solid arrows show registration and messaging. Dashed arrows show how `Maomi.MQ.Instrumentation` collects traces and metrics from each library. Messages go directly through the corresponding broker client.

Library selection and multi-broker example · <https://docs.whuanle.cn/en/maomi_mq/overview>

## RabbitMQ · Reliable business messaging

`Maomi.MQ.RabbitMQ` declares queues and binds exchanges from consumer configuration. It supports publisher confirms, retries, dead lettering and dynamic subscriptions. With the transactional outbox, an order and its pending event commit together. Dispatch resumes after a restart. An inbox entry committed with the stock update prevents a redelivery from decrementing stock twice.

```bash
dotnet add package Maomi.MQ.RabbitMQ
```

Quick start · <https://docs.whuanle.cn/en/maomi_mq/rabbitmq/1.start>

Transactional outbox and inbox · <https://docs.whuanle.cn/en/maomi_mq/rabbitmq/8.transcation>

## Kafka · Log ingestion and stream processing

`Maomi.MQ.Kafka` supports batch publishing, parallel processing across partitions and offset management. Group log records by count, bytes and wait time, or let the consumer adjust batch size to downstream performance. For Kafka-to-Kafka pipelines, commit output records and input offsets in one Kafka transaction.

```bash
dotnet add package Maomi.MQ.Kafka
```

Quick start · <https://docs.whuanle.cn/en/maomi_mq/kafka/README>

Change data capture (CDC) · <https://docs.whuanle.cn/en/maomi_mq/kafka/6.cdc>

## Pulsar · Event distribution and per-key ordering

`Maomi.MQ.Pulsar` supports Shared, KeyShared, Exclusive and Failover subscriptions. On a single order topic, a warehouse can process updates in order per key while an audit service writes records in parallel. Each subscription acknowledges its own deliveries. The library also supports delayed delivery, historical reads, adaptive concurrency and a transactional outbox and inbox.

```bash
dotnet add package Maomi.MQ.Pulsar
```

Quick start · <https://docs.whuanle.cn/en/maomi_mq/pulsar/README>

Ordering by key · <https://docs.whuanle.cn/en/maomi_mq/pulsar/2.1.keyshared>

## Performance and reliability tests

| Workload | Observed result | Setup and data |
| --- | --- | --- |
| RabbitMQ transactions | No inventory discrepancies across 116,000 orders with rollbacks and post-commit redeliveries | <https://docs.whuanle.cn/en/maomi_mq/rabbitmq/8.1.transaction-benchmarks> |
| Kafka change streams | Adaptive batching achieved a median of 56,106 records/s in the three-phase CDC test | <https://docs.whuanle.cn/en/maomi_mq/kafka/benchmarks> |
| Pulsar KeyShared | No same-key overlap or ordering errors across 300,000 order events | <https://docs.whuanle.cn/en/maomi_mq/pulsar/benchmarks> |

## Integration and runtime support

One `Maomi.MQ.Instrumentation` package collects traces and metrics for all three libraries with your existing application logging configuration. RabbitMQ and Pulsar integrate with EF Core, MediatR and FastEndpoints. RabbitMQ supports JSON, Protobuf, MessagePack and Thrift. Kafka and Pulsar expose their clients’ serialization and compression settings.

Install `Maomi.MQ.Kafka.Serialization` or `Maomi.MQ.Pulsar.Serialization` to reuse existing `IMessageSerializer` implementations.

Serialization and deserialization · <https://docs.whuanle.cn/en/maomi_mq/serializer>

Tracing, metrics and logs · <https://docs.whuanle.cn/en/maomi_mq/opentelemetry>

The NuGet packages target .NET 8, 9, 10 and 11. Building all targets requires the .NET 11 SDK.

## Project

Author · whuanle (痴者工良) · MIT license

Source · <https://github.com/whuanle/Maomi.MQ>

中文 README · <https://github.com/whuanle/Maomi.MQ/blob/main/README.zh-cn.md>

Author’s blogs · <https://www.whuanle.cn/> · <https://www.cnblogs.com/whuanle>
