# Maomi.MQ.Transaction.Mysql 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

MySQL 数据库 provider。此包注册 Maomi.MQ.Transaction 所需的 SQL provider，并依赖 MySqlConnector；它本身不替应用配置 RabbitMQ 或事务消息核心服务。

## 功能清单

- 注册 Maomi.MQ.Transaction 使用的 MySQL `IDatabaseProviderNamed` 实现。
- 提供事务消息表的 MySQL SQL 操作，供 Outbox、Inbox Barrier、后台重试和清理流程使用。
- 依赖 MySqlConnector，并使用应用提供的 MySQL `DbConnection`。
- 可与 `Maomi.MQ.Transaction` 的 ADO.NET API 或 `Maomi.MQ.Transaction.EFCore` 配合使用。
- 不独立提供 Outbox/Inbox 服务；需同时注册事务核心包和 MySQL provider 扩展。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Transaction
dotnet add package Maomi.MQ.Transaction.Mysql
```

## 注册

```csharp
using Maomi.MQ;
using Maomi.MQ.Transaction.Mysql;
using MySqlConnector;

var connectionString = builder.Configuration.GetConnectionString("Default")!;

builder.Services.AddMaomiMQTransactionMySql();
builder.Services.AddMaomiMQTransaction(options =>
{
    options.ProviderName = TransactionProviderNames.MySql; // "mysql"
    options.Connection = _ => new MySqlConnection(connectionString);
    options.AutoCreateTable = false;
});
```

调用 `AddMaomiMQTransactionMySql()` 注册 SQL provider；`AddMaomiMQTransaction(...)` 注册 Outbox、Inbox Barrier 和后台任务。RabbitMQ 侧还应单独调用 `AddMaomiMQ(...)`。

## 建表与运行

使用 MariaDB 时也通过 `AddMaomiMQTransactionMySql()` 注册，保留 `ProviderName = TransactionProviderNames.MySql`。后台批量领取 Outbox 消息时，MySQL 8 及以上、MariaDB 10.6 及以上的 InnoDB 表使用 `FOR UPDATE SKIP LOCKED`，允许先处理未被锁定的消息。旧版本或版本解析失败时使用 `FOR UPDATE`，扫描可能等待其他事务释放行锁。

默认 `AutoCreateTable` 为 `false`。请先运行仓库 `asserts/transaction-mysql-default-create-table.sql`，或在受控开发环境显式设置 `AutoCreateTable = true`。数据库连接需有创建/读取/更新/清理事务消息表的权限。

业务事务中使用 `ITransactionOutboxService.RegisterAsync(...)` 保存 Outbox 记录，提交数据库事务后调用返回值的 `PublishAsync(...)`。消费端可通过 `ITransactionBarrierService` 实现 Inbox Barrier；示例见 `Maomi.MQ.Transaction` 包的 `USAGE.md`。

本包只提供 MySQL 方言实现，不提供跨数据库与 RabbitMQ 的 XA/全局事务；业务需容忍重复投递并保证幂等。
