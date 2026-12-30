# Maomi.MQ 独立消息框架实施方案

> 本文保留实施前的基线、方案和任务拆解。当前实现和测试结果见[验证记录](../../multi-mq-validation.md)，使用方式见[多 MQ 示例](../../multi-mq.md)。

**Goal:** 保持 RabbitMQ 现有用户的开发体验，让 Kafka、Pulsar 直接发挥各自的协议和客户端优势。三套框架可在同一进程中使用。

**Architecture:** 保留 RabbitMQ 原有 Core，迁出四个通用类型到 Primitives。各主包独立拥有原生 API、生命周期和性能策略。一个可选的 Instrumentation 包订阅三套框架。数据库事务发件箱仅服务 RabbitMQ。

**Tech Stack:** .NET 8–11 工作区、RabbitMQ.Client、Confluent.Kafka 2.16.0、DotPulsar 5.3.4、OpenTelemetry.Api、xUnit、Docker Compose。

---

## 开工时的结论与范围

可以开始。建议优先交付独立的 Instrumentation 并复用已提交的 RabbitMQ 指标修复，随后完成包迁移。Kafka 与 Pulsar 各自提供一条可端到端验收的发布和消费路径，再分别扩展吞吐和恢复能力。每一阶段单独评审、测试和提交。此文是实施计划，不代表运行时代码已经迁移。

[包结构与兼容性实验](../../core-evolution.md)记录迁移依据。初版原型只用来核对可复用代码。以下三项不进入目标 API。

- 跨 MQ 的统一发布器、消费者、逻辑路由和执行管道。
- 将 RabbitMQ ACK 映射成 Kafka Offset 或 Pulsar 确认的统一枚举。
- 为 Kafka 或 Pulsar 增加数据库本地消息表、通用 Outbox 或 Inbox。

### 仓库基线

本次检查时 `main` 为 `82d36d4`，其前一笔 `27cbe2c` 包含 RabbitMQ 性能及生命周期改动。已提交的 `src/Directory.Build.props` 为 2.3.0、net8.0 至 net10.0。当前工作区为 2.4.0 并增加 net11.0，另有事务、测试和未跟踪的原型。本次按当前工作区重跑四个目标框架的回归，TRX 共 660 项，654 通过，0 失败，6 跳过。跳过项为 3 个真实 RabbitMQ 测试各运行两个框架，事务集成项目由过滤器排除。开发前再次记录 HEAD 和工作区变化。包版本另行确定，不覆盖已有 NuGet 版本。

### 已完成的环境核验

| 服务 | 已验证 | 后续边界 |
| --- | --- | --- |
| Kafka 4.1.0 | 现有容器健康，客户端 9092 用 SASL_PLAINTEXT 和 SCRAM-SHA-512 认证成功，看到一个 Broker、91 个主题，测试前缀下为 0。默认 3 分区、复制因子 1 | 仅做了元数据读取。共享实例不重启、不修改 Broker 配置、不动现有 Topic、消费组与 Offset。单 Broker 不覆盖副本切换 |
| RabbitMQ 4.1.0 | 已有容器诊断 ping 成功 | 后续使用专属 vhost 或唯一测试资源名。未进行业务收发或故障注入 |
| Pulsar 4.0.15 | [专用 Compose](../../../tests/infrastructure/pulsar/compose.yaml) 已启动，健康检查通过。DotPulsar 5.3.4 经隧道完成 Shared 单条收发，校验正文、Key 和属性，确认后 backlog 与 unacked 均为 0，临时主题已清理 | 单机功能环境，限制 2 CPU、4 GiB。测试结果不能外推为集群容量或生产 SLA。独立数据卷，未使用旧的 4.0.7 实例 |

管理入口与 Broker 仅监听服务器回环地址。部署路径为登录用户的 `$HOME/maomi-mq-it`。端口为 6650 和 18081，保持 6650 同端口转发，避免客户端拿到广播地址后连接失败。宿主机重启后按需运行 `docker compose up -d`。不使用 `down -v`。在运行以下命令的 PowerShell 中，`MAOMI_MQ_SSH` 指向已授权的测试机账号与地址，连接配置不写入仓库。

```powershell
ssh -F NUL $env:MAOMI_MQ_SSH 'cd "$HOME/maomi-mq-it" && docker compose ps && curl -fsS http://127.0.0.1:18081/admin/v2/brokers/health'
ssh -F NUL -o ExitOnForwardFailure=yes -N -L 127.0.0.1:6650:127.0.0.1:6650 -L 127.0.0.1:18081:127.0.0.1:18081 $env:MAOMI_MQ_SSH
```

第二条命令在独立终端保持运行。客户端连接 `pulsar://127.0.0.1:6650`。Kafka 的 `9092` 会返回内网广播地址，需在能直接到达该地址的可信网络中运行客户端。认证参数从测试环境注入。服务器容器内的现有客户端配置仅用于只读核验，不将其内容复制到代码、日志或本地文档。

## 任务 0 · 固定回归基线

**位置** · `Maomi.MQ.sln`、`Directory.Packages.props`、`src/Directory.Build.props`、`tests/Maomi.MQ.Transports.UnitTests/`。

- [x] 记录提交和未提交文件。保留其他工作，不执行整树还原，不以 `git add .` 混合提交。若用全新工作树，先按路径带入未跟踪的 Kafka、Pulsar 原型及其测试。
- [x] 按以下命令生成独立报告。预期构建返回 0，报告中 failed 为 0。报告同时记录执行框架和跳过数量，项目框架变动时不固定总数。

```powershell
git log -1 --oneline
git status --short
$out = Join-Path $env:TEMP ("maomi-mq-" + [guid]::NewGuid().ToString("N"))
dotnet test Maomi.MQ.sln -c Release --artifacts-path "$out/build" --filter "FullyQualifiedName!~IntegrationTests" --logger trx --results-directory "$out/results"
if ($LASTEXITCODE) { throw "Unit tests failed" }
```

- [ ] 保留两个已编译的旧版插件样例。2.3.0 和 2.4.0 各构建一套，在 net8.0、net9.0、net10.0 上验证直接实现 `IConsumer<T>`、`IMessageSerializer`、`IRetryPolicyFactory` 和 `AddMaomiMQ` 注册。比较升级前后是否需要重新编译。
- [ ] 单独提交基线测试和可复现命令。当前提交已用 Paramore.Fences，旧缓存包使用 Polly，不能承诺旧重试插件直接加载。默认以兼容旧扩展作为 2.x 发布要求。如果保留破坏性返回类型则改为主版本迁移，先明确升级说明。

## 任务 1 · 一个独立的观测包

**接入包** · `src/OpenTelemetry.Instrumentation.MaomiMQ/{OpenTelemetry.Instrumentation.MaomiMQ.csproj,TraceProviderBuilderExtensions.cs,MaomiMQInstrumentation.cs}`、`src/Maomi.MQ.RabbitMQ/Diagnostics/PublisherDiagnostics.cs`。**新增** · `src/Shared/Diagnostics/MqTelemetryNames.cs`、`tests/Maomi.MQ.Instrumentation.UnitTests/`。**回归** · `tests/Maomi.MQ.RabbitMQ.UnitTests/Diagnostics/PublisherDiagnosticsTests.cs`。

- [x] 已提交版本包含仅 Metrics、未采样、延迟启动与异常状态测试。已执行以下命令，net10.0、net11.0 各 7 项通过。保留现有实现，不重复改动发布计数。

```powershell
dotnet test tests/Maomi.MQ.RabbitMQ.UnitTests -c Release --filter "FullyQualifiedName~PublisherDiagnosticsTests"
```

- [ ] 先写包边界测试，用以下函数校验本地构建的 nupkg。当前依赖清单中仍有 Core，预期第一次失败。去掉 Core 后需要同时验证所有目标框架的依赖。

```powershell
function Test-MaomiInstrumentationPackage([string]$PackagePath) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).Path)
    try {
        $spec = $zip.Entries | Where-Object Name -Like '*.nuspec'
        $reader = [IO.StreamReader]::new($spec.Open())
        try { $xml = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $groups = $xml.package.metadata.dependencies.group
        if (!$groups) { throw 'Missing dependency groups' }
        foreach ($group in $groups) {
            if (($group.dependency.id -join ',') -ne 'OpenTelemetry.Api') {
                throw "Unexpected dependencies for $($group.targetFramework)"
            }
        }
    } finally { $zip.Dispose() }
}
$feed = Join-Path $env:TEMP ("maomi-otel-" + [guid]::NewGuid().ToString("N"))
dotnet pack src/OpenTelemetry.Instrumentation.MaomiMQ -c Release -o $feed
if ($LASTEXITCODE) { throw 'Pack failed' }
Test-MaomiInstrumentationPackage (Get-ChildItem "$feed/*.nupkg" | Select-Object -First 1).FullName
```

- [ ] 通过链接编译的内部常量表注册旧来源、`Maomi.MQ.Kafka` 与 `Maomi.MQ.Pulsar`，同时保留原有 `Sources`、`Enrich`、`RecordException`。旧 Core 对外常量名称和值保持不变。删除接入包对 Core 的 ProjectReference。
- [ ] 只装接入包时，检查 nupkg 四个目标组只直接依赖 OpenTelemetry.Api。使用三个合成来源各发送一条 Activity 和一个计数，断言每个来源只能导出一次。未注册的来源为零条。日志用宿主 ILogger，禁用追踪时日志仍可用。单独提交接入包与接入测试。
- [ ] 真实接入时验证 Kafka Headers、Pulsar Properties 和 RabbitMQ Headers 的上下文传播。批量消息记录多个上游链接。消息 ID、Offset、任意用户 Key 不作指标标签。

## 任务 2 · 拆分 Primitives，保持 RabbitMQ 旧入口

**位置** · 新增 `src/Maomi.MQ.Primitives/` 与 `src/Maomi.MQ.Core/TypeForwards.cs`。修改 `src/Maomi.MQ.Core/Maomi.MQ.Core.csproj`、`src/serializers/` 下四个 csproj、`src/Maomi.MQ.Core/Extensions/MaomiCoreExtensions.cs` 和解决方案。

- [ ] 先建旧插件加载和混装测试。直接将同名接口复制到新程序集会触发 CS0433，必须让每个类型只有一份定义。
- [ ] 迁移 `IIdProvider.cs`、`Default/DefaultIdProvider.cs`、`IMessageSerializer.cs`、`Default/DefaultJsonMessageSerializer.cs` 到 Primitives，保留命名空间。只加入 Yitter.IdGenerator 等必要依赖，默认节点、六位节点校验和同一 worker 的序列唯一性继续共用。确保 RabbitMQ 对原 internal 辅助成员的访问随迁移一并处理。
- [ ] 旧 Core 引用 Primitives，保留 RabbitMQ 消费者、消息头、枚举、重试工厂和旧注册入口。类型转发文件使用以下内容。

```csharp
using System.Runtime.CompilerServices;
[assembly: TypeForwardedTo(typeof(Maomi.MQ.IIdProvider))]
[assembly: TypeForwardedTo(typeof(Maomi.MQ.Default.DefaultIdProvider))]
[assembly: TypeForwardedTo(typeof(Maomi.MQ.IMessageSerializer))]
[assembly: TypeForwardedTo(typeof(Maomi.MQ.Defaults.DefaultJsonMessageSerializer))]
```

- [ ] 只引用序列化包时检查无 RabbitMQ、Core 和数据库依赖。混装时，未转发的旧 Core 需先升级到兼容版本。分别验证旧程序集加载、旧源码重编、静态消费者、Redis 重试键和原 Outbox 回放。回归通过后成套提交，保留旧 NuGet ID。

## 任务 3 · Kafka 第一条真实链路

**位置** · `src/Maomi.MQ.Kafka/` 下的 `KafkaExtensions.cs`、`KafkaOptions.cs`、`Producer/KafkaPublisher.cs`、`Hosts/KafkaConsumerService.cs`、`Consumer/IKafkaBatchConsumer.cs` 和 `Offsets/PartitionProgress.cs`。测试位于 `tests/Maomi.MQ.Kafka.UnitTests/` 和 `tests/Maomi.MQ.Kafka.IntegrationTests/`。

- [ ] 先用 librdkafka 模拟 Broker 验证两个连接隔离。保留原生 ProducerConfig、ConsumerConfig、键值编解码、Headers、Partition、DeliveryResult。单例生产者按连接和键值类型复用，保留异步交付报告。禁用框架强制 JSON 和逐条同步 Commit。
- [ ] 单线程拥有消费者的 Poll、Pause、Resume、Seek、Commit 和分区分配状态。将处理任务按分区有界排队，同一分区默认串行，跨分区并行。批量接口允许按记录数、字节量与最长等待时间封批。
- [ ] 用分区 0 的 40、41、42 三条记录验证提交边界。先完成 40 和 42 时只能提交 41，41 成功后才允许提交 43。另测实际收到的偏移量为 40、42 时，不能永久等候未投递的 41。分区 1 应能独立前进。撤销后丢弃旧分配的完成通知。
- [ ] 在专用测试身份有写权限后，以 `maomi-mq-it-` 加随机运行标识创建主题和组。3 分区、1 副本、短保留，验证两消费者加入、离开、重新分配、进程重启和重复投递。仅删除本轮明确登记且由测试创建的资源。禁止重启共享 Broker 或重置他人组进度。
- [ ] 独立验证幂等生产与 Kafka 原生事务的提交、回滚及 read_committed 可见性。按 API、消费进度算法、集成测试分别提交。

## 任务 4 · Pulsar 第一条真实链路

**位置** · `src/Maomi.MQ.Pulsar/` 下的 `PulsarExtensions.cs`、`PulsarOptions.cs`、`Producer/PulsarProducer.cs`、`Connection/PulsarConnection.cs` 和 `Hosts/PulsarConsumerService.cs`。测试位于 `tests/Maomi.MQ.Pulsar.UnitTests/` 和 `tests/Maomi.MQ.Pulsar.IntegrationTests/`。复用上文的 Compose 环境。

- [ ] 先跑以下 SDK 对照脚本，作为新集成测试的最小用例。项目引用 DotPulsar 5.3.4，开启隐式 using。每次运行使用唯一主题。用例完成后先释放客户端，核查无积压，再清理本次创建的订阅和主题。

```csharp
using DotPulsar;
using DotPulsar.Extensions;
using System.Text;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var token = timeout.Token;
var run = Guid.NewGuid().ToString("N");
var topic = "persistent://public/default/maomi-mq-it-" + run;
await using var client = PulsarClient.Builder().ServiceUrl(new Uri("pulsar://127.0.0.1:6650")).Build();
await using var consumer = client.NewConsumer(Schema.ByteArray).Topic(topic)
    .SubscriptionName("smoke").SubscriptionType(SubscriptionType.Shared)
    .InitialPosition(SubscriptionInitialPosition.Earliest).Create();
await using var producer = client.NewProducer(Schema.ByteArray).Topic(topic).Create();
var meta = new MessageMetadata { Key = "order-42", ["run"] = run };
var id = await producer.Send(meta, Encoding.UTF8.GetBytes("order-created"), token);
var delivery = await consumer.Receive(token);
if (delivery.Key != "order-42" || delivery.Properties["run"] != run || Encoding.UTF8.GetString(delivery.Value()) != "order-created")
    throw new InvalidDataException();
await consumer.Acknowledge(delivery.MessageId, token);
Console.WriteLine($"OK {topic} {id} shared/receive/key/property/ack");
```

- [ ] 支持原生 Schema、消息 ID、Key、Properties 与订阅配置。对照测试验证应用能取得原生结果。管理生产者生命周期时区分连接、主题、Schema 和生产者选项，限制动态主题造成的无界缓存。
- [ ] 测 Shared 订阅下 A、B 两条消息，确认 B，仅重投 A。Exclusive 测第二消费者冲突，Failover 测主消费者退出后的接管，KeyShared 测相同 Key 的处理顺序。Shared 和 KeyShared 禁止累计确认。Reader 验证从指定 MessageId 读取且不推进业务订阅进度。
- [ ] 在专用实例上验证延迟投递、短暂断线恢复和取消时不误确认。具体能力按 DotPulsar 5.3.4 的实测支持范围发布。分别提交 API、各订阅语义和 Reader 测试。

## 任务 5 · 移除原型并验收

- [ ] 两套专用入口有等效测试后，撤下 `src/Maomi.MQ.Core/{IMqPublisher,TopicDispatcher,TopicOptions,TopicMessage}.cs`、`src/Maomi.MQ.RabbitMQ/Publisher/RabbitMqPublisher.cs`、对应 DI 注册和额外的友元访问。保留 RabbitMQ 的 `IMessagePublisher` 及已有消息属性。`tests/Maomi.MQ.Transports.UnitTests/` 只保留三框架共存和依赖隔离测试。
- [ ] 在独立 NuGet 源中还原单独安装三种 MQ、三者混装、旧版升级、仅装 Instrumentation 六组样例。验证 Kafka 和 Pulsar 无旧 Core、RabbitMQ.Client、Transaction 传递依赖。重复执行任务 0 并保存结果。
- [ ] 共享 Kafka 只做低流量功能测试。压测与故障注入使用隔离环境。按同一 SDK、消息大小、确认策略、并发、压缩和批量分别对比原生客户端。每组预热 30 秒、采集 120 秒、重复 3 次，记录吞吐、P50/P95/P99、CPU、分配、错误率、重复数和缺失数，分开报告开启与关闭诊断的结果。SSH 隧道结果不用于发布性能结论。
- [ ] 更新三个包的 USAGE、仓库 README 和独立 Worker 示例。核对迁移说明中的版本、兼容性及实际支持能力。先提交可复现的本地验收报告，发布 NuGet 另行安排。

## 交付边界

每一阶段的交付包括实现、测试、示例及验证记录。第一阶段优先保证仅开启 Metrics 和延迟开启追踪均能计数。历史重试插件兼容是发布前独立决策，不阻挡 Instrumentation 或两个新框架的开发。独立开发与 CI 的凭据从环境注入，测试失败时仅输出本轮资源名和错误类别。

环境规格参考 [Apache Pulsar 4.0.x 单机 Docker 部署](https://pulsar.apache.org/docs/4.0.x/getting-started-docker/) 与 [Apache Pulsar 下载页](https://pulsar.apache.org/download/)。
