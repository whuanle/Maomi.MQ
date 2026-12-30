# Maomi.MQ 业务负载测试

[本次实测与参数建议](results/README.md) · [逐轮结果](results/runs.ndjson) · [分组统计](results/summary.csv) · [完整命令参数](matrix.txt)

另有[运行时自动调节对照](adaptive/README.md)，分别检查 Kafka 批上限和 Pulsar Shared 并发度在下游变慢、恢复时的表现。

[积压与资源反馈实测](feedback/README.md)比较启用和关闭 `UseResourceFeedback` 的效果，附 CPU 竞争、处理时间目标偏低等场景的窗口明细。

客户端通过 Maomi.MQ.Kafka 或 Maomi.MQ.Pulsar 真实收发消息。每个进程只跑一个场景，同时承担生产、消费、核对和统计。数据可按种子复现。固定大小二进制消息的开销对照见[收发基准](../Maomi.MQ.Streaming.Benchmarks/README.md)。

| 场景 | 生成的数据 | 检查内容 |
| --- | --- | --- |
| logs | 混合访问日志、异常栈、SQL、多语言上下文，少量约 128–512 KiB 大消息 | 消息键、日志正文、分区内顺序、消费组位点 |
| longlogs | 16–850 KiB 请求快照和错误诊断，实际大小随完整行略有浮动 | 字节切批、超大单条、不同长度消息的 P99 |
| cdc | MySQL 订单表变更，64 个主键交错更新，24 个热点键，包含真实空值 tombstone | 主键前驱、变更前后行、快照、创建、更新、删除与空值 |
| orders | 每个订单五次状态变更 | KeyShared 同键版本连续、同键处理无重叠 |
| hotorders | 一半事件集中于 16 个订单 | 保持发送窗口不变，观察热点下的顺序和延迟 |
| jobs | 发票入账，1% 慢任务、0.5% 在入账后确认前主动请求重投 | Shared 手动确认、按事件去重、金额核对、最终积压 |

详细分布和校验见 [Kafka 数据生成](KafkaData.md) 和 [Pulsar 业务模型](Pulsar.md)。CDC 数据由客户端合成，无需数据库和 Debezium。Pulsar 的账本只保存在进程内。

## 一键复跑

在仓库根目录执行。需要 Linux x64、Bash、Docker Compose、Python 3.9+ 和能构建仓库全部目标框架的 .NET SDK。若预先发布了客户端，可通过 `MAOMI_WORKLOAD_CLIENT` 指向发布目录，测试机只需要 Docker、Bash 和 Python。预留约 10 GiB 内存和足够的磁盘空间。所有场景串行执行，建议保持主机空闲。

```bash
w=ben/Maomi.MQ.Workloads
# 先用两个小样本验证部署、收发、校验和清理流程
printf '%s\n' 'cdc-0 cdc --count 10240 --seed 12345' 'jobs-0 jobs --count 5000 --seed 12345' > smoke.txt
bash "$w/run.sh" smoke-output smoke.txt

# 全量运行，输出目录必须尚不存在
bash "$w/run.sh" workload-output

# 无需连接 Broker，重新核对仓库内的归档并生成 summary.csv
python3 "$w/report.py" "$w/results/runs.ndjson" "$w/matrix.txt"
```

脚本为每次测试创建独立 Compose 项目，使用内部网络，不映射宿主机端口。Kafka 三节点定义来自 [kafka.yaml](../../tests/infrastructure/cluster/kafka.yaml)，Pulsar 和客户端限制见 [workloads.yaml](workloads.yaml)。退出时仅清理本次项目。每条命令的标准输出为一个 JSON 文件，标准错误进入同名日志。任一运行失败会停止并保留已有结果。修复后可选取矩阵中缺失的行另存为新文件，在新目录复跑。

## 单独跑一个场景

```powershell
$w = "ben/Maomi.MQ.Workloads"
dotnet build $w -c Release
dotnet run --project $w -c Release --no-build -- selftest
$env:MAOMI_KAFKA_BOOTSTRAP_SERVERS = "127.0.0.1:9092"
dotnet run --project $w -c Release --no-build -- longlogs --count 20000 --seed 12345 --batch-kib 2048
dotnet run --project $w -c Release --no-build -- cdc --count 409600 --seed 12345 --sink-ms 30 --batch 512 --batch-kib 1024
$env:MAOMI_PULSAR_URL = "pulsar://127.0.0.1:6650"
$env:MAOMI_PULSAR_ADMIN_URL = "http://127.0.0.1:18081"
dotnet run --project $w -c Release --no-build -- hotorders --count 50000 --seed 12345 --concurrency 8
```

仅连接隔离的无认证实例。Kafka 默认要求三个 Broker，单机调试另加 `--replicas 1`，结果需单独比较。客户端需要创建、读写和删除临时主题及管理消费组或订阅的权限。Kafka 以 `maomi-load-<GUID>` 命名主题，消费组名追加 `-reader`。正常及异常退出会尝试清理。被强制结束后请按日志中的唯一名称核对资源。

## 指标口径

- Kafka 每轮先预热 4,096 条，长日志预热 512 条。按 Murmur2 分区，默认 6 分区、3 副本、最小同步副本数 2，幂等生产、全部同步副本确认、LZ4、linger 5 ms。每窗口最多 1,024 条，累计 Value 达 8 MiB 就停止加入，最后一条可能跨过阈值。等全部投递报告返回才生成下一窗口。
- 消费端默认按分区串行、跨分区最多 8 个处理器，预取 4 批，256 条、512 KiB、40 ms 任一条件触发切批。超过上限的单条独立处理。每 200 ms 尝试提交。原生队列上限设置为 64 MiB。`--sink-ms` 对每批增加一次异步等待，模拟固定下游延迟。
- `seconds` 从生成第一条正式消息前到全部生产确认且消费校验完成，Kafka 完成检查有约 5 ms 的轮询粒度。`sendSeconds` 包含生成与等待投递确认，`generationMs` 包含建消息、校验摘要和分类。消费可与发送重叠。`catchUpMs` 是发送结束后等待消费追平的时间。
- Kafka 延迟从该条记录生成后、放入发送窗口时开始，到消费端核对该条结束。包含等窗口凑齐、发送、排队和批处理，不包含最终提交。`committedSeconds` 单独计到外部消费者查询的各分区已提交位点与生产投递报告的下一位点全部相等，含约 50 ms 的检查间隔。两端都含预热位点。
- Kafka `peakBacklog` 为每个窗口结束时已确认数减已处理数的采样峰值。它不能代替 Broker 上的消费组 lag。`producerWireBytes` 来自生产者原生统计增量，含协议流量，不含副本同步。日志行池会重复，真实业务的压缩率可能有较大差异。
- Pulsar 从生成事件前计到消费确认调用完成，另查 Broker 积压和未确认消息。其单条延迟与 Kafka 起止点不同。两个系统分别分析。CPU、托管分配量均来自收发共用的客户端进程，Kafka 峰值工作集含启动与预热。校验数组占用随消息总数增长。
- 归档按每次运行存储。CSV 取各轮指标的中位数，并给出吞吐及 P99 的最小值与最大值。分位数使用最近秩，分组 P99 是逐轮 P99 的中位数。代码会检查命令参数、计数、最终位点总数或积压、金额等，缺行或校验失败时停止生成报告。
