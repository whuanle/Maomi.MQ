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

若进程在提交后、发送前退出，Outbox 记录仍可由后台 publisher 扫描重试。消息可能重复送达，消费业务仍应保持幂等。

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

## 数据库 provider

- MySQL：安装 `Maomi.MQ.Transaction.Mysql`，注册 `AddMaomiMQTransactionMySql()`，provider 名为 `mysql`。
- PostgreSQL：安装 `Maomi.MQ.Transaction.Postgres`，注册 `AddMaomiMQTransactionPostgres()`，provider 名为 `postgres`。
- SQL Server：安装 `Maomi.MQ.Transaction.SqlServer`，注册 `AddMaomiMQTransactionSqlServer()`，provider 名为 `sqlserver`。

完整配置、EF Core 集成及清理策略见 [本地事务消息指南](https://docs.whuanle.cn/zh/maomi_mq/8.transcation.html) 和相关 provider 包中的 `USAGE.md`。
