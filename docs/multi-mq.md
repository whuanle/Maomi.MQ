# 在一个 .NET 应用中使用三种消息系统

同一个订单系统可以有三条独立的数据路径。订单创建和数据库写入使用 RabbitMQ 事务发件箱，访问日志通过 Kafka 按分区批量处理，订单状态通过 Pulsar 的 KeyShared 订阅按订单号分发。各自的失败恢复范围不同。

| 业务完成的条件 | 应用应做什么 |
| --- | --- |
| 订单与待发布消息一起写入数据库 | 使用 RabbitMQ 的 [Outbox / Inbox](./8.transcation.md)。发布确认前后都可能发生重放，按消息 ID 去重 |
| 业务事务提交后向 Pulsar 可靠发布 | 使用 [Pulsar 本地消息表](../src/transactions/Maomi.MQ.Pulsar.Transaction/USAGE.md)或 [EF Core 扩展](../src/transactions/Maomi.MQ.Pulsar.Transaction.EFCore/USAGE.md)。按稳定的事件 ID 和订阅范围去重，数据库提交后再确认 |
| 一批日志已写入分析系统 | 成功返回后框架按 Kafka 分区提交进度。手动模式需调用 `RequestCommit()`。批次处理失败时应抛出异常 |
| 某个订单状态已处理 | 在 Pulsar KeyShared 订阅中确认该条 MessageId。失败时可请求单条重投，不能累计确认 |

## 同进程注册

以下示例用 Generic Host 注册三种连接。使用对应的 Maomi.MQ 主包及 `Microsoft.Extensions.Hosting`。运行前配置开发环境的 Broker 地址和主题。示例只注册连接和生产者，消费端可按需选择下面的 Worker。

```csharp
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddMaomiMQ(options =>
{
    options.Rabbit = factory => factory.HostName = "localhost";
}, []);

builder.Services.AddMaomiKafka("events", kafka =>
{
    kafka.Client.BootstrapServers = "localhost:9092";
    kafka.AddProducer<string, byte[]>(p => p.EnableIdempotence = true);
});

builder.Services.AddMaomiPulsar("events", pulsar =>
{
    pulsar.Client.ServiceUrl(new Uri("pulsar://127.0.0.1:6650"));
    pulsar.Producer("orders", "persistent://public/default/orders", Schema.String);
});

await builder.Build().RunAsync();
```

Kafka 和 Pulsar 都可以使用连接名 `events`。在请求作用域或处理器中注入 `IMessagePublisher` 获得 RabbitMQ 发布器。Kafka 按连接名和键值类型复用生产者。Pulsar 先取得连接，再按已注册的生产者别名取得对应 Schema 的生产者。

```csharp
public sealed class OrderStreams(
    [FromKeyedServices("events")] IKafkaProducer<string, byte[]> logs,
    [FromKeyedServices("events")] IPulsarConnection events)
{
    public Task<Confluent.Kafka.DeliveryResult<string, byte[]>> LogAsync(
        string service, byte[] data, CancellationToken ct)
        => logs.ProduceAsync("access", new Confluent.Kafka.Message<string, byte[]>
        {
            Key = service,
            Value = data
        }, ct);

    public ValueTask<MessageId> StateAsync(string orderId, string state, CancellationToken ct)
        => events.GetProducer<string>("orders").SendAsync(
            state, new MessageMetadata { Key = orderId }, ct);
}
```

两次发送独立完成。Kafka 的事务只能覆盖它自身的输出记录和消费进度。外部数据库、HTTP 请求和另一个 Broker 上的操作需要各自处理失败、重放和幂等。

## 按订阅开启自动调节

流量波动较大时，可以给消费者设置上限，让每个订阅成员用近期的处理结果调整运行参数。所有现有订阅保持固定配置。调节器只保存进程内状态，重启后从初始值开始。多副本部署时应按所有副本的上限合计估算下游连接和内存需求。

| 场景 | 启用方式 | 调节范围 |
| --- | --- | --- |
| [Kafka 非事务批量订阅](../src/Maomi.MQ.Kafka/USAGE.md#可选的批量自动调节) | 给 `SubscribeBatch` 设置 `s.AutoTune = new KafkaAutoTuneOptions()` | 按档位调整新批次的条数和字节限制，最高为 `BatchSize` 和 `MaxBatchBytes`。字节上限为 0 时只调条数 |
| [Pulsar Shared](../src/Maomi.MQ.Pulsar/USAGE.md#shared-自调并发) | 使用 `SubscribeAdaptive` 并传入 `PulsarAutoTuneOptions` | 只调同时处理消息的名额，上限为 `maxConcurrency`。缩容时等待在途任务结束 |

每个窗口默认至少 5 秒、32 次完成的处理尝试。样本不足时保持当前设置。成功吞吐按处理成功的消息数除以实际窗口时长，Kafka 的一次尝试可含多条消息。达到上限的处理样本占比至少 10% 时尝试向上调节，连续两个窗口有空余时试探降低。连续升档有收益时步长从 1 增加到 2、4。升档至少要提高 5% 的吞吐，降档可以容忍最多 3% 的下降，否则退回上一个设置。反复回退会把下次试探推迟 2、4、8、12 个窗口。处理耗时发生大幅变化时会重新建立比较基线。

失败尝试占比达到 2% 时优先降低设置，Pulsar 显式重投也计入失败。耗时只覆盖处理器及相关确认工作，队列里等待的时间需单独监控。默认策略在平均耗时超过 `TargetHandlerDuration`（默认 100 ms）时降档。若下游本身就需要 200 ms，设置 100 ms 可能让调节器持续降到最低档，也无法缩短这个固定开销。

### 多个订阅共用下游连接池

同一进程中的 Kafka 订阅和 Pulsar Shared 自动调节订阅可以共用一个 `SemaphoreSlim`。例如为共用订单库的消费者合计预留 8 个处理名额。分别在已有的 Kafka、Pulsar 注册代码中传入同一个实例。

```csharp
using var orderDbSlots = new SemaphoreSlim(8, 8);

kafka.SubscribeBatch<string, byte[], OrderSink>("orders", "analytics", s =>
{
    s.SharedHandlerSlots = orderDbSlots;
    s.MaxConcurrency = 6;
});

pulsar.SubscribeAdaptive<string, BillingHandler>(
    "persistent://public/default/invoices", "billing", Schema.String, 8,
    new PulsarAutoTuneOptions { SharedHandlerSlots = orderDbSlots });
```

每次调用处理器占一个名额，Kafka 一批占一个。名额在创建依赖作用域前获取，作用域释放后归还。Kafka 的重试等待、Pulsar 的框架自动确认及重投等待不占用名额。应用持有信号量直至所有消费者停机，上例的 `using` 作用域应覆盖宿主运行期。不要在处理器内部重复等待同一个信号量。

该上限只约束本进程内使用同一实例的处理器数量。若每个处理器并行打开多个数据库连接，或服务有多个副本，需分别计算连接预算。各订阅仍独立调节，无需开启资源反馈。

### 结合积压和进程开销

在已经启用自动调节的订阅上再设置 `UseResourceFeedback = true`。默认关闭。建议先观察 `OnSample` 的窗口记录，并结合外部端到端延迟判断。两种订阅各自拥有配置类型，继续使用现有的日志及 Meter。

- [Kafka](../src/Maomi.MQ.Kafka/USAGE.md#结合积压和进程资源调节) 通过本成员消费的分区高水位与连续处理进度估算积压。暂停抓取时高水位可能滞后。若有分区缺少数据，当前窗口积压值为空。
- [Pulsar Shared](../src/Maomi.MQ.Pulsar/USAGE.md#启用资源和积压反馈) 使用本地待处理队列长度。可通过 `BacklogProvider` 提供已缓存的订阅积压，回调应立即返回。多个成员共享同一订阅时，整个订阅的积压可能使多个成员一起扩容，请保留合适的单成员上限。
- 当积压上升，或超过窗口成功处理量的 10%，控制器也会识别到需求。若耗时超标，会尝试降一档。下一有效窗口若耗时改善不到 10%，暂停进一步试降 6 个有效窗口。仍有需求、吞吐下降超过 3% 且 CPU 没有持续饱和时，恢复试降前的档位。失败和内存保护优先。
- 仅 Kafka 在最低档、耗时仍超标、积压超过本窗口成功处理量的四分之一，且没有资源压力和保护等待时，可以向上试探一档。耗时仍超标时，要求吞吐至少增加 5%，且平均耗时增加不超过 10%，否则退回。此探测不增加同时执行的处理器数量。
- 连续两个窗口进程 CPU 使用率达到 90%，或连续两个窗口 GC 暂停占比达到 15%，暂停常规升档。GC 已提交内存达到运行时可用预算的 85% 时暂停升档，持续两个窗口则下降一档。该比例不涵盖全部进程原生内存。每次评估仍需满足最低样本数。

详见[反馈策略实测和复跑矩阵](../ben/Maomi.MQ.Workloads/feedback/README.md)。各阈值为当前实现的启发式设置，实际结果取决于采样窗口、负载和进程内其他任务。

建议先用少量订阅开启，观察调节日志、积压和端到端 P99，再扩大范围。参见[带负载变化的固定配置与自动调节实测](../ben/Maomi.MQ.Workloads/adaptive/README.md)。

## 源码目录与日志分类

[Kafka](../src/Maomi.MQ.Kafka/) 和 [Pulsar](../src/Maomi.MQ.Pulsar/) 的项目根目录只保留注册扩展和集群配置两个 C# 文件。公开接口、上下文和配置类型仍使用 `Maomi.MQ` 命名空间，应用代码继续使用 `using Maomi.MQ;`。

两个项目都按职责划分 `Producer`、`Consumer`、`Hosts`、`Diagnostics` 和 `Tuning`。内部实现使用对应的子命名空间，例如 `Maomi.MQ.Kafka.Hosts`。排查 Kafka 提交进度时，可查看 [Offsets](../src/Maomi.MQ.Kafka/Offsets/PartitionProgress.cs) 如何跟踪每个分区的完成顺序。排查 Pulsar 生产者复用时，可查看 [Connection](../src/Maomi.MQ.Pulsar/Connection/PulsarConnection.cs) 如何按别名查找生产者。

若使用完整类型名筛选 `ILogger<T>` 日志，请同步更新以下分类。按 `Maomi.MQ` 前缀筛选的配置和 OpenTelemetry 订阅名称保持不变。

| 原日志分类 | 当前日志分类 |
| --- | --- |
| `Maomi.MQ.KafkaPublisher` | `Maomi.MQ.Kafka.Producer.KafkaPublisher` |
| `Maomi.MQ.KafkaConsumerService` | `Maomi.MQ.Kafka.Hosts.KafkaConsumerService` |
| `Maomi.MQ.PulsarConsumerService` | `Maomi.MQ.Pulsar.Hosts.PulsarConsumerService` |

## 按场景运行

- [RabbitMQ 业务事务](../examples/07-Transaction/)展示提交订单、登记 Outbox 和处理 Inbox。[RabbitMQ 使用说明](../src/Maomi.MQ.RabbitMQ/USAGE.md)介绍原有消费模型。
- [Kafka 日志 Worker](../examples/09-Kafka/Maomi.MQ.Examples.Kafka.Worker/Program.cs)按条数、字节数和等待时间封批。先创建测试主题，再运行示例。[Kafka 使用说明](../src/Maomi.MQ.Kafka/USAGE.md)包含原生事务、分区并发和背压配置。
- [Pulsar 订单 Worker](../examples/10-Pulsar/Program.cs)发布同一个订单的多次状态变更，按 Key 接收并手动确认。[Pulsar 使用说明](../src/Maomi.MQ.Pulsar/USAGE.md)包含订阅选择、消息重投、延迟投递和 Reader。
- [Pulsar 本地事务示例](../examples/11-PulsarTransaction/Program.cs)在 PostgreSQL 中同时登记订单和事件，使用 KeyShared 分发并通过 Inbox 保护业务更新。独立的 [MediatR](../src/other/Maomi.MQ.Pulsar.MediatR/USAGE.md) 和 [FastEndpoints](../src/other/Maomi.MQ.Pulsar.FastEndpoints/USAGE.md) 扩展可接入已有处理器。
- [OpenTelemetry 接入](../src/OpenTelemetry.Instrumentation.MaomiMQ/USAGE.md)只需安装一个可选包。分别在 tracing 和 metrics 中注册 `AddMaomiMQInstrumentation()`，日志使用宿主的 `ILogger` 和日志导出器。按名称订阅不会自动配置导出端。

[包迁移与兼容性](./core-evolution.md) · [验证记录和复现命令](./multi-mq-validation.md)
