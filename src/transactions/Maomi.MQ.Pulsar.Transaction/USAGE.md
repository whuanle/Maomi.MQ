# Maomi.MQ.Pulsar.Transaction

为订单、账务等业务提供数据库 Outbox 和 Inbox。应用引用本包和对应的 ADO.NET 驱动即可。使用 EF Core 时安装 `Maomi.MQ.Pulsar.Transaction.EFCore`。这两个扩展均不依赖 RabbitMQ、Kafka 或现有的 RabbitMQ 本地消息表包。

## 选择数据库

| 数据库 | 方言 | 连接工厂示例 |
| --- | --- | --- |
| PostgreSQL | `PulsarDatabase.PostgreSql` | `() => new NpgsqlConnection(cs)` |
| MySQL 8，InnoDB | `PulsarDatabase.MySql` | `() => new MySqlConnection(cs)` |
| SQL Server | `PulsarDatabase.SqlServer` | `() => new SqlConnection(cs)` |

每次调用工厂应返回新的未打开连接。业务事务、调度器和清理任务必须访问同一个数据库、同一组表。连接校验会检查提供程序类型、DataSource 和 Database，无法识别自定义搜索路径和不同用户默认架构造成的差异。每个服务容器注册一个事务数据库，可配置多个 Pulsar 连接。共用一组表的发布进程必须注册相同的全部路由。

## 注册生产者与订阅

下例使用 PostgreSQL。使用 Generic Host，启动时自动建表。首次部署也可在启动消费端前主动调用 `IPulsarOutboxDispatcher.EnsureCreatedAsync()`，后续设置 `AutoCreateTables = false` 并收回 DDL 权限。

```csharp
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

static class ShopMessaging
{
    public static void Register(IServiceCollection services, string cs, Uri broker)
    {
        services.AddMaomiPulsarTransactions(PulsarDatabase.PostgreSql, () => new NpgsqlConnection(cs), o =>
        {
            o.Route<string>("order.created.v1", "shop", "orders");
            o.MaxAttempts = 10;
        });
        services.AddMaomiPulsar("shop", o =>
        {
            const string topic = "persistent://public/default/orders";
            o.Client.ServiceUrl(broker);
            o.Producer("orders", topic, Schema.String);
            o.Subscribe<string, OrderHandler>(topic, "fulfillment", Schema.String,
                maxConcurrency: 4, configure: c => c.SubscriptionType = SubscriptionType.KeyShared);
        });
    }
}
```

## 在业务事务中登记事件

以下方法假设已创建 `orders(id uuid PRIMARY KEY, processed int NOT NULL DEFAULT 0)`。调用方拥有连接和事务。业务写入和出站消息要么一起提交，要么一起回滚。`EnqueueAsync` 返回的 GUID 是事件标识，收到该标识不代表 Broker 已接收消息。

```csharp
sealed class OrderWriter(IPulsarOutbox outbox)
{
    public async Task<Guid> CreateAsync(NpgsqlConnection db, Guid orderId, CancellationToken ct)
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("INSERT INTO orders(id) VALUES (@id)", db, tx);
        cmd.Parameters.AddWithValue("id", orderId);
        await cmd.ExecuteNonQueryAsync(ct);
        var key = orderId.ToString("N");
        var id = await outbox.EnqueueAsync(tx, "order.created.v1", key,
            new PulsarOutboxMetadata { Key = key, EventTime = DateTimeOffset.UtcNow }, ct);
        await tx.CommitAsync(ct);
        return id;
    }
}
```

生产者注册的 Schema 负责编码。后台从已保存的字节解码，再通过原命名生产者发送。自定义 Schema 需要支持在没有 Broker 版本号的情况下本地解码，并能往返同一个业务值。路由同时保存连接名、生产者别名、主题和 Schema 信息。更改这些值会阻止旧记录误投。升级时请注册新版本路由，旧记录处理完再移除旧路由。连接名指向的实际集群由应用配置保证。

可保存文本键或二进制键、排序键、业务时间、绝对投递时间和自定义消息属性。延时消息使用 `DeliverAt` 和支持延迟投递的 Shared 或 KeyShared 订阅。选用持久化主题，在开始发送前创建需要保留消息的订阅或设置适当的保留策略。多发布任务、发送失败后退避和重投可能改变顺序，KeyShared 不能恢复入库顺序。对顺序敏感的订单请携带业务版本并在数据库校验。

## 消费端去重

```csharp
sealed class OrderHandler(IPulsarInbox inbox) : IPulsarConsumer<string>
{
    public async Task ConsumeAsync(PulsarConsumeContext<string> delivery)
    {
        await inbox.ConsumeOnceAsync(delivery, "shop/orders", async (tx, ct) =>
        {
            await using var cmd = tx.Connection!.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE orders SET processed = processed + 1 WHERE id = @id";
            cmd.Parameters.Add(new NpgsqlParameter("id", Guid.Parse(delivery.Message.Value())));
            if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Unknown order");
        });
    }
}
```

- 先登记去重记录，再执行回调，最后提交事务。处理失败时让异常返回宿主，事务随释放回滚。使用自动确认时，首次提交和重复跳过都正常返回。手动确认时只在方法成功返回后 ACK。
- 来源标识应唯一标识集群和主题。框架自动加入订阅名，各个独立订阅可以分别处理同一事件。若已有业务事务，使用 `inbox.TryEnterAsync(tx, delivery.GetPulsarInboxScope("shop/orders"), delivery.Message.GetPulsarEventId(), ct)`，仅在返回 true 时执行业务写入。
- 从外部接入的消息需提供非空 GUID 属性 `maomi.event.id`。不要用可能随重发而变化的 Pulsar MessageId。对 HTTP、邮件、支付接口等外部副作用还需独立的幂等措施。
- 同一业务事务内可继续调用 `IPulsarOutbox.EnqueueAsync` 登记下游事件。数据库提交和 Pulsar 回执分属不同系统，整体按至少一次投递设计。

## 发布、恢复与清理

调度器先用短事务领取一条到期记录，释放数据库连接后等待 Broker 回执，最后用当前租约更新结果。未提交的业务记录不会被领取。若回执已到而更新失败，租约过期后可能再次发布同一事件。后台默认一个任务，空闲轮询间隔 1 秒，单次发送超时 15 秒，租约 1 分钟。多实例运行应同步时钟，并留出足够时间保存回执。

| 表或字段 | 含义 |
| --- | --- |
| `maomi_pulsar_outbox.status` | 0 待发送或重试，1 正在发送，2 已保存回执，3 已耗尽重试次数 |
| `attempts`、`last_error` | 已登记的失败次数和最近一次异常类型 |
| `retry_at`、`lease_until`、`completed_at` | 毫秒级 Unix 时间 |
| `maomi_pulsar_inbox` | 消费范围和事件 ID 组成唯一键，记录随业务事务一起提交 |

默认最多尝试 10 次，退避从 2 秒开始翻倍，最长 5 分钟。进程中断导致的租约回收不消耗失败次数。查询 `status = 3` 的记录定位异常，修复原因后调用 `await dispatcher.ReplayAsync(eventId, ct)`，保留原事件 ID。只需登记事件时可以关闭 `EnableDispatcher`，由独立进程调度或手动调用 `DispatchOnceAsync`。该方法返回 true 表示领到了记录，发送结果以表内状态为准。

自动清理默认关闭。配置 `Retention` 后每隔 `CleanupInterval`（默认 1 分钟）从每张表最多删除 `CleanupBatchSize`（默认 500）条过期成功记录。手动模式可调用 `CleanupAsync(before, take, ct)`。保留期必须覆盖业务处理、延迟、重试、人工重放和历史回读的完整窗口。去重记录被删除后，再次处理相同事件可能产生新的业务变更。

追踪和监控沿用 `Maomi.MQ.Pulsar` 的 ActivitySource 和 Meter。可监听 `outbox.dispatch`、`maomi.mq.pulsar.outbox.attempts` 和 `maomi.mq.pulsar.inbox.checks`。发件指标仅记录结果已尝试落库且数据库调用返回的次数，收件指标记录去重检查，不能直接作为已提交订单数。
