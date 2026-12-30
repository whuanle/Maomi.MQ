# Maomi.MQ 　　　　　　　　　　　　　　　　　　　　[English](./README.md)

作者：痴者工良

文档地址：[https://docs.whuanle.cn/zh/maomi_mq](https://docs.whuanle.cn/zh/maomi_mq)

仓库地址：[https://github.com/whuanle/Maomi.MQ](https://github.com/whuanle/Maomi.MQ)

作者博客：

* [https://www.whuanle.cn](https://www.whuanle.cn)

* [https://www.cnblogs.com/whuanle](https://www.cnblogs.com/whuanle)



## 导读

Maomi.MQ 的 NuGet 包支持 .NET 8、9、10 和 11。构建全部目标框架需要 .NET 11 SDK。

同一个应用可以用 RabbitMQ 处理订单事务、用 Kafka 聚合访问日志、用 Pulsar 按订单号分发状态变化。三个包可以单独安装，使用各自的客户端和消费进度模型。

| 使用场景 | 包及入口 |
| --- | --- |
| 业务消息、路由、发布确认、补偿与本地消息表 | [Maomi.MQ.RabbitMQ](./src/Maomi.MQ.RabbitMQ/USAGE.md) · `AddMaomiMQ` |
| 日志和流式处理、批量收发、分区并发、Kafka 事务 | [Maomi.MQ.Kafka](./src/Maomi.MQ.Kafka/USAGE.md) · `AddMaomiKafka` |
| 多订阅模式、按键分发、延迟投递、Reader 回读 | [Maomi.MQ.Pulsar](./src/Maomi.MQ.Pulsar/USAGE.md) · `AddMaomiPulsar` |
| 三种 MQ 的追踪和指标 | [Maomi.MQ.Instrumentation](./src/OpenTelemetry.Instrumentation.MaomiMQ/USAGE.md) · `AddMaomiMQInstrumentation` |

参见[同进程使用示例](./docs/multi-mq.md)和[已有 RabbitMQ 项目升级说明](./docs/core-evolution.md)。以下章节介绍 RabbitMQ。

Maomi.MQ.RabbitMQ 是一个用于专为 RabbitMQ 设计的发布者和消费者通讯模型，大大简化了发布和消息的代码，并提供一系列简便和实用的功能，开发者可以通过框架提供的消费模型实现高性能消费、事件编排，框架还支持发布者确认机制、自定义重试机制、补偿机制、死信队列、延迟队列、连接通道复用等一系列的便利功能。开发者可以把更多的精力放到业务逻辑中，通过 Maomi.MQ.RabbitMQ 框架简化跨进程消息通讯模式，使得跨进程消息传递更加简单和可靠。



此外，框架通过 runtime 内置的 api 支持了分布式可观测性，可以通过进一步使用 OpenTelemetry 等框架进一步收集可观测性信息，推送到基础设施平台中。



### 目录

* [快速入门](https://docs.whuanle.cn/zh/maomi_mq/1.start.html)
* [发布事件](https://docs.whuanle.cn/zh/maomi_mq/2.publisher.html)
* [消费者](https://docs.whuanle.cn/zh/maomi_mq/2.0.consumer.html)
  - [消费者模式](https://docs.whuanle.cn/zh/maomi_mq/2.1.consumer.html)
  - [事件总线模式](https://docs.whuanle.cn/zh/maomi_mq/2.2.eventbus.html)
  - [自定义消费者和动态订阅](https://docs.whuanle.cn/zh/maomi_mq/2.3.dynamic.md)
* [配置和调试](https://docs.whuanle.cn/zh/maomi_mq/3.configuration.html)
* [Qos 并发和顺序](https://docs.whuanle.cn/zh/maomi_mq/4.qos.html)
* [重试](https://docs.whuanle.cn/zh/maomi_mq/5.retry.html)
* [死信队列](https://docs.whuanle.cn/zh/maomi_mq/6.dead_queue.html)
* [可观测性](https://docs.whuanle.cn/zh/maomi_mq/7.opentelemetry.html)
* [支持 MediatR、FastEndpoints](https://docs.whuanle.cn/zh/maomi_mq/8.other_support.html)
