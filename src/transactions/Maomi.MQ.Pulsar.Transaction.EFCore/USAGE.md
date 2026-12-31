# Maomi.MQ.Pulsar.Transaction.EFCore

把 Pulsar 发件箱、收件箱和业务实体写入同一个 EF Core 本地事务。安装本包并添加项目使用的关系型数据库提供程序。下面以 PostgreSQL 和 `Npgsql.EntityFrameworkCore.PostgreSQL` 为例。

## 注册业务上下文与消息路由

在 Generic Host 中注册 EF Core 工厂和 Pulsar 事务服务。应用负责迁移业务表，消息表由 `AddMaomiPulsarTransactions` 管理。EF Core 和事务服务应使用相同的数据库提供程序、服务器和数据库。

```csharp
using DotPulsar;
using Maomi.MQ;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

static class OrderRegistration
{
    public static void Register(IServiceCollection services, string connectionString, Uri pulsarUrl)
    {
        const string topic = "persistent://public/default/orders";
        services.AddDbContextFactory<OrdersContext>(o => o.UseNpgsql(connectionString));
        services.AddMaomiPulsar("shop", options =>
        {
            options.Client.ServiceUrl(pulsarUrl);
            options.Producer("orders", topic, Schema.String);
            options.Subscribe<string, BillingHandler>(topic, "billing", Schema.String);
        });
        services.AddMaomiPulsarTransactions(
            PulsarDatabase.PostgreSql,
            () => new NpgsqlConnection(connectionString),
            options => options.Route<string>("orders.created.v1", "shop", "orders"));
    }
}

sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Receipt> Receipts => Set<Receipt>();
}

sealed record Order(Guid Id);
sealed record Receipt(Guid Id, Guid OrderId);
```

## 下单时登记待发事件

`EnqueueAsync` 使用 `db.Database.CurrentTransaction` 的底层事务，把消息按路由的 Schema 编码后写入发件箱。该调用不会提交事务或等待 Broker 回执。提交后，后台调度器负责投递。

```csharp
sealed class CreateOrder(IDbContextFactory<OrdersContext> factory, IPulsarOutbox outbox)
{
    public async Task<Guid> ExecuteAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Orders.Add(new Order(orderId));
        await db.SaveChangesAsync(ct);
        var eventId = await outbox.EnqueueAsync(
            db, "orders.created.v1", orderId.ToString("N"),
            new PulsarOutboxMetadata { Key = orderId.ToString("N") }, ct);
        await tx.CommitAsync(ct);
        return eventId;
    }
}
```

未显式开启事务、事务已经结束，或连接与配置不一致时，操作会失败。仅调用 `SaveChangesAsync` 产生的内部事务无法覆盖后续的发件箱写入。使用显式事务的调用方负责提交和回滚。回滚数据库不会还原内存中的实体状态，失败后请释放上下文，重新创建上下文进行重试。

## 消费时去重

`ConsumeOnceAsync` 为每次投递创建独立上下文和本地事务，先写入去重标记，再执行业务回调、保存变更并提交。首次成功处理返回 `true`，重复事件跳过回调并返回 `false`。两种结果均可正常返回给启用自动确认的订阅。

```csharp
sealed class BillingHandler(IPulsarInbox inbox, IDbContextFactory<OrdersContext> factory)
    : IPulsarConsumer<string>
{
    public async Task ConsumeAsync(PulsarConsumeContext<string> context)
    {
        var eventId = context.Message.GetPulsarEventId();
        await inbox.ConsumeOnceAsync(
            factory, context.GetPulsarInboxScope("shop/orders"), eventId,
            (db, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                db.Receipts.Add(new Receipt(eventId, Guid.Parse(context.Message.Value())));
                return Task.CompletedTask;
            },
            context.CancellationToken);
    }
}
```

- `scope` 应稳定标识来源集群、主题和订阅。重试时沿用原始业务事件 ID，不能使用每次投递的 Pulsar MessageId。缺少事件 ID 或格式错误时，`GetPulsarEventId()` 会抛出异常。
- 使用回调收到的上下文完成全部数据库写入。若需要继续发布事件，在回调内调用 `outbox.EnqueueAsync(db, ...)`。由扩展负责保存、提交和释放，避免在回调中更换事务、手动提交、提前确认消息或保留上下文引用。
- 工厂必须为每次调用创建独立的空上下文。扩展拒绝已有事务或已跟踪实体的上下文。处理失败或提交前取消时，扩展会尝试回滚并释放上下文。让异常传回消费宿主，手动确认模式也应等待方法正常返回后再确认。
- 若业务已有显式事务，可改用 `await inbox.TryEnterAsync(db, scope, eventId, ct)`。仅在返回 `true` 时执行业务逻辑，调用方负责在同一事务内保存并提交。数据库去重无法替代外部 HTTP 调用的幂等控制。
- 若提供程序启用了自动重试执行策略，应将完整事务作为一个重试单元，每次尝试使用新上下文和相同的事件 ID。提交结果不明时依赖稳定的去重标识核验结果。

## 集成验证

`tests/Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests` 使用 .NET 10。设置环境变量 `MAOMI_PULSAR_TX_POSTGRES` 后可运行 PostgreSQL 测试，使用每个连接独占的临时表验证事务，关闭连接时自动清理。

同时提供 `MAOMI_PULSAR_URL` 和 `MAOMI_PULSAR_ADMIN_URL` 可运行真实收发测试。用例在独立的 PostgreSQL schema 中建表，提交后释放写入端，在新服务容器中恢复发布，并验证处理失败时业务数据和下游事件一起回滚。请使用可创建、删除临时 schema 和主题的专用测试环境。

```powershell
dotnet test tests/Maomi.MQ.Pulsar.Transaction.EFCore.IntegrationTests -c Release
```
