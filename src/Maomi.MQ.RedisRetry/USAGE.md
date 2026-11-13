# Maomi.MQ.RedisRetry 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

此扩展将 Maomi.MQ 消费重试状态保存在 Redis 中，减少应用重启后重试次数丢失带来的重复重试。它依赖 `Maomi.MQ.RabbitMQ` 和 StackExchange.Redis。

## 功能清单

- 注册 Redis-backed `IRetryPolicyFactory`，替换主包内置的默认重试策略。
- 在 Redis 中记录消费重试计数，进程重启后可继续沿用尚未过期的计数。
- 通过调用方提供的 StackExchange.Redis `IDatabase` 访问 Redis，连接生命周期由应用管理。
- 提供退避重试；默认记录保留 5 分钟，超过期限后重试状态会过期并重新计算。
- 仍使用主包的消费失败与 fallback 流程；不提供消息去重、业务幂等或死信队列本身。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.RedisRetry
dotnet add package StackExchange.Redis
```

## 注册

先注册 Maomi.MQ，再将 Redis 的 `IDatabase` 提供给扩展。`AddMaomiMQRedisRetry` 会替换默认 `IRetryPolicyFactory` 注册：

```csharp
using Maomi.MQ;
using RabbitMQ.Client;
using StackExchange.Redis;

var redis = await ConnectionMultiplexer.ConnectAsync(
    builder.Configuration.GetConnectionString("Redis")!);

builder.Services.AddMaomiMQ(options =>
{
    options.WorkId = 1;
    options.AppName = "orders-worker";
    options.Rabbit = rabbit =>
    {
        rabbit.HostName = builder.Configuration["RabbitMQ:Host"] ?? "localhost";
        rabbit.UserName = builder.Configuration["RabbitMQ:User"] ?? "guest";
        rabbit.Password = builder.Configuration["RabbitMQ:Password"] ?? "guest";
    };
}, [typeof(Program).Assembly]);

builder.Services.AddMaomiMQRedisRetry(_ => redis.GetDatabase());
```

应用应管理 `ConnectionMultiplexer` 的生命周期（通常作为单例复用），不要为每条消息新建 Redis 连接。若使用 Generic Host，请将连接的创建/释放纳入 Host 生命周期管理。

## 行为和注意事项

- 此包提供的是 Redis-backed `IRetryPolicyFactory`，不负责注册 RabbitMQ，也不替代消息幂等处理。
- 根据参考文档，默认重试状态 key 保留 5 分钟；超过保留期后重新处理时，剩余重试次数可能重新计算。
- Redis 不可用时的故障策略应结合业务要求设计，并为消费操作实现幂等。
- 该包和默认重试策略只对 Maomi.MQ 消费处理失败流程生效；死信路由仍需在消费者配置中关闭失败重回队列并设置死信 exchange/routing key。

更多重试与死信配置参阅 [Maomi.MQ 重试文档](https://docs.whuanle.cn/zh/maomi_mq/5.retry.html)。
