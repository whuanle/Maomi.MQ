# Maomi.MQ.Transaction 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

此包提供数据库 Outbox + Inbox Barrier 核心流程：业务数据和待发送消息在同一个本地数据库事务中提交，后台可重试发送；消费侧可使用屏障记录消息处理状态以降低重复执行影响。它不是跨数据库与 RabbitMQ 的全局分布式事务。

## 功能清单

- 提供 Outbox API，在业务数据库事务中登记消息，并在事务提交后触发发布。
- 提供 Inbox Barrier API，在消费事务中记录消息处理状态，支持防止重复业务执行。
- 提供后台 Outbox 扫描和失败重试服务，使提交后尚未发出的消息可恢复发送。
- 支持自动建表选项、可配置的 publisher/consumer 表名与重试设置。
- 提供已完成事务消息记录的清理后台服务和保留策略配置。
- 提供事务消费 filter / event middleware 扩展，支持消费者和事件总线事务处理接入。
- 通过独立 provider 包适配 MySQL、PostgreSQL、SQL Server；EF Core 场景可使用 EFCore 扩展包。
- 不提供 RabbitMQ 与数据库之间的全局原子事务；消息可能重复投递，业务仍需幂等。

## 安装

需要基础包、RabbitMQ 包和一个具体数据库 provider 包：

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Transaction
dotnet add package Maomi.MQ.Transaction.Mysql
```

PostgreSQL / SQL Server 请改用对应的 `Maomi.MQ.Transaction.Postgres` / `.SqlServer` 包。

## 配置服务

provider 扩展注册对应 SQL provider；核心扩展配置数据库连接和 provider 名称。以下为 MySQL 示例：

```csharp
using Maomi.MQ;
using Maomi.MQ.Transaction.Mysql;
using MySqlConnector;

builder.Services.AddMaomiMQTransactionMySql();
builder.Services.AddMaomiMQTransaction(options =>
{
    options.ProviderName = "mysql";
    options.Connection = _ => new MySqlConnection(
        builder.Configuration.GetConnectionString("Default"));
    options.AutoCreateTable = false;
});
```

`AutoCreateTable` 默认关闭。生产环境建议使用迁移工具或 DBA 管理表结构；创建表脚本位于仓库 `asserts/` 下对应数据库文件。

## 发布端：在业务事务中登记 Outbox

`RegisterAsync` 接收已打开的 `DbConnection` 和当前 `DbTransaction`。先提交业务事务，再调用返回对象的 `PublishAsync`：

```csharp
await using var connection = new MySqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

await SaveOrderAsync(connection, transaction, order, cancellationToken);

var pendingMessage = await outboxService.RegisterAsync(
    connection,
    transaction,
    exchange: "",
    routingKey: "orders.created",
    message: new OrderCreated { OrderId = order.Id },
    cancellationToken: cancellationToken);

await transaction.CommitAsync(cancellationToken);
await pendingMessage.PublishAsync(cancellationToken);
```

`PublishAsync` 是可选的立即投递。数据库一旦提交，即使立即发送抛错，也不要重新执行下单事务。后台服务会扫描已提交的记录，使用发布确认跟踪 RabbitMQ 的接收结果。无路由等失败会保存错误，按 `next_retry_time` 重试。默认累计失败 5 次后停止自动投递，记录仍保留。可用 `message_id` 查询状态。

如果 RabbitMQ 已确认，而进程在写回数据库之前退出，锁过期后可能再次发送。业务应使用稳定的消费者名称和消息 ID 去重。自定义 `BasicProperties.MessageId` 时请传入正的 64 位整数文本，未指定时自动生成。

## 消费端：Inbox Barrier

可调用 `ITransactionBarrierService.ExecuteInBarrierAsync`，把业务操作放在屏障事务回调中：

```csharp
await barrierService.ExecuteInBarrierAsync(
    consumerName: "orders.created.consumer",
    messageHeader,
    async (connection, transaction, ct) =>
    {
        await UpdateOrderAsync(connection, transaction, message.OrderId, ct);
    },
    cancellationToken);
```

Barrier 的去重键与 consumer name 有关；同一消息由不同 consumer 处理时，使用稳定且有区分度的 consumer 名称。

已完成的消息自动跳过。若已有处理者持有未过期的锁，`ExecuteInBarrierAsync` 抛出异常让上层重试。业务写入和新 Outbox 必须使用回调提供的连接及事务。回调失败时，支持保存点的数据库可以撤销该回调的写入并保留失败信息。

## 配置与清理

在 `AddMaomiMQTransaction` 中只覆盖需要调整的选项即可，其他字段保留默认值。

```csharp
options.Publisher = new MQPublisherTransactionOptions
{
    TableName = "orders_outbox",
    MaxFetchCountPerLoop = 50
};
options.Consumer = new MQConsumerTransactionOptions { TableName = "orders_inbox" };
options.Cleanup = new MQTransactionCleanupOptions { Enabled = true, KeepCompletedDays = 14 };
```

以上类型位于 `Maomi.MQ.Transaction.Models`。连接工厂应每次返回新的连接对象。默认每秒扫描一次，每批最多 20 条，锁超时 30 秒。按整批发送耗时设置 `LockTimeout`。清理仅删除成功记录，删除 Inbox 后历史消息重放可能再次执行业务。若同时配置 `MaxCompletedCount` 和天数，任一条件都可能提前清除去重记录。

## 并发投递与锁

以下配置适用于有持续积压、允许并行投递的 MySQL 8 或 PostgreSQL 服务。每条消息仍然要收到 RabbitMQ 的发布确认。

```csharp
options.Publisher = new MQPublisherTransactionOptions
{
    DispatchConcurrency = 4,
    MaxFetchCountPerLoop = 32,
    ConfirmBatchSize = 8,
    ScanDbInterval = TimeSpan.FromMilliseconds(100),
    LockTimeout = TimeSpan.FromSeconds(30)
};
```

- `DispatchConcurrency` 默认为 1。每路独立申请作用域、数据库连接和 RabbitMQ 通道，通道串行发送并复用。两个服务实例各设为 4 时最多有 8 路后台投递，还要给业务请求、立即发送和消费者预留连接。并行投递不保证业务顺序。
- `MaxFetchCountPerLoop` 是每路一次认领的上限。锁只在认领 SQL 事务中持有。提交后通过唯一的 `lock_id` 标记所有权，超时后其他节点可接管。超过整批锁期限就不再从旧批次启动新的发送。已在途的消息仍可能重复送达。
- `ConfirmBatchSize` 默认为 8，控制 MySQL、PostgreSQL 和 SQL Server 每次成功状态更新包含的已确认消息数。尾批会立即写回。进程在写回前退出时，已确认的消息也可能重投。希望缩小这个窗口时设为 1。立即发送始终逐条更新。
- 消费侧的 `ProcessingTimeout` 用于接管已提交且超时的处理中记录。正在执行的业务事务仍持有数据库行锁，重复请求可能等待。把 HTTP 调用和耗时计算移出持锁区间，批量修改多行时按稳定键排序。死锁导致事务中止后，用原消息 ID 和新的事务重试整个操作。
- 清理器使用数据库会话锁协调同一对表的清理。使用数据库代理时请为清理提供会话绑定的连接，避免在事务间切换物理连接。

## 数据库 provider

- MySQL：安装 `Maomi.MQ.Transaction.Mysql`，注册 `AddMaomiMQTransactionMySql()`，provider 名为 `mysql`。
- PostgreSQL：安装 `Maomi.MQ.Transaction.Postgres`，注册 `AddMaomiMQTransactionPostgres()`，provider 名为 `postgres`。
- SQL Server：安装 `Maomi.MQ.Transaction.SqlServer`，注册 `AddMaomiMQTransactionSqlServer()`，provider 名为 `sqlserver`。

完整配置、EF Core 集成及清理策略见 [本地事务消息指南](https://docs.whuanle.cn/zh/maomi_mq/8.transcation.html) 和相关 provider 包中的 `USAGE.md`。
