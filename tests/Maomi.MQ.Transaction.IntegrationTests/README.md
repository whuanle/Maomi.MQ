# 本地事务集成测试

每个用例创建独立的 `tx_<随机值>_stock`、`_outbox`、`_inbox` 表和临时队列，结束后清理。请使用专用空数据库和 RabbitMQ vhost。测试会主动构造不可路由消息、损坏的消息内容、过期锁和业务异常。不会停止数据库或消息服务。

## 运行

通过终端或 CI 的密钥管理功能为当前进程设置以下环境变量，不要把密码写入项目。

| 变量 | 内容 |
| --- | --- |
| `MQ_TEST_RABBIT` | 含专用 vhost 的 AMQP URI。用户需要在该 vhost 内声明、绑定、消费和删除测试队列的权限。 |
| `MQ_TEST_SQLSERVER` | Microsoft.Data.SqlClient 连接字符串。使用专用空库，允许在默认 schema 建表、建索引、读写和删表。保持 `Enlist=True`、`MultipleActiveResultSets=False`。 |
| `MQ_TEST_MYSQL` | MySqlConnector 连接字符串。账户需要建表、删表和读写权限，保持自动登记环境事务的默认设置。 |
| `MQ_TEST_POSTGRES` | Npgsql 连接字符串。账户需要在当前 schema 建表、建索引和读写权限。 |
| `MQ_TEST_BATCH` | 可选。双实例测试的订单数，默认 64，范围 8 到 1000。 |

从仓库根目录执行。SQL Server 使用 .NET 8 和 EF Core 8，MySQL 使用 .NET 9 和 Pomelo 9，PostgreSQL 使用 .NET 10 和 Npgsql EF Core。使用 11.0.100 或更高版本的 SDK 时会额外运行 .NET 11 的 PostgreSQL 测试。单独运行一套时加 `-f net8.0`、`-f net9.0`、`-f net10.0` 或 `-f net11.0`。

```powershell
$env:MQ_TEST_BATCH = '512'
dotnet test tests/Maomi.MQ.Transaction.IntegrationTests -c Release --logger "trx;LogFilePrefix=live"
```

未提供对应数据库或 RabbitMQ 配置时，xUnit 会报告跳过。验收时应检查各目标框架的 TRX 中的失败数和跳过数都为 0。

## 验收场景

- **提交和回滚**。同一个事务扣库存和登记 Outbox。独立连接在提交前读不到修改，回滚后没有可投递的消息。验证 ADO.NET、环境事务及 EF Core 实体跟踪。
- **真实投递**。使用 RabbitMQ 的确认和退回机制，主动 Nack 并重新入队。另起真实 Host，第一次扣库存后抛错，框架重试成功，再发相同 ID 和下一笔订单，验证库存、Inbox 和队列。
- **并发与恢复**。12 路竞争同一条新消息和失败消息。两个同名节点扫描同一批订单，含一个过期锁和一个有效锁。批量为 512 时应收到 511 个不同 ID，有效锁所在行保持处理中。
- **故障与清理**。初始连接指向本机不可用端口，随后在原进程恢复真实地址。验证无目标队列、损坏的 JSON 和 Base64、重试上限、按条数和时间清理。非成功记录必须保留。
- **事务边界**。消费中登记下一条消息后取消，验证库存、Inbox 和新 Outbox 一起回滚。EF Core 外层事务捕获异常后提交，验证只保留保存点之前的业务修改。

这些用例验证指定故障和并发条件下的结果。后台扫描按至少一次投递设计，确认后进程崩溃仍可能造成重复投递。


## SQL Server 两种读已提交模式

分别用默认锁定读和开启 `READ_COMMITTED_SNAPSHOT` 的两个专用测试库运行下列命令。每次将 `MQ_TEST_SQLSERVER` 指向对应库。用例只读取数据库隔离配置。

```powershell
$env:MQ_TEST_BATCH = '1000'
dotnet test tests/Maomi.MQ.Transaction.IntegrationTests -c Release -f net8.0 --logger "trx;LogFilePrefix=sqlserver"
```

锁定读下，另一连接在提交前应收到锁等待超时 1222。行版本控制下应读到提交前的旧值。SQL Server 专项用例还验证领取回滚后再次领取、`XACT_ABORT ON` 下重复消息不影响调用方提交，以及 EF Core 外层事务成为死锁牺牲者时能拿到原始错误 1205。

## 锁竞争回归

`ConcurrencyTests.cs` 验证 32 个重复消费请求与一个慢事务竞争、扫描跳过被另一连接锁定的首行、立即发送与多路扫描竞争、过期批次迟到确认、整批重放、四实例清理和并发建表。死锁用例刻意让两个事务反向更新两行，确认失败方收到原始 SQLSTATE 或 SQL Server 错误 1205，之后用相同消息 ID 重试。测试库需启用死锁检测，MySQL 跳锁测试使用 8.0 及以上。

独立性能测试见 [订单压测程序](../../ben/Maomi.MQ.Transaction.Benchmarks/README.md)。
