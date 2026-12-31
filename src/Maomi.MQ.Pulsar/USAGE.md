# Maomi.MQ.Pulsar

本包直接使用 DotPulsar 的 Schema、消息元数据和订阅模型。只需引用 `Maomi.MQ.Pulsar`，运行托管消费者时再使用 `Microsoft.Extensions.Hosting`。没有 RabbitMQ、Kafka、本地消息表或统一消息信封依赖。

## 按需安装扩展

| 包 | 适用场景 |
| --- | --- |
| [Maomi.MQ.Pulsar.Serialization](../serializers/Maomi.MQ.Pulsar.Serialization/USAGE.md) | 用 `serializer.AsPulsarSchema<T>()` 在生产、订阅和 Reader 中复用 JSON、Protobuf、protobuf-net、MessagePack、Thrift 或自定义序列化器 |
| `Maomi.MQ.Pulsar.Transaction` | PostgreSQL、MySQL 8、SQL Server 的发件箱和收件箱，使用 `AddMaomiPulsarTransactions` |
| `Maomi.MQ.Pulsar.Transaction.EFCore` | 使用当前 EF Core 事务登记事件，或通过独立 DbContext 处理一次消费 |
| `Maomi.MQ.Pulsar.MediatR` | 将投递转发给 MediatR 命令或通知处理器 |
| `Maomi.MQ.Pulsar.FastEndpoints` | 在每条消息的 DI 作用域中执行 FastEndpoints 命令或事件处理器 |

每个扩展均有独立的 USAGE.md。事务示例见 [PostgreSQL 订单 Worker](https://github.com/whuanle/Maomi.MQ/blob/main/examples/11-PulsarTransaction/Program.cs)。

## 注册连接与订阅

```csharp
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;

const string topic = "persistent://public/default/orders";
services.AddMaomiPulsar("events", options =>
{
    options.Client.ServiceUrl(new Uri("pulsar://127.0.0.1:6650"));
    options.Producer("orders", topic, Schema.String, p => p.MaxPendingMessages = 2048);
    options.Subscribe<string, BillingHandler>(topic, "billing", Schema.String, c =>
    {
        c.SubscriptionType = SubscriptionType.Shared;
        c.InitialPosition = SubscriptionInitialPosition.Earliest;
        c.MessagePrefetchCount = 128;
    }, autoAcknowledge: false, failureDelay: TimeSpan.FromSeconds(2));
});

sealed class BillingHandler : IPulsarConsumer<string>
{
    public async Task ConsumeAsync(PulsarConsumeContext<string> context)
    {
        var message = context.Message;
        Console.WriteLine($"{message.MessageId} {message.Key} {message.Value()}");
        await context.AcknowledgeAsync();
    }
}
```

每次 `Subscribe` 启动一个托管消费者，默认按接收顺序逐条处理。每条消息使用独立 DI 作用域。默认使用 Shared，Earliest 只决定新订阅的初始位置。客户端认证、TLS、状态变更和异常处理通过 `options.Client` 配置。

| 订阅 | 适用场景 | 确认和重投 |
| --- | --- | --- |
| Shared | 无顺序要求的并行任务 | 单条确认，按消息 ID 请求重投 |
| KeyShared | 同一订单交给同一成员按序处理 | 发送时设置稳定 Key，单条确认，按 ID 请求重投。重投时需考虑重复和乱序 |
| Exclusive | 唯一活跃消费者 | 支持累计确认，重投影响未确认消息。第二个消费者触发 ConsumerBusy，客户端默认可重试 |
| Failover | 主备消费 | 支持累计确认，重投影响未确认消息。可用 PriorityLevel 控制优先级 |

默认在处理成功且作用域释放后确认。关闭自动确认后，处理函数必须显式调用 `AcknowledgeAsync()`、`AcknowledgeCumulativeAsync()` 或 `RedeliverAsync()` 之一。显式确认立即发给客户端，后续异常不能撤销，务必在业务成功后确认。只有确认此前所有消息均处理完毕时才可累计确认。Shared 和 KeyShared 会拒绝累计确认。

未确认的处理异常、手动模式漏确认会等待 `failureDelay` 后请求重投，默认等待一秒。显式请求重投不等待。停机取消时不再自动确认。确认本身失败时将异常传回宿主，不尝试发送相反的命令。应用应按业务键实现幂等，对持续失败的消息自行制定隔离和重投上限。

## 并发消费

通过 `maxConcurrency` 控制**单个订阅成员**可同时执行的处理函数数量。原来的注册方式与显式传入 `1` 均走串行路径。下面的订单订阅最多同时处理四条消息，同一个订单的处理函数按接收顺序执行。

```csharp
options.Subscribe<string, BillingHandler>(
    topic, "billing-by-order", Schema.String, maxConcurrency: 4,
    configure: c =>
    {
        c.SubscriptionType = SubscriptionType.KeyShared;
        c.AllowOutOfOrderDeliver = false;
        c.MessagePrefetchCount = 32;
    },
    autoAcknowledge: false);
```

- Shared 模式下，N 个处理任务共享容量为 N 的队列。适合无顺序要求的独立工作，例如并行写入多个日志目标。完成顺序可以与接收顺序不同。
- KeyShared 模式下，按 `OrderingKey` 优先、其次 `Key` 的顺序选取分组键。文本键按 UTF-8 字节计算，同样的二进制键进入同一队列。无键消息共用一个队列。每个队列一次处理一条，额外缓存一条。热点键和哈希冲突会影响并行度。重投、成员重分配时仍要处理重复或乱序。
- Exclusive 和 Failover 的并发度只能为 1。注册时会拒绝更大的值，防止累计确认越过尚未处理的消息。

并发度为 N 且 N 大于 1 时，框架最多同时持有 N 条处理中消息、N 条排队消息和一条等待入队的消息。任一目标队列满时接收循环会等待空位，DotPulsar 的预取缓存由 `MessagePrefetchCount` 单独控制。可通过增加订阅成员或部署多个 Worker 横向扩展。若自行将处理器注册为单例，请保证其支持并发调用。

每个处理任务独立确认或请求重投。接收或确认故障会取消同一成员的其他处理任务，并在任务结束后释放原生消费者。业务 I/O 应传入 `context.CancellationToken`，让停机和故障处理及时结束。尚未确认的消息由后续消费者接管。

## Shared 自调并发

多个订阅共用数据库时，可以在各自的 `PulsarAutoTuneOptions.SharedHandlerSlots` 中传入同一个应用持有的 `SemaphoreSlim`。Kafka 订阅也可以复用该实例。每次处理占一个名额，等待名额可随宿主停机取消。信号量应在全部消费者停机后释放。

独立任务的下游处理能力会波动时，可改用 `SubscribeAdaptive`。下面的订阅以两个处理名额启动，在 1 到 12 之间调节。使用普通 `Subscribe` 时维持原来的串行或固定并发方式。

```csharp
options.SubscribeAdaptive<string, BillingHandler>(
    topic, "billing", Schema.String, maxConcurrency: 12,
    tuning: new PulsarAutoTuneOptions
    {
        MinConcurrency = 1,
        InitialConcurrency = 2,
        SampleInterval = TimeSpan.FromSeconds(5),
        TargetHandlerDuration = TimeSpan.FromMilliseconds(100),
        MinSamples = 32,
        OnChanged = target => Console.WriteLine($"Processing slots = {target}"),
    },
    configure: consumer => consumer.MessagePrefetchCount = 64,
    autoAcknowledge: false);
```

只有 Shared 支持自调。KeyShared、Exclusive 和 Failover 在注册时会被拒绝。配置必须满足 `1 ≤ MinConcurrency ≤ InitialConcurrency ≤ maxConcurrency`，采样间隔至少 100 ms，目标耗时为正，最低样本数至少为 1。示例列出的五项数值均为默认值。

每个订阅成员独立采样处理吞吐、平均耗时、失败和繁忙状态。耗时包括作用域释放和确认，重投计入失败。达到最低样本数后，控制器会尝试调整并发度并比较收益。失败率过高或平均耗时超过目标时会降低并发度，正在处理的消息继续完成。目标耗时不能保证每条消息的处理时限。

接收循环保持独立，框架队列容量仍由 `maxConcurrency` 限制，不会自动修改客户端预取量。目标变化会写入 Information 日志，`Maomi.MQ.Pulsar` 的直方图 `maomi.mq.pulsar.consumer.concurrency` 记录初始值和变更后的目标。可选 `OnChanged` 只在目标变化时调用，请让回调快速返回。回调异常会写入警告日志，消费继续执行。

### 启用资源和积压反馈

`UseResourceFeedback` 默认为 `false`，此时不采集资源样本，也不调用 `BacklogProvider` 和 `OnSample`。如需要把 CPU、内存、GC 暂停和订阅积压纳入决策，可以把下面的 `tuning` 传给 `SubscribeAdaptive`。

```csharp
long latestBacklog = -1;
// 应用的后台采集任务在取得新值后调用 Interlocked.Exchange(ref latestBacklog, value)。
var tuning = new PulsarAutoTuneOptions
{
    UseResourceFeedback = true,
    BacklogProvider = () => Interlocked.Read(ref latestBacklog),
    OnSample = sample => Console.WriteLine(
        $"backlog={sample.Backlog} cpu={sample.CpuRatio:P1} memory={sample.MemoryRatio:P1} " +
        $"gc={sample.GcPauseRatio:P1} messages/s={sample.Throughput:F1} " +
        $"mean={sample.MeanDurationMs:F1}ms reason={sample.Reason}"),
};
```

评估任务每个采样窗口最多读取一次积压。建议由应用已有的监控任务异步刷新该订阅的缓存值，并在数据过期时返回 `null`。回调只读取缓存，避免同步请求管理 API。框架无需 Pulsar 管理客户端或额外的管理凭据。

零代表订阅没有积压。未提供回调、返回 `null` 或负数、读取时抛出异常，均使用这个订阅成员的本地 Shared 队列长度。该长度不含正在处理的消息、客户端预取和 Broker 上尚未发出的消息。即使目标并发度未变化，已完成的反馈窗口也会触发 `OnSample`。回调在评估任务中同步执行，异常会记录警告并隔离。

三个资源比例都在 0 到 1 之间。CPU 比例取进程在窗口内新增的 CPU 时间，除以 `Environment.ProcessorCount` 和窗口时长。内存比例取最近一次 GC 报告的 `TotalCommittedBytes / TotalAvailableMemoryBytes`。暂停比例取 `GC.GetTotalPauseDuration()` 的窗口增量除以窗口时长。它们反映整个进程的开销，其他业务也会影响读数。持续 CPU 或 GC 暂停压力会暂停常规扩容，持续内存压力可降低并发度。处理耗时超标时，控制器会观察减小并发度是否有帮助。

反馈样本写入 Debug 日志和两个直方图。`maomi.mq.pulsar.consumer.backlog` 的 `maomi.mq.backlog.source` 标签区分 `subscription` 和 `local`。`maomi.mq.pulsar.consumer.resource.ratio` 的 `maomi.mq.resource` 标签区分 `cpu`、`memory` 和 `gc_pause`。

## 发布、延迟投递与 Reader

```csharp
var connection = serviceProvider.GetRequiredKeyedService<IPulsarConnection>("events");
var producer = connection.GetProducer<string>("orders");
var metadata = new MessageMetadata
{
    Key = "order-42",
    ["tenant"] = "east",
    DeliverAtTimeAsDateTimeOffset = DateTimeOffset.UtcNow.AddSeconds(30),
};
MessageId id = await producer.SendAsync("paid", metadata, cancellationToken);

await using var reader = connection.CreateReader(new ReaderOptions<string>(id, topic, Schema.String));
var replay = await reader.Receive(cancellationToken);
```

延迟投递示例使用 Shared 订阅，依赖 Broker 启用延迟投递。Reader 用独立游标读取保留的数据，不推进业务订阅。DotPulsar 5.3.4 配合 Pulsar 4.0.15 单机环境实测从指定 ID 开始读取，包含该条消息。业务订阅已经确认且 Broker 已清理的数据无法通过 Reader 恢复。

每个连接仅缓存显式注册的生产者，首次使用时创建。同一主题采用不同 Schema 或配置时请注册不同别名，Schema 必须满足 Broker 的兼容性策略。默认 `MaxPendingMessages` 为 1000。临时主题可通过 `connection.Client.CreateProducer(...)` 创建并由调用方异步释放。连接、注册的生产者和按连接名解析的原生 `IPulsarClient` 由 DI 管理。自行创建 ServiceProvider 时请用 `await using` 释放。

## 观测与验证

`SendAsync` 和托管消费者使用 `Maomi.MQ.Pulsar` 作为 ActivitySource 和 Meter 名。通过消息属性传递 W3C 的 `traceparent` 和 `tracestate`，每次发布请新建元数据。计数器 `maomi.mq.pulsar.messages` 和耗时直方图 `maomi.mq.pulsar.duration` 只按操作和结果区分。直接访问 `producer.Native`、`connection.Client` 或 Reader 的操作由原生客户端负责。

从仓库根目录运行独立 Worker。每次启动会发布四个订单的创建、支付和发货事件，使用 KeyShared 和四个并发处理任务消费，随后继续监听。按 Ctrl+C 退出。

```powershell
$env:MAOMI_PULSAR_URL = "pulsar://127.0.0.1:6650"
dotnet run --project examples/10-Pulsar -f net10.0
```

集成测试仅用于专用测试 Broker，使用 public/default 下的独立 GUID 主题。测试需要创建订阅、查看统计、卸载和删除本次主题的权限。缺少任一环境变量时自动跳过。

```powershell
$env:MAOMI_PULSAR_URL = "pulsar://127.0.0.1:6650"
$env:MAOMI_PULSAR_ADMIN_URL = "http://127.0.0.1:18081"
dotnet test tests/Maomi.MQ.Pulsar.IntegrationTests
```
