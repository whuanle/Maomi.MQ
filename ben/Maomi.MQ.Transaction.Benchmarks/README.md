# 订单事务和消息投递压测

在 MySQL 8.2.0、PostgreSQL 17.4 和 RabbitMQ 4.1.0 上跑通订单入库、登记 Outbox、发布、扣库存、Inbox 去重和 ACK。最终版本的 22 轮正式测试共处理 **76,000 笔订单，87,400 次投递**，其中 3,800 次主动回滚，7,600 次在提交后重新入队。每笔订单恰好生效一次，64 个 SKU 的库存逐项正确，Inbox 和 Outbox 全部完成、锁标识已清空，队列无残留。

[每轮原始数据](results.csv) 包含 15 轮成功基线和 22 轮最终结果。另见 [锁竞争和故障恢复测试](../../tests/Maomi.MQ.Transaction.IntegrationTests/README.md)。

## 混合发布和消费

每轮 10,000 笔订单、8 路后台投递、24 个消费通道。下表列出两轮的范围，延迟从单笔订单开始到最终 ACK，包含排队和重试。

| 数据库 | 完成订单/秒 | 端到端 P95（毫秒） | 端到端 P99（毫秒） |
| --- | ---: | ---: | ---: |
| MySQL | 685.5–689.7 | 56.45–56.46 | 69.28–69.79 |
| PostgreSQL | 2,399.6–2,801.9 | 21.82–24.82 | 29.54–35.29 |

## SQL Server 并发回归

另外使用 SQL Server 2022 Developer 16.0.4335.5 的 Linux 容器，限制为 4 个 CPU、4 GiB 内存，SQL Server 内存上限为 3072 MiB。压测程序和 RabbitMQ 在同一台共享主机上。采用上述混合发布场景，在两个专用库各跑两轮，每轮 10,000 笔订单。下表列出各轮的范围，见 [SQL Server 逐轮数据](sqlserver-results.csv)。

| READ_COMMITTED_SNAPSHOT | 完成订单/秒 | 端到端 P95（毫秒） | 端到端 P99（毫秒） |
| --- | ---: | ---: | ---: |
| OFF | 853.6–895.3 | 63.08–65.66 | 77.80–112.69 |
| ON | 816.2–875.0 | 65.73–67.09 | 79.35–83.12 |

早期版本在领取后按锁标识回查 Outbox，8 路投递时该查询与下一批领取发生死锁。改用 `UPDATE … OUTPUT` 一次领取并返回记录，提交后再发布。最终四轮共 46,000 次投递，含 2,000 次主动回滚和 4,000 次提交后重新入队。每笔订单只扣一次库存，库存逐项核对正确，队列无残留。压测前后独立容器的 SQL Server 死锁累计计数相同。集成测试另外主动构造死锁，验证原始错误和重试。不同数据库的资源限制和运行时段不同，不宜用这些数据直接比较数据库性能。

从仓库根目录执行。设置 `MQ_TEST_RABBIT`，分别将 `MQ_TEST_SQLSERVER` 指向两种模式的空库，各运行一次。程序不会修改数据库隔离设置。

```powershell
dotnet run -c Release --project ben/Maomi.MQ.Transaction.Benchmarks -- sqlserver 10000 8 2 mixed 24
```

## MySQL 和 PostgreSQL 调整前后对比

每轮 2,000 笔订单，12 个消费通道，取 3 轮吞吐的中位数。基线使用本轮优化前的工作区构建，按并发数启动独立后台服务。最终版在一个服务内配置相同数量的投递循环，每路独立使用数据库连接、作用域和 RabbitMQ 通道。基线没有单独的 Git 版本，当前代码可以复跑最终版。

| 数据库 | 场景 | 投递并发 | 基线（订单/秒） | 最终（订单/秒） |
| --- | --- | ---: | ---: | ---: |
| MySQL | 清积压 | 1 | 131.3 | 559.1 |
| MySQL | 清积压 | 4 | 376.2 | 737.9 |
| PostgreSQL | 清积压 | 1 | 580.8 | 1,437.2 |
| PostgreSQL | 清积压 | 4 | 1,868.8 | 3,551.7 |
| MySQL | 混合 | 4 | 死锁中断 | 670.9 |
| PostgreSQL | 混合 | 4 | 1,967.5 | 2,384.2 |

MySQL 基线在 1,000 笔订单的混合场景中，立即发布与扫描抢锁发生死锁，未产生完整数据，未计入 CSV。调整后先限定候选范围，再按主键锁定并复核状态，MySQL 8 使用 `SKIP LOCKED` 跳过已锁行。最终压测未观察到死锁。业务代码以相反顺序修改多行仍可能产生死锁，集成测试另行验证了失败事务回滚和原消息重试。

**吞吐和延迟需要一起看。** MySQL 四路清积压的三轮结果为 381.6、737.9、867.1 订单/秒。四路清积压时，最终一次消费的 P95 中位数在 MySQL 上从 15.33 升到 37.69 毫秒，在 PostgreSQL 上从 2.98 升到 4.28 毫秒。测试在共享 Linux 主机运行，处理器为 Ryzen 7 8745H，16 个逻辑处理器，约 28 GiB 内存，.NET 10.0.3。客户端和服务端在同一主机，MySQL 使用 `innodb_flush_log_at_trx_commit=1` 和 `sync_binlog=1`。这些短时数据不能推导跨主机、长时间运行或更复杂业务的容量。

## 复跑

准备专用空库和 RabbitMQ vhost。按[集成测试配置](../../tests/Maomi.MQ.Transaction.IntegrationTests/README.md)设置进程环境变量 `MQ_TEST_RABBIT` 和所测数据库的 `MQ_TEST_MYSQL` 或 `MQ_TEST_POSTGRES`。从仓库根目录运行，参数依次为数据库、每轮订单数、投递并发、正式轮数、场景、消费通道数。

```powershell
foreach ($db in 'mysql', 'postgres') {
    dotnet run -c Release --project ben/Maomi.MQ.Transaction.Benchmarks -- $db 2000 1 3 backlog 12
    dotnet run -c Release --project ben/Maomi.MQ.Transaction.Benchmarks -- $db 2000 4 3 backlog 12
    dotnet run -c Release --project ben/Maomi.MQ.Transaction.Benchmarks -- $db 2000 4 3 mixed 12
    dotnet run -c Release --project ben/Maomi.MQ.Transaction.Benchmarks -- $db 10000 8 2 mixed 24
}
```

每次调用的第 0 轮预热至多 200 笔，不计入统计。每轮输出一行 JSON。每轮使用随机前缀的独立表和队列，结束时删除。发生进程强制退出时请检查专用库中的 `load_*` 资源。

## 工作负载和计时

- 12 路生产者在同一数据库事务内插入订单和登记消息。`mixed` 在生产时启动扫描，25% 的订单在提交后还尝试立即发布。`backlog` 在所有订单提交后启动扫描，此时重新开始计算吞吐耗时。
- 每路每次最多领取 32 条，空闲扫描间隔 20 毫秒。持久化消息发往持久队列。消费者使用 RabbitMQ.Client 的 `AsyncEventingBasicConsumer`，每通道预取 8 条，手动 ACK。并发峰值见 `peak`。压测直接使用 `ITransactionBarrierService` 和业务 SQL，框架托管消费和 EF Core 另由集成测试覆盖。
- 消费事务扣减库存并累计订单生效次数。每第 20 笔首次写完两项后抛错并重新入队，每第 10 笔在成功提交后再 Nack 一次。两类故障会重叠。程序按订单检查投递次数和生效次数，按 SKU 核算库存，并检查两张消息表的终态、锁标识及队列余量。校验失败会抛出异常。
- `ops` 按订单数除以耗时计算，等到全部消费 ACK 且 Outbox 全部成功才停止计时。`registerP95` 统计订单开始到事务提交。`handlerP95/P99` 只统计最终 ACK 那次回调。`totalP95/P99` 覆盖订单开始到最终 ACK，清积压时也包含等待全部订单登记的时间。所有延迟单位均为毫秒。

## 配置建议

从每实例 `DispatchConcurrency=1`（默认）到 4 逐级试压，观察队列积压、端到端 P99、数据库锁等待和连接池余量。多个实例的并发会叠加。单批处理耗时应留在 `LockTimeout` 内，慢链路可以先减小领取批量。

MySQL、PostgreSQL 和 SQL Server 默认将最多 8 条已经逐条收到 RabbitMQ 确认的消息合并写回。进程在确认后、写回前退出时，未写回的消息可能整批重放。将 `ConfirmBatchSize` 设为 1 可缩小窗口。投递语义为至少一次，消费者应保留稳定的消息 ID，并在同一事务内完成 Inbox 去重和业务写入。外部支付、HTTP 请求等副作用需要独立的幂等机制。
