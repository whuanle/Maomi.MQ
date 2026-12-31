# Maomi.MQ.Transaction.SqlServer 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

SQL Server 数据库 provider。此包注册 Maomi.MQ.Transaction 所需的 SQL provider，并依赖 Microsoft.Data.SqlClient；它不替应用配置 RabbitMQ 或事务消息核心服务。

## 功能清单

- 注册 Maomi.MQ.Transaction 使用的 SQL Server `IDatabaseProviderNamed` 实现。
- 提供事务消息表的 SQL Server SQL 操作，供 Outbox、Inbox Barrier、后台重试和清理流程使用。
- 依赖 Microsoft.Data.SqlClient，并使用应用提供的 SQL Server `DbConnection`。
- 可与 `Maomi.MQ.Transaction` 的 ADO.NET API 或 `Maomi.MQ.Transaction.EFCore` 配合使用。
- 不独立提供 Outbox/Inbox 服务；需同时注册事务核心包和 SQL Server provider 扩展。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Transaction
dotnet add package Maomi.MQ.Transaction.SqlServer
```

## 注册

```csharp
using Maomi.MQ;
using Maomi.MQ.Transaction.SqlServer;
using Microsoft.Data.SqlClient;

var connectionString = builder.Configuration.GetConnectionString("Default")!;

builder.Services.AddMaomiMQTransactionSqlServer();
builder.Services.AddMaomiMQTransaction(options =>
{
    options.ProviderName = TransactionProviderNames.SqlServer; // "sqlserver"
    options.Connection = _ => new SqlConnection(connectionString);
    options.AutoCreateTable = false;
});
```

调用 `AddMaomiMQTransactionSqlServer()` 注册 SQL provider；`AddMaomiMQTransaction(...)` 注册 Outbox、Inbox Barrier 和后台任务。RabbitMQ 侧还应单独调用 `AddMaomiMQ(...)`。

## 建表与运行

默认 `AutoCreateTable` 为 `false`。请先运行仓库 `asserts/transaction-sqlserver-default-create-table.sql`，或在受控开发环境显式启用自动建表。确认数据库账号有事务消息表所需的访问权限。

业务事务中使用 `ITransactionOutboxService.RegisterAsync(...)` 保存 Outbox 记录，提交数据库事务后调用返回值的 `PublishAsync(...)`。消费端可通过 `ITransactionBarrierService` 实现 Inbox Barrier；示例见 `Maomi.MQ.Transaction` 包的 `USAGE.md`。

本包只提供 SQL Server 方言实现，不提供跨数据库与 RabbitMQ 的 XA/全局事务；业务需容忍重复投递并保证幂等。

## 并发与事务边界

- 后台投递用 `UPDATE … OUTPUT` 在领取时读回消息，提交领取事务后再向 RabbitMQ 发送。默认锁定读和 `READ_COMMITTED_SNAPSHOT ON` 均可使用。请保持 Outbox 表没有启用的 UPDATE 触发器，以支持直接返回结果的 OUTPUT。
- `DispatchConcurrency` 默认 1。每路独立使用连接和通道。`ConfirmBatchSize` 默认 8，只有已收到 RabbitMQ 确认、仍属于当前锁的消息会被写回。崩溃后可能重放，请在同一事务中完成 Inbox 去重和业务写入。
- 自动建表和清理使用 `sp_getapplock`。建表锁随事务结束释放，清理锁在一轮清理结束后由原连接释放。应用账号需要具备调用这些过程的权限。
- 使用 EF Core 外层事务时保持 `MultipleActiveResultSets=False`，以便失败时可回滚到保存点。若出现 SQL Server 错误 1205，请使用原消息 ID 重新执行整个事务。开启 `XACT_ABORT` 时，Inbox 在插入前先锁定目标键范围，避免重复消息导致调用方事务被回滚。
