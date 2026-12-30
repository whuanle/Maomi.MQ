# Kafka 与 Pulsar 收发基准

变长 JSON、CDC 空值、热点订单和重投场景见[业务负载测试](../Maomi.MQ.Workloads/README.md)。

每次启动只运行一种模式，在同一个 .NET 10 进程中同时生产和消费。每条消息都带唯一序号和单调时钟时间戳。标准输出为单行 JSON，标准错误保留给运行时日志。退出码 0 表示收发校验通过，1 表示运行、校验或清理失败，2 表示参数无效。

请仅使用隔离测试环境。Kafka 示例使用明文连接，Pulsar 示例使用无需认证的服务和管理接口。每次运行生成独立的 `maomi-bench-{GUID}` 主题。正常退出或捕获到异常时，程序尝试移除该主题和对应消费组或订阅。强制终止进程时，请按本次输出中的 `settings.topic` 检查残留资源。

## 发布与快速检查

在仓库根目录运行，发布产物需要 .NET 10 Runtime。未设置明确服务地址时，程序不会连接默认 Broker。

```bash
dotnet publish ben/Maomi.MQ.Streaming.Benchmarks -c Release -o ./artifacts/streaming
cd ./artifacts/streaming
app=Maomi.MQ.Streaming.Benchmarks.dll
dotnet "$app" kafka-native --mock --count 8000 --warmup 512
dotnet "$app" kafka-maomi --mock --count 8000 --warmup 512 --diagnostics on
```

`--mock` 使用仅在该进程生命周期内存在的本地 librdkafka 模拟集群，固定四分区、一副本。模拟集群可验证收发逻辑，请勿把其结果用作真实吞吐量。

## Kafka

集群需允许创建和删除主题、读写及删除本次消费组。下面的命令适用于三个 Broker。只有一个 Broker 时改为 `--replicas 1`。

```bash
export MAOMI_KAFKA_BOOTSTRAP_SERVERS=kafka1:9092,kafka2:9092,kafka3:9092
for mode in kafka-native kafka-maomi; do
  dotnet "$app" "$mode" --count 100000 --warmup 4096 --payload 512 \
    --batch 256 --window 1024 --partitions 4 --replicas 3 --concurrency 4 \
    --diagnostics off --timeout 120 || exit 1
done
```

两种模式共用 `Acks.All`、幂等生产、Murmur2 分区、无压缩、5 ms linger、同样的整数 Key 和字节数组 Value。每个发送窗口等待全部交付报告。消费从最早位置开始，按分区凑批，首条消息等待上限 25 ms，已处理偏移量每 250 ms 聚合提交。调度和网络延迟可能使实际等待更长。

- `kafka-native` 使用 Confluent.Kafka 的 `ProduceAsync` 和 `Task.WhenAll`。一个轮询线程按分区收集消息并直接执行校验，适合作为轻量、无下游 I/O 的客户端基线。
- `kafka-maomi` 使用 `ProduceBatchAsync` 和 `SubscribeBatch`，每批单独创建 DI 作用域。每分区只允许一个处理批次，预取上限为四批。不同分区之间可并发，受 `--concurrency` 限制。
- 校验每批记录属于同一分区，Key 与消息序号一致，序号在每个分区内严格递增。固定长度的消息同时受条数和 `batch × payload` 的 Value 字节上限约束。生产窗口和消费批次无需整除消息总量。

## Pulsar

使用独立的 standalone 实例。管理接口需要允许读取本次主题的订阅及统计，删除订阅及主题。Pulsar 的服务地址和管理地址都必须从测试进程所在网络可达。

```bash
export MAOMI_PULSAR_URL=pulsar://pulsar:6650
export MAOMI_PULSAR_ADMIN_URL=http://pulsar:8080
for mode in pulsar-native pulsar-maomi; do
  dotnet "$app" "$mode" --count 50000 --warmup 2048 --payload 512 \
    --window 1024 --concurrency 8 --diagnostics off --timeout 120 || exit 1
done
```

两种模式都使用 `persistent://public/default/` 下的非分区主题、`Schema.ByteArray`、Shared 订阅和 Earliest 起始位置。生产者并发发送且等待每个窗口的结果。程序确认订阅已创建后才发送预热消息，在预热和测量结束后通过管理接口核对积压及未确认数均已归零。

- `pulsar-native` 直接使用 DotPulsar。单接收循环通过容量等于并发数的有界队列分发给多个处理任务，每条消息单独确认。
- `pulsar-maomi` 使用 `SendAsync` 和 `Subscribe(..., maxConcurrency, ...)`，每条消息使用自己的 DI 作用域，处理成功后由框架确认。Shared 允许乱序，校验关注唯一性和完整性。

## 参数与结果

| 参数 | 默认 | 含义 |
| --- | ---: | --- |
| `--count` | 100000 | 正式测量的消息条数 |
| `--warmup` | 4096 | 预热消息条数，至少 1 |
| `--payload` | 512 | 每条 Value 的字节数，含 4 字节序号和 8 字节时间戳，其余填零 |
| `--window` | 1024 | 一轮最多等待的生产确认数，Pulsar 同时将其用作 MaxPendingMessages 和 MessagePrefetchCount |
| `--batch` | 256 | Kafka 每分区消费批次的最大条数 |
| `--partitions` | 4 | Kafka 分区数 |
| `--replicas` | 1 | Kafka 副本数 |
| `--concurrency` | 4 | Maomi Kafka 跨分区处理并发上限及两种 Pulsar 模式的消费并发数 |
| `--diagnostics` | off | `on` 为对应的 Maomi 源开启全采样 ActivityListener 和 MeterListener，无网络导出。原生模式没有 Maomi 事件 |
| `--timeout` | 120 | 主运行流程取消时间，单位秒。客户端关闭与资源清理可能额外耗时 |

`messagesPerSecond` 是唯一收件数除以从首个测量窗口开始到生产确认和消费回调都完成的耗时。`sendsPerSecond` 单独按窗口生产确认耗时计算。P50、P95、P99 单位为毫秒，按每条消息写入时间戳至消费校验开始的时间计算，包含窗口内等待、网络、Broker 和消费排队时间。最终消费确认、额外 350 ms 的重复观察窗口、管理接口检查、客户端关闭和资源清理不计入吞吐和延迟。

`allocatedBytes`、`bytesPerMessage` 统计收发进程的托管分配，不含原生堆。序号与延迟样本数组在计时前分配，每条消息约占 8 字节，生成报告时另分配排序副本。`cpuMs` 是客户端进程累计 CPU 时间，`cpuCores` 是其与墙钟时间之比。`spans` 和 `measurements` 是测量及尾部观察期间的本地诊断回调数。

比较前先核对 `passed`、`failure`、`confirmed`、`unique`、`missing`、`duplicates`、`invalid`、`orderErrors` 和 Kafka 的 `largestBatch`。校验失败的运行不能作为吞吐样本。观察窗口只能检测本次运行中实际到达的重复消息。需要压测对比时，请固定 CPU、内存、网络拓扑和 Broker 配置，按实际速率调整预热与测量条数，交替运行每种模式至少三轮，分开报告诊断开启和关闭的数据。

## 实测结果

在同一台 Linux 主机中使用独立 Docker 网络。收发进程为 .NET 10.0.7，容器上限 2 CPU、1 GiB 内存。每组运行三轮，轮换执行顺序。每轮预热 4096 条，再用 512 B 消息、1024 条发送窗口进行正式测量。下表各列分别取三轮的中位数。延迟列是三轮对应分位数的中位数。

| 模式 | 消息/秒 | P50 ms | P95 ms | P99 ms | 托管分配 B/条 | CPU 核数 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Confluent.Kafka | 83,847 | 9.06 | 16.26 | 22.78 | 2,444 | 0.66 |
| Maomi Kafka 优化前 | 84,512 | 12.08 | 16.14 | 22.76 | 2,609 | 0.67 |
| Maomi Kafka 优化后 | 85,554 | 11.52 | 16.24 | 22.61 | 2,403 | 0.68 |
| Maomi Kafka 优化后，开启诊断 | 81,493 | 11.40 | 17.92 | 23.03 | 4,342 | 0.80 |
| DotPulsar | 33,757 | 19.78 | 73.91 | 96.17 | 10,608 | 1.92 |
| Maomi Pulsar | 31,849 | 19.60 | 69.53 | 79.51 | 11,509 | 1.94 |
| Maomi Pulsar 开启诊断 | 27,692 | 23.25 | 72.00 | 89.37 | 14,391 | 1.94 |

- Kafka 4.1.0 使用[三个 KRaft 节点](../../tests/infrastructure/cluster/kafka.yaml)，每个节点上限 1.5 CPU、1400 MiB 内存。每轮 50 万条，四分区、三副本、每批 256 条、处理并发上限 4。优化前为第一阶段保留的同一 API 构建，优化后复用等待数组、减少消息包装和分区对象分配，并在暂停前给即将完成的批次短暂的等待时间。测量后还修正了混合异常计数和取消等待，正常收发策略保持一致。
- Pulsar 4.0.15 使用独立 standalone 实例，上限 2 CPU、2700 MiB 内存。每轮 6 万条，Shared 并发 8。双 Broker 故障测试另行执行。两种 MQ 的拓扑和确认条件不同，表格只用于同一种 MQ 内部的比较。
- 诊断开启时在本地全采样，未连接导出器。关闭时没有 Activity 或 Meter 监听器。所有模式共 21 轮，654 万条正式测量消息均通过完整性检查，未观察到遗漏、重复或 Kafka 分区内乱序。

Kafka 的单条托管分配中位数降低约 7.9%。吞吐在不同轮次间波动明显，例如优化后三次约为 7.64 万、8.56 万、13.40 万条/秒。由此还不能断言吞吐有稳定提升。Pulsar 的收发进程在这组负载下接近 2 核配额，建议先结合业务处理耗时调整并发度，再评估横向扩容。以上均为短时功能和性能对照，未得到生产容量上限。

[各轮原始测量字段](./results.csv)中，old 表示第一阶段构建，带加号的组表示启用了本地诊断。表中各数字可用以下参数配合前面的环境变量复测。保留旧构建时可在独立发布目录替换旧 Kafka DLL 做相同输入的对照。

```bash
dotnet "$app" kafka-maomi --count 500000 --warmup 4096 --payload 512 --window 1024 --batch 256 --partitions 4 --replicas 3 --concurrency 4 --diagnostics off
dotnet "$app" pulsar-maomi --count 60000 --warmup 4096 --payload 512 --window 1024 --concurrency 8 --diagnostics off
```
