# Maomi.MQ.Pulsar.MediatR

订阅继续使用 `Maomi.MQ.Pulsar` 的 `Subscribe` 和 `SubscribeAdaptive`。只需在消费者类型的位置选择一个适配器。应用负责注册 MediatR 和业务处理器，适配包不会扫描程序集。

| 消费者类型 | MediatR 处理器 | 适用情况 |
| --- | --- | --- |
| `PulsarCommandConsumer<T>` | `IRequestHandler<T>` | Schema 解码出的 T 已实现无返回值的 `IRequest` |
| `PulsarNotificationConsumer<T>` | `INotificationHandler<T>` | T 已实现 `INotification`，需要进程内分发通知 |
| `PulsarContextCommandConsumer<T>` | `IRequestHandler<PulsarRequest<T>>` | 一个命令处理器需要原生消息或订阅信息 |
| `PulsarContextNotificationConsumer<T>` | `INotificationHandler<PulsarNotification<T>>` | 通知处理器需要原生消息或订阅信息 |

## 用原生消息处理订单

以下示例假设宿主已注册 MediatR。若应用已经注册了 `RecordOrder`，省略示例的 `AddScoped`。

```csharp
using DotPulsar;
using Maomi.MQ;
using Maomi.MQ.Pulsar.MediatR;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

services.AddScoped<IRequestHandler<PulsarRequest<string>>, RecordOrder>();
services.AddMaomiPulsar("events", options =>
{
    options.Client.ServiceUrl(new Uri("pulsar://127.0.0.1:6650"));
    options.Subscribe<string, PulsarContextCommandConsumer<string>>(
        "persistent://public/default/orders", "billing", Schema.String,
        maxConcurrency: 4,
        configure: c => c.SubscriptionType = SubscriptionType.KeyShared,
        failureDelay: TimeSpan.FromSeconds(2));
});

sealed class RecordOrder : IRequestHandler<PulsarRequest<string>>
{
    public Task Handle(PulsarRequest<string> request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message = request.Message;
        Console.WriteLine($"{request.Subscription} {message.MessageId} {message.Key} {message.Value()}");
        return Task.CompletedTask;
    }
}
```

使用 KeyShared 时，生产者应按订单设置稳定的 Key。包装对象只读提供 `Message`、`Subscription`、`SubscriptionType` 和 `CancellationToken`。原生消息只在处理期间有效。需要手动确认或累计确认时，请直接实现 `IPulsarConsumer<T>`。

## 用 Shared 订阅并发分发通知

应用注册相应的 `INotificationHandler<PulsarNotification<string>>` 后，在连接配置中增加独立订阅。自调并发只适用于 Shared。

```csharp
options.SubscribeAdaptive<string, PulsarContextNotificationConsumer<string>>(
    "persistent://public/default/orders", "order-audit", Schema.String,
    maxConcurrency: 12,
    tuning: new PulsarAutoTuneOptions { InitialConcurrency = 2 });
```

每次投递都在订阅宿主创建的独立作用域中解析 `ISender` 或 `IPublisher`。请保留默认的自动确认。宿主等待整个 MediatR 调用和作用域释放成功后才确认，停机时通过处理器参数传入取消令牌。处理器应等待业务操作完成并传递异常，失败时由宿主按订阅模式请求重投。

同一条通知的多个处理器共享一次投递。部分处理器成功后若其他处理器失败，已成功的处理器在重投时可能再次运行。请按业务键保证幂等。需要各自独立确认和重投时，为不同业务使用独立的 Pulsar 订阅名。
