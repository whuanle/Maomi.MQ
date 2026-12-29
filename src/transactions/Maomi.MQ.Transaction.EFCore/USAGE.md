# Maomi.MQ.Transaction.EFCore 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

该包通过 EF Core 提供 Outbox + Inbox Barrier 编排服务。它引用事务核心与 MySQL、PostgreSQL、SQL Server provider；仍需应用添加所选 EF Core database provider（如 SqlServer、Npgsql 或 Pomelo MySQL）。

## 功能清单

- 提供 `IEfCoreTransactionService`，统一执行业务写入、Outbox 登记和提交后发送。
- 提供 EF Core Inbox Barrier 消费方法，在 DbContext 的本地事务中运行消费业务逻辑。
- 支持内置的 `MaomiMQTransactionDbContext` 和自定义实现 `ITransactionMessageDbContext` 的业务 DbContext。
- 支持自动注册消息 DbContext、配置 EF Core provider 和事务选项；也可复用已有的 DbContext 注册。
- 通过内置 provider 实现支持 MySQL、PostgreSQL、SQL Server；仍需应用安装相应 EF Core 数据库驱动。
- 提供 DbContext 模型配置扩展，使 Outbox/Inbox 实体可以加入应用自己的 EF model。
- 不提供 EF Core 数据库驱动本身，也不负责创建、迁移或发布业务数据库 schema。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Transaction.EFCore
dotnet add package Microsoft.EntityFrameworkCore.SqlServer
```

按所选数据库安装对应 EF Core provider 和兼容版本。EF Core 扩展自动注册事务 provider 服务。

## 使用默认消息 DbContext

以下示例以 SQL Server 为例：

```csharp
using Maomi.MQ;
using Microsoft.EntityFrameworkCore;

var connectionString = builder.Configuration.GetConnectionString("Default")!;

builder.Services.AddMaomiMQTransactionEFCore(
    (_, options) => options.UseSqlServer(connectionString),
    options => options.AutoSaveChanges = true);
```

默认上下文 `MaomiMQTransactionDbContext` 管理 Outbox/Inbox 表。请确保数据库 schema 已由 EF migration 或应用部署流程创建。按当前项目目标框架使用匹配的 EF Core 主版本。

## 复用业务 DbContext

若自己的 `DbContext` 包含框架所需的 `OutboxMessages` 和 `InboxBarriers` DbSet，并实现 `ITransactionMessageDbContext`，可复用它：

```csharp
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddMaomiMQTransactionEFCore<AppDbContext>(
    options => options.AutoSaveChanges = true);
```

## 发布和消费

通过注入 `IEfCoreTransactionService`，把业务写入、Outbox 登记放在同一 EF Core 事务中，然后提交后发布：

```csharp
var pending = await transactionService.ExecuteAndRegisterAsync(
    dbContext,
    async (db, ct) =>
    {
        db.Set<Order>().Add(order);
        await Task.CompletedTask;
    },
    exchange: "",
    routingKey: "orders.created",
    message: new OrderCreated { OrderId = order.Id },
    cancellationToken: cancellationToken);

await pending.PublishAsync(cancellationToken);
```

已有外层事务时，应等外层 `CommitAsync` 成功后再调用 `pending.PublishAsync`。数据库支持保存点时，服务在进入操作前创建保存点，出错时撤销本次操作的数据库修改。保存点不会复原 EF Core 跟踪的内存对象，异常后应重新加载受影响的实体或换用新的 DbContext。若驱动不支持保存点，发生异常时请回滚整个外层事务。

消费端使用 `ExecuteInBarrierAsync(dbContext, consumerName, messageHeader, handler, cancellationToken)` 包裹本地业务事务。该机制实现最终一致和重复消费防护，不是跨数据库与 RabbitMQ 的全局事务。完整配置见 [事务指南](https://docs.whuanle.cn/zh/maomi_mq/8.transcation.html)。
