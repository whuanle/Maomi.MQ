# 多 MQ 验证记录

业务负载实测见 [Kafka 日志、CDC 与 Pulsar 订单、任务](../ben/Maomi.MQ.Workloads/README.md)，包含复跑脚本、原始数据和参数对照。

自动调节实测包括[固定配置对照](../ben/Maomi.MQ.Workloads/adaptive/README.md)和[积压与资源反馈对照](../ben/Maomi.MQ.Workloads/feedback/README.md)。提交前从 Git 暂存区导出独立副本，使用 Release 配置运行下方的常规回归。按目标框架分别计数，共 674 项通过，0 项失败，另有 4 项需连接 RabbitMQ 的测试跳过。其中 Kafka 184 项、Pulsar 136 项、Instrumentation 28 项、共存和类型转发 20 项。示例解决方案构建通过。

开发工作区还包含单独开发的扩展和额外的测试目标框架，同一过滤条件下有 1,006 项通过、8 项跳过。下表记录开发期间较早阶段的实测结果。包使用临时版本号打到本地目录，未发布。

| 范围 | 结果 | 关键检查 |
| --- | --- | --- |
| 解决方案常规回归 | 846 通过，0 失败 | 其中 Kafka 64、Pulsar 96、Instrumentation 28、共存和类型转发 20。常规运行跳过的 8 个 RabbitMQ 用例在第一阶段单独通过 |
| RabbitMQ 实例 | .NET 10、11 各 4 项通过 | 回滚、重新订阅、死信、只启用 Maomi 来源时的 W3C 上下文传播 |
| RabbitMQ 本地消息表 | 87 项通过 | MySQL 8.2 / .NET 9，PostgreSQL 17 / .NET 10、11，各 29 项，包含事务、并发、恢复与 Outbox 重放 |
| Kafka 4.1.0 | .NET 10 四项通过 | 三分区、两个组成员、协作式重平衡与重新接管、重建消费服务、未提交记录重放、原生生产事务与跨主题读写事务、拒绝过期消费组元数据 |
| Pulsar 4.0.15 | .NET 10 十一项通过 | Shared 按 ID 重投与追踪、Exclusive 冲突、Failover 接管、KeyShared 同键顺序、Reader、延时、卸载主题后的连接恢复、并发处理、停机后重投 |
| 独立集群故障测试 | 两种场景通过 | Kafka 三副本主题的 Leader 切换与副本追平，Pulsar 双 Broker 的主题接管与节点重新加入 |
| NuGet 消费项目 | 9 组符合预期 | 三个独立主包、独立接入包、共存、序列化器、旧 RabbitMQ 与新客户端共存、旧 Core 冲突诊断、Core 升级 |
| 二进制兼容性 | 6 组旧插件加载通过 | 在 .NET 8、9、10 分别用 2.3.0 和 2.4.0 编译的消费者、序列化器、ID 生成器和注册代码，加载进新宿主时未重新编译。旧 Polly 重试工厂不在兼容范围内 |
| 示例 | 构建通过 | 示例解决方案和[同进程示例](./multi-mq.md)均已编译。后者用本地 NuGet 包验证 .NET 8–11 |

本地另用 librdkafka 模拟 Broker 做了批量正确性检查。10 万条 128 字节消息、4 分区、每批最多 256 条、每分区串行、最大并发 4、预取 8 批。共收到 392 批，观测到四个分区同时处理，按分区核对顺序、消息唯一性和最终提交位置，未发现丢失或重复。此结果只覆盖这次无故障输入，不能作为生产性能数据或恰好一次投递保证。

## 复现常规回归与包边界

使用 .NET 11 SDK、相应的 .NET 8–11 运行时与 PowerShell 7，从仓库根目录运行。隔离测试版本号避免 NuGet 使用旧构建缓存。

```powershell
dotnet test Maomi.MQ.sln -c Release --filter "FullyQualifiedName!~IntegrationTests"
dotnet build examples/Maomi.MQ.Examples.sln -c Release

$version = "2.4.1-local.$([DateTime]::UtcNow.Ticks)"
$feed = Join-Path ([IO.Path]::GetTempPath()) "maomi-feed-$version"
dotnet pack Maomi.MQ.sln -c Release -o $feed -p:PackageVersion=$version
./tests/Maomi.MQ.Transports.UnitTests/Test-Packages.ps1 -Feed $feed -Version $version
./tests/Maomi.MQ.Instrumentation.UnitTests/Test-InstrumentationPackage.ps1 -PackagePath "$feed/Maomi.MQ.Instrumentation.$version.nupkg"
```

旧版冲突场景应报告 `MAOMIMQ001`，其余十四组应构建通过。KafkaSerialization 和 PulsarSerialization 分别验证按需安装 Protobuf 时不会引入另一套客户端、RabbitMQ 或其他可选编码包。另有四组独立验证 Pulsar 的 Transaction、EF Core、MediatR 和 FastEndpoints 扩展。接入包的每个目标框架只直接引用 `OpenTelemetry.Api`。旧程序集加载与 10 万条模拟数据检查属于额外的一次性验证，上述命令不包含这两项。

## Pulsar 扩展验证

常规测试覆盖 .NET 8 至 11。四个目标框架合计新增事务单元测试 32 项、MediatR 16 项和 FastEndpoints 36 项。单元测试使用模拟客户端，以下集成测试另外验证了从数据库提交、真实 Pulsar 投递到业务处理和确认的完整路径。

下列测试使用 .NET 10 和独立测试库。各数据库项目会主动领取到期消息并清理历史记录，切勿指向已有业务库。设置表中所列的环境变量后执行命令，允许分环境运行，未配置的数据库用例会跳过。

| 环境变量 | 验证内容 | 本次结果 |
| --- | --- | --- |
| `MAOMI_PULSAR_TX_POSTGRES`、`MAOMI_PULSAR_TX_MYSQL`、`MAOMI_PULSAR_TX_SQLSERVER` 分别为测试库连接字符串 | PostgreSQL 17、MySQL 8.2、SQL Server LocalDB 分别验证并发抢占、过期租约、事务竞争、重放与清理。发送重试用例使用模拟生产者检查 64 KiB 二进制消息、键和绝对延迟投递时间 | 每库 5 项通过 |
| `MAOMI_PULSAR_TX_POSTGRES` | EF Core 显式事务、上下文隔离、撤销后重投、保存失败和取消 | 5 项数据库测试及 3 项离线测试通过 |
| `MAOMI_PULSAR_TX_POSTGRES`、`MAOMI_PULSAR_URL`、`MAOMI_PULSAR_ADMIN_URL` | PostgreSQL 与 Pulsar 4.0.15 端到端测试，需创建临时 schema、触发器和临时主题的权限 | 1 项通过 |
| 上述两个 Pulsar 地址和任一对应的数据库连接字符串 | [六个订阅的联测](../tests/Maomi.MQ.Pulsar.Transaction.IntegrationTests/AdapterBrokerTests.cs)，覆盖 MediatR 直接命令、直接通知、带元数据的请求及通知、FastEndpoints 命令和事件 | 三种数据库各 1 项通过 |
| 上述两个 Pulsar 地址和 PostgreSQL 连接字符串 | [EF Core 跨宿主恢复](../tests/Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests/EfBrokerTests.cs)，写入端提交后释放，新的服务容器接管投递。首次处理在写入业务变更和下游事件后抛错，重投后只保留一份有效变更和一条下游事件 | 1 项通过 |

端到端测试使用数据库触发器拒绝首次回执更新。后台重新领取过期记录后，同一业务事件得到两个不同的 Pulsar MessageId。Shared 和 KeyShared 各跳过一次重复投递，其中一个处理器还在业务写入后故意抛错。最终业务计数为 2，两个订阅各提交一次，同时核对了 W3C 追踪和去重指标。

每种数据库的处理器联测由两个调度任务竞争发布 12 条 JSON 订单。六个订阅各在第一条订单上回滚一次，随后通过重投完成业务处理。再用相同业务事件 ID 提交一次重复发布。每库验收条件为 12 份不同的 Broker 回执、72 条已提交的业务记录、6 次重复跳过，每个订阅的 `msgBacklog` 和 `unackedMessages` 均归零。测试使用随机主题和临时业务表，结束后清理。该用例验证指定故障条件下的数据库幂等性，不保证外部副作用只执行一次。

2026-12-30 回归按 TRX 用例名去重，共 39 项通过。其中 11 项直接使用 Pulsar、5 项同时使用 Pulsar 和数据库、20 项以真实数据库验证持久化或事务行为、3 项只验证离线参数及生命周期。基础 Pulsar 套件执行一次，两个事务测试项目共 28 项连续执行三轮，合计 95 次均通过。PostgreSQL 与 MySQL 在 Linux 测试机临时容器中运行，SQL Server 使用 Windows LocalDB，通过 SSH 转发连接同一个 Pulsar 实例。

```powershell
dotnet test tests/Maomi.MQ.Pulsar.IntegrationTests -c Release
dotnet test tests/Maomi.MQ.Pulsar.Transaction.IntegrationTests -c Release
dotnet test tests/Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests -c Release
dotnet run --project examples/11-PulsarTransaction -c Release -f net10.0
```

[订单示例](../examples/11-PulsarTransaction/Program.cs)使用独立的 PostgreSQL 测试库与持久化主题，需设置 `MAOMI_PULSAR_TX_POSTGRES`。可通过 `MAOMI_PULSAR_URL` 和 `MAOMI_PULSAR_TOPIC` 指定连接地址与主题。示例会保留业务表、消息表、主题和订阅。

## 真实服务验证

按测试项目单独设置环境变量。没有提供连接参数时相应的 Broker 测试会跳过，验收需检查实际通过数。请使用测试环境，凭据由当前进程或 CI 注入。

- [RabbitMQ 和数据库](../tests/Maomi.MQ.Transaction.IntegrationTests/README.md)需要 `MQ_TEST_RABBIT` 和对应数据库连接字符串。本次使用一次性容器。
- [Kafka 测试](../src/Maomi.MQ.Kafka/USAGE.md)使用 `MAOMI_KAFKA_BOOTSTRAP_SERVERS`，按需提供 SCRAM 参数。本次通过同一 Docker 网络运行 .NET 10 测试，用独立临时主题和消费组做低流量验证。
- [Pulsar 测试](../src/Maomi.MQ.Pulsar/USAGE.md)要求 `MAOMI_PULSAR_URL` 和 `MAOMI_PULSAR_ADMIN_URL`。可先启动[独立单机实例](../tests/infrastructure/pulsar/compose.yaml)。远程运行时将 6650 和 18081 同端口转发到本机，保持广播地址可达。

```powershell
dotnet test tests/Maomi.MQ.RabbitMQ.UnitTests -c Release --filter "Category=RabbitMQIntegration"
dotnet test tests/Maomi.MQ.Transaction.IntegrationTests -c Release -f net10.0
dotnet test tests/Maomi.MQ.Kafka.IntegrationTests -c Release -f net10.0

docker compose -f tests/infrastructure/pulsar/compose.yaml up -d --wait
$env:MAOMI_PULSAR_URL = "pulsar://127.0.0.1:6650"
$env:MAOMI_PULSAR_ADMIN_URL = "http://127.0.0.1:18081"
dotnet test tests/Maomi.MQ.Pulsar.IntegrationTests -c Release
```

## 强制终止 Broker

使用[隔离集群脚本](../tests/infrastructure/cluster/README.md)复现。Kafka 原客户端在两次不同的独立部署中都完成了 768 条消息的读写。离线期间一批 256 条记录从发起到验证消费组提交分别用时 10.69 秒和 15.68 秒。Leader 分别从 3 切换到 1、从 1 切换到 2。每次原节点重启后同步副本数都回到三。Pulsar 强制停止 p1 后，p2 接管了主题。离线期间一批 128 条记录用时 15.14 秒，三批共 384 条 MessageId 全部匹配。这些批次未观察到重复投递。

以上数据包括客户端重试和完整批次的处理开销。Kafka 跨主题事务用例使用经典组协议和 Range 分配，协作式重平衡另有独立测试。Pulsar 故障测试保留了客户端发现入口。SQL Server 事务回归、多物理机容灾、存储节点失效和生产规模的持续压测未覆盖。

[流式基准结果与各轮数据](../ben/Maomi.MQ.Streaming.Benchmarks/README.md#实测结果)
