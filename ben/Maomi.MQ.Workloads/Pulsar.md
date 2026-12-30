# Pulsar 业务负载

从仓库根目录运行。只使用独立的无认证测试实例，客户端与管理 API 都必须可达。每轮自动创建一个 `persistent://public/default/maomi-workload-<场景>-<GUID>` 主题和 `business-worker` 订阅。使用后先释放客户端，再通过管理 API 删除本轮订阅和主题，不强制踢出其他客户端。Ctrl+C 会触发清理。若进程被强制终止，可根据标准错误输出的唯一主题名核对遗留资源。

```powershell
$env:MAOMI_PULSAR_URL = "pulsar://127.0.0.1:6650"
$env:MAOMI_PULSAR_ADMIN_URL = "http://127.0.0.1:18081"
dotnet build ben/Maomi.MQ.Workloads -c Release
dotnet run --project ben/Maomi.MQ.Workloads -c Release --no-build -- selftest
foreach ($scenario in "orders", "hotorders", "jobs") {
    dotnet run --project ben/Maomi.MQ.Workloads -c Release --no-build -- $scenario --count 50000 --concurrency 8 --seed 42 --timeout 240
    if ($LASTEXITCODE -ne 0) { throw "Failed workload $scenario" }
}
```

## 三种负载

`--count` 是正式业务事件数。预热消息和重投不占用这个配额。下表按 50,000 条计算。

| 场景 | 合成业务数据 | 订阅与校验 |
| --- | --- | --- |
| `orders` | 10,000 个订单，每个订单依次创建、支付、分配库存、打包、发货 | KeyShared 按订单号分流，逐订单校验版本从 1 连续递增，同一订单的处理函数不能重叠 |
| `hotorders` | 25,000 条事件来自 16 个大订单，含多次分配明细，其余来自 5,000 个常规订单 | 与 orders 使用相同的 32 条发送窗口，比较键集中程度对吞吐和尾延迟的影响 |
| `jobs` | 50,000 张发票，500 次模拟慢操作，每次额外等待 10 ms。250 次模拟已入账、尚未确认时的失败 | Shared 并发执行，首投失败按消息 ID 显式请求重投。预期共处理 50,250 次，仅入账 50,000 次，跳过 250 次重复入账 |

每条消息在发送时生成 UTF-8 JSON，包含实体编号、事件 ID、版本、动作、发生时间、客户、区域、币种、金额及 2 至 4 条商品明细。消费端反序列化并校验消息键、事件路径、金额和版本。参数和种子相同即可复现数据，计时使用进程内单调时钟，不写入业务 JSON。订单场景按窗口等候发布确认，避免同一个订单的多个版本同时等待发布。小样本会缩小发送窗口和热点键集合。任务场景使用 512 条发送窗口。

每轮使用一个生产者与一个托管订阅成员。并发度是该成员的处理任务上限。生产者 `MaxPendingMessages` 和消费者 `MessagePrefetchCount` 都设为 1024。KeyShared 按键分配有界队列，热键和哈希碰撞会形成局部等待。可分别使用 `--concurrency 1`、`4`、`8`、`16` 观察趋势。更改并发度时保持服务器、种子、场景和消息数一致。

## 如何读结果

标准输出为一行 JSON，业务校验失败时退出码为 1。启动、建立订阅、最多 1024 条预热、最后的 Broker 排空检查和资源清理不计入正式耗时。

| 指标 | 计算口径 |
| --- | --- |
| `seconds`、`messagesPerSecond` | 从开始生成第一条正式消息到全部发布确认和全部唯一消息处理确认均完成。分子只计成功确认的唯一业务消息 |
| `p50Ms`、`p95Ms`、`p99Ms` | 从生成 JSON 前到业务处理完且单条确认调用完成。包含发送、排队、消费、模拟慢任务和必要的重投，采用最近秩百分位 |
| `confirmed`、`acknowledged`、`unique` | 生产者取得消息 ID 的次数、成功调用消费确认的次数、最终确认的唯一事件数 |
| `missing`、`duplicates`、`orderErrors` | 尚未成功确认的事件数、重复成功确认数、版本不连续或同键并发的次数。计划重投只在最终成功时确认一次 |
| `redeliveries`、`unexpectedRedeliveries` | 以业务事件 ID 统计重复投递及计划外重复。另列 `brokerReportedRedeliveries` 供对照 |
| `effects`、`idempotentSkips` | 已应用业务事件数和被幂等检查拦截的次数。任务按事件 ID 写入内存账本，比较 `expectedCents` 与 `appliedCents`。订单的金额合计仅作事件完整性校验 |
| `peakBacklog`、`backlogAtPublishEnd`、`catchUpMs` | 在发送过程中观测的已开始发送但尚未最终确认的事件峰值、发布结束时仍未确认的数量和追平耗时，包括客户端排队 |
| `peakBrokerBacklog`、`brokerBacklog`、`unackedMessages` | 约每 250 ms 读取一次 Broker 的精确积压，另检查结束时 Broker 积压与未确认数。采样峰值可能漏掉短峰。若 `brokerSamples` 为 0，则没有采样点 |
| `bytesPerMessage`、`payloadBytesPerMessage` | 进程托管分配总量除以正式条数，以及实际序列化的平均 JSON 大小。前者包括收发、处理、重投和管理接口采样，排除预分配的校验数组 |
| `cpuMs`、`cpuCores` | 客户端进程 CPU 时间及 CPU 时间除以墙钟耗时得到的平均占用核心数，含本进程生产和消费开销 |

`passed` 要求发布与消费确认数正确，无丢失、重复成功确认、乱序和计划外重投，应用次数与金额一致，重投数量和幂等跳过次数符合预期，最终 Broker 积压与未确认均归零。业务投影和账本都在内存中，结果不能外推到真实数据库持久化、跨进程幂等或集群故障恢复。
