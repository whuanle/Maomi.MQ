# Maomi.MQ.Kafka

面向日志采集、流式转换和批量入库。使用 Confluent.Kafka 的消息、分区、消费组、交付报告和事务 API。可与 RabbitMQ、Pulsar 共存，独立安装时无需引用 Maomi.MQ.Core、数据库事务包或其它 MQ 客户端。

## 复用消息序列化器

安装 [Maomi.MQ.Kafka.Serialization](../serializers/Maomi.MQ.Kafka.Serialization/USAGE.md) 后，`AddProducer`、`Subscribe` 和 `SubscribeBatch` 可直接接收 `IMessageSerializer`。支持 JSON、Google.Protobuf、protobuf-net、MessagePack、Thrift 和自定义实现。

```csharp
var codec = new GoogleProtobufMessageSerializer(); // Maomi.MQ.Message.Protobuf
kafka.AddProducer<string, OrderCreated>(codec);
kafka.Subscribe<string, OrderCreated, Billing>("orders", "billing", codec);
```

## 批量生产和消费

以下代码适用于 .NET Generic Host。每个连接名有独立的客户端配置，生产者按连接名和键值类型注册为单例。每个订阅启动一个消费组成员。

```csharp
using Confluent.Kafka;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddMaomiKafka("logs", kafka =>
{
    kafka.Client.BootstrapServers = "localhost:9092";
    kafka.AddProducer<string, byte[]>(p =>
    {
        p.EnableIdempotence = true;
        p.CompressionType = CompressionType.Lz4;
        p.LingerMs = 5;
    });
    kafka.SubscribeBatch<string, byte[], LogSink>("access", "analytics", s =>
    {
        s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
        s.Config.AllowAutoCreateTopics = false;
        s.MaxConcurrency = 8;
        s.PrefetchBatchesPerPartition = 4;
        s.BatchSize = 500;
        s.BatchTimeout = TimeSpan.FromMilliseconds(100);
        s.MaxBatchBytes = 1024 * 1024;
    });
});

using var host = builder.Build();
await host.StartAsync();
var producer = host.Services.GetRequiredKeyedService<IKafkaProducer<string, byte[]>>("logs");
var reports = await producer.ProduceBatchAsync("access", new[]
{
    new Message<string, byte[]> { Key = "web-1", Value = "GET /"u8.ToArray() },
    new Message<string, byte[]> { Key = "web-2", Value = "GET /status"u8.ToArray() },
});
Console.WriteLine(reports[0].TopicPartitionOffset);
await host.WaitForShutdownAsync();

sealed class LogSink : IKafkaBatchConsumer<string, byte[]>
{
    public Task ConsumeAsync(KafkaBatchContext<string, byte[]> batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Console.WriteLine($"{batch.Record.TopicPartition}: {batch.Records.Count} records");
        return Task.CompletedTask;
    }
}
```

预先创建 `access` 主题。单条处理可用 `Subscribe<TKey, TValue, THandler>` 和 `IKafkaConsumer<TKey, TValue>`，从 `KafkaConsumeContext<TKey, TValue>.Record` 取得原生记录。自定义序列化器通过 `AddProducer` 的第二个参数配置，反序列化器通过订阅的 `ConfigureBuilder` 配置。分区分配、撤销和丢失回调由框架管理。

生产者可指定 `TopicPartition`，也可传入主题名交给 Kafka 分区器处理。消息保留原生 Key、Headers 和 Timestamp。`ProduceBatchAsync` 按窗口并行等待交付报告，默认每次调用最多等待 1024 条，返回顺序与输入一致。网络批量与压缩受 `ProducerConfig` 控制。批次失败可能已有部分消息交付，取消等待也不能撤回已发送的消息。需要生产者事务时使用独立的事务生产者。高吞吐入口还可通过 `producer.Native.Produce` 配合原生回调发送，直接调用原生 API 时需自行处理链路头和指标。

## 分区并发和背压

- 单个消费线程负责读取、暂停、恢复、提交和分区变更。不同分区可并行处理，`MaxConcurrency` 限制一个订阅同时运行的处理任务，默认 4。每次处理尝试独立创建 DI 作用域。阻塞式下游应使用异步 API 并响应取消。
- 每批只含一个分区的记录。达到条数、字节数或首条消息等待时间中的任一个阈值即可封批。下游积压时，封批后的调度仍可能等待工作槽位。`MaxBatchBytes` 默认关闭，开启后按 byte[] 长度或字符串 UTF-8 字节数估算 Value，自定义类型提供 `EstimateBytes`。单条超出限制时独立成批。
- 每个分区默认仅允许 1 个在途批次，额外预取 1 批。日志处理需要保持分区顺序，同时希望减少暂停和恢复次数时，可单独增大 `PrefetchBatchesPerPartition`。例如设为 4，缓存满 4 批后暂停该分区，降到 2 批或更少时恢复。跨越字节边界时可额外暂存一条记录。预取不会增加处理器并发数。
- 缓存刚满时，`PauseGracePeriod` 允许消费线程短暂等待最早的在途批次完成，减少暂停和重新抓取。单条消费默认立即暂停，批量默认等待最多 4 毫秒。一次超时后，在接下来的 4 倍等待时长内，其他满载分区直接暂停。对其他分区的响应时间敏感时，设为 `TimeSpan.Zero`，优先通过预取调节吞吐。避免设置过长的等待时间，以免影响消费轮询和组成员变更。
- 估算内存时按分区数量乘以每分区预取和在途批数之和，再乘以每批消息体积。还要为解码对象、Headers、超大单条消息和原生客户端的预取缓存预留空间。客户端缓存另受 `QueuedMaxMessagesKbytes` 等配置限制。
- 允许乱序处理时可将 `MaxInFlightBatchesPerPartition` 调大。按**实际投递顺序**提交已全部成功的前缀。如果 40 和 42 先完成，41 仍执行中，最多提交 41。等 41 成功后可提交 43。若压缩主题实际仅投递 40 和 42，二者成功即可提交 43。后续批次的外部副作用可能先发生，需要业务能容忍乱序和重放。

## 可选的批量自动调节

多个订阅共用数据库时，可以将同一个应用持有的 `SemaphoreSlim` 赋给各订阅的 `SharedHandlerSlots`。每次处理尝试占一个名额，结束后释放，重试等待不占名额。固定和自动批量均可使用。信号量应在全部消费者停机后释放。

日志量或下游写入耗时波动时，可在 `SubscribeBatch` 中启用 `AutoTune`。默认值为 `null`，关闭时始终使用固定批量。以下示例让每个消费组成员在 64 至 500 条、128 KiB 至 1 MiB 之间调节各分区的新批次。

```csharp
kafka.SubscribeBatch<string, byte[], LogSink>("access", "analytics", s =>
{
    s.BatchSize = 500;
    s.MaxBatchBytes = 1024 * 1024;
    s.AutoTune = new KafkaAutoTuneOptions
    {
        MinBatchSize = 64,
        MinBatchBytes = 128 * 1024,
        SampleInterval = TimeSpan.FromSeconds(5),
        TargetHandlerDuration = TimeSpan.FromMilliseconds(100),
        MinSamples = 32,
        OnChanged = (count, bytes) => Console.WriteLine($"Batch limits now {count} records, {bytes} bytes"),
    };
});
```

启动时从最小档开始。相邻档的条数和字节上限分别翻倍，达到用户配置的最大值后停止增长。示例中的条数档位为 64、128、256、500。若 `MaxBatchBytes = 0`，仅调条数，此时回调中的字节上限为 0。最小值不能超过相应的有效上限。超大单条仍可单独成批。

每个订阅汇总处理尝试的耗时、成功条数、错误和满批情况。样本足够时，控制器根据吞吐变化试探调整，吞吐收益不足时回退，错误率或平均耗时过高时降低上限。采样周期至少 100 毫秒。处理时间目标针对平均耗时，不保证单批截止时间。

消费线程只在新批次加入第一条记录时读取当前档位。正在收集、排队或执行的批次保持原有边界，重平衡时清空观测窗口并保留当前档位。自动调节不会修改并发、预取、超时和位点提交策略。仅支持非事务的批量处理器，单条订阅或 `Transactional` 模式启用时会在注册阶段报错。

档位变化时会记录原因、吞吐和耗时，并在 `Maomi.MQ.Kafka` Meter 上记录 `maomi.mq.kafka.batch.limit.records` 和 `maomi.mq.kafka.batch.limit.bytes` 两个直方图。禁用字节限制时不记录后者。`OnChanged` 在消费线程执行，应快速返回。回调异常会写入警告，处理器和位点提交继续运行。

### 结合积压和进程资源调节

同一进程内的其他任务可能抢占 CPU 和内存。希望调节时考虑这些因素，可在上述批量订阅中设置以下选项。资源反馈默认关闭，关闭时不会为调节读取水位或触发 `OnSample`。

```csharp
s.AutoTune = new KafkaAutoTuneOptions
{
    UseResourceFeedback = true,
    OnSample = sample =>
    {
        var backlog = sample.Backlog?.ToString() ?? "unknown";
        Console.WriteLine($"backlog={backlog} cpu={sample.CpuRatio:P0} memory={sample.MemoryRatio:P0} " +
            $"gc={sample.GcPauseRatio:P0} rate={sample.Throughput:F1}/s " +
            $"mean={sample.MeanDurationMs:F1}ms reason={sample.Reason}");
    },
};
```

每个窗口结束时，消费线程读取本成员当前分区的 `GetWatermarkOffsets` 本地缓存，无需请求 Broker。对每个分区，从高水位减去已连续处理完成的下一偏移量，最后求和。尚无完成批次时以首次投递的偏移量为起点。例如高水位为 105，记录 100–102 正在处理，103–104 已预取，则估计积压为 5。前一批成功后，估计值变为 2，无需等到下一个提交周期。

该数值反映当前成员的偏移量差。压缩、事务控制记录、暂停抓取或缓存更新延迟均会影响估计。没有分区、任一分区尚无投递起点、水位缺失或读取失败时返回 `null`，不会把未知值当作零或重复使用上次结果。重平衡后清空历史窗口，只保留仍归本成员所有的分区进度。

- `CpuRatio` 使用进程 CPU 时间增量除以运行时可见的处理器数量和窗口时长。
- `MemoryRatio` 使用最近一次 GC 报告的已提交字节数除以运行时可用内存预算。`GcPauseRatio` 使用窗口内 GC 暂停时间占比。三项比率范围均为 0 到 1，包含进程内其他业务的开销。
- 观察到积压增长时，控制器可尝试提高批量。持续 CPU 或 GC 暂停压力会暂停常规升档，持续内存压力可触发降档。处理变慢时先试探缩小一档，结合耗时与吞吐判断是否保留变化。

每个完整窗口均可产生 `OnSample`，包括档位不变时。该回调与 `OnChanged` 一样在消费线程同步执行，应避免阻塞。异常会隔离并记录警告。窗口详情写入 Debug 日志。对应的直方图使用 `maomi.mq.kafka.tuning.` 前缀及 `backlog`、`cpu_ratio`、`memory_ratio`、`gc_pause_ratio` 后缀，未知的积压值不写入直方图。

## 提交与失败

| CommitMode | 行为 |
| --- | --- |
| AfterBatch（默认） | 处理成功后按分区聚合进度，消费线程按 `CommitInterval` 提交，默认 250 毫秒 |
| Manual | 持久化成功后调用 `context.RequestCommit()`。仅当前尝试正常返回才生效。漏调用视为失败，仍按周期提交 |
| Transactional | 处理器负责把输出和下一偏移量一起提交至 Kafka 事务。框架不再提交消费组偏移量 |

默认 `RetryCount = 0`。开启重试后，失败会延迟 `RetryDelay` 并重试整批。耗尽后消费服务失败，宿主按其后台服务异常策略处理。停机、撤销或丢失分区会取消对应任务，旧分配迟到的完成通知无法推进新分配的进度。最近成功但尚未提交的记录可能重放。数据库写入应自行处理幂等，建议使用 Topic、Partition 和 Offset 作为去重依据。

处理器重试和位点提交重试相互独立。遇到组协调器选举、重平衡或临时网络错误时，框架保留仍拥有的分区进度，在后续提交周期内最多重试 7 次。等待从 100 毫秒开始，按倍数增加至 2 秒，等待期间继续轮询。权限错误、致命错误和过期的组代次会直接抛出。使用 `PartitionAssignmentStrategy.CooperativeSticky` 时，框架只取消被撤销分区的工作，保留其他分区的在途批次和暂停状态。

## Kafka 原生事务

让一个串行处理器独占一个配置了稳定且实例间唯一的 `TransactionalId` 的生产者。在宿主启动前对该实例调用一次 `producer.Native.InitTransactions(TimeSpan.FromSeconds(30))`，确保 Broker 已启用相应能力。订阅的 `CommitMode` 设为 `KafkaCommitMode.Transactional`，`MaxConcurrency` 和 `MaxInFlightBatchesPerPartition` 都为 1。此模式使用 `ReadCommitted`。以下示例演示处理器在正常路径提交输出及消费组进度。

```csharp
static async Task ForwardAsync(
    IKafkaProducer<string, byte[]> producer,
    KafkaBatchContext<string, byte[]> batch,
    CancellationToken ct)
{
    var native = producer.Native;
    native.BeginTransaction();
    try
    {
        var output = batch.Records.Select(r => r.Message).ToArray();
        await producer.ProduceBatchAsync("access-clean", output, cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        native.SendOffsetsToTransaction(
            new[] { batch.NextOffset }, batch.GroupMetadata!, TimeSpan.FromSeconds(10));
    }
    catch
    {
        native.AbortTransaction();
        throw;
    }

    try
    {
        native.CommitTransaction();
    }
    catch (KafkaTxnRequiresAbortException)
    {
        native.AbortTransaction();
        throw;
    }
}
```

消费组元数据在分发时获取。处理器必须等到事务成功才可返回，框架无法从返回值核实 Broker 已提交。分区撤销时应停止处理并中止仍可中止的事务。组成员变更后，旧批次携带的组元数据可能已失效。如果 Broker 拒绝旧代次的偏移量提交，应中止事务并由新分配重新读取，不能把旧批次改用新代次提交。提交结果不明或发生不可恢复错误时应停止处理，由应用按 Kafka 原生异常语义恢复，避免盲目重试整个处理器。不要让多个订阅共用一个事务生产者。这些事务仅涵盖 Kafka 内部读写，不涵盖外部数据库和 HTTP 调用。

## 观测与运行示例

ActivitySource 和 Meter 均为 `Maomi.MQ.Kafka`。发送时复制消息头并传播 W3C 上下文。单条消费沿用父上下文，多条批次使用 ActivityLink。指标包含发送量、处理量、失败次数、提交次数、分配次数和处理耗时，日志通过 ILogger 输出。

仓库示例 `examples/09-Kafka/Maomi.MQ.Examples.Kafka.Worker` 在启动时向预先创建的测试主题写入 300 条日志，再持续批量消费。通过环境变量 `MAOMI_KAFKA_BOOTSTRAP_SERVERS`、`MAOMI_KAFKA_TOPIC` 和 `MAOMI_KAFKA_GROUP` 指定地址、主题和组。默认值为 `localhost:9092`、`maomi-demo-logs`、`maomi-demo-log-sink`。设置 `MAOMI_KAFKA_USERNAME` 和 `MAOMI_KAFKA_PASSWORD` 后，示例和集成测试使用 SCRAM-SHA-512 与 SASL_PLAINTEXT，仅适用于可信测试网络。生产连接可在 `Client` 中配置 TLS。

```powershell
dotnet run --project examples/09-Kafka/Maomi.MQ.Examples.Kafka.Worker -f net10.0
dotnet test tests/Maomi.MQ.Kafka.UnitTests -f net10.0
dotnet test tests/Maomi.MQ.Kafka.IntegrationTests -f net10.0
```

单测通过 librdkafka 模拟 Broker 运行。真实集成测试仅在指定 `MAOMI_KAFKA_BOOTSTRAP_SERVERS` 时运行，每次生成唯一主题和组名，测试身份需具备创建、读写、组管理、事务及清理权限。测试覆盖消费组成员变化、重建服务后的重放以及原生生产事务回滚与提交可见性。`CooperativeSticky_RevokesOnlyTransferredWorkAndPreservesPausedPartitions` 验证局部撤销、其余暂停分区的处理进度和原分区重新接管。`TransactionalConsumer_FencesStaleOffsetsAndCommitsOutput` 使用两个临时主题验证回滚、经典组协议下的全量分区撤销、旧代次的提交拒绝、重新投递和输出可见性。这组用例使用单副本临时主题。
