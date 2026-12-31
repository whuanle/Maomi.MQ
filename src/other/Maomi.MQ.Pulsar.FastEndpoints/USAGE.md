# Maomi.MQ.Pulsar.FastEndpoints

在 Generic Host 项目中安装 `Maomi.MQ.Pulsar.FastEndpoints`。下面的两个订阅分别处理下单命令和付款事件。命令按订单键分配，事件使用 Shared 订阅并按负载调整并发数。

```csharp
using DotPulsar;
using FastEndpoints;
using Maomi.MQ;
using Maomi.MQ.Pulsar.FastEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPulsarFastEndpoints();
builder.Services.AddScoped<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
builder.Services.AddScoped<IEventHandler<OrderPaid>, OrderPaidHandler>();
builder.Services.AddMaomiPulsar("orders", options =>
{
    options.Client.ServiceUrl(new Uri("pulsar://127.0.0.1:6650"));
    options.Subscribe<PlaceOrder, PulsarFastEndpointsCommandConsumer<PlaceOrder>>(
        "persistent://public/default/place-order", "orders", Schema.Json<PlaceOrder>(),
        maxConcurrency: 4, configure: c => c.SubscriptionType = SubscriptionType.KeyShared);
    options.SubscribeAdaptive<OrderPaid, PulsarFastEndpointsEventConsumer<OrderPaid>>(
        "persistent://public/default/order-paid", "billing", Schema.Json<OrderPaid>(),
        maxConcurrency: 8, tuning: new PulsarAutoTuneOptions { InitialConcurrency = 2 });
});
await builder.Build().RunAsync();

public sealed record PlaceOrder(long OrderId) : ICommand;
public sealed record OrderPaid(long OrderId) : IEvent;

sealed class PlaceOrderHandler(PulsarFastEndpointsContext<PlaceOrder> delivery)
    : ICommandHandler<PlaceOrder>
{
    private readonly string _subscription = delivery.Subscription;

    public Task ExecuteAsync(PlaceOrder command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Console.WriteLine($"{_subscription} {delivery.Message.MessageId} {command.OrderId}");
        return Task.CompletedTask;
    }
}

sealed class OrderPaidHandler(PulsarFastEndpointsContext<OrderPaid> delivery)
    : IEventHandler<OrderPaid>
{
    public Task HandleAsync(OrderPaid notification, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Console.WriteLine($"{notification.OrderId} {delivery.Message.RedeliveryCount}");
        return Task.CompletedTask;
    }
}
```

- 发送下单命令时请给同一订单设置稳定的消息键。KeyShared 订阅支持固定并发，自适应并发仅适用于 Shared。
- 每次投递使用独立的 DI 作用域。处理器构造时即可读取 `PulsarFastEndpointsContext<T>` 的原生消息、订阅名称、订阅模式和取消令牌。处理结束后绑定会清除，请在处理器返回前等待所有业务任务完成。
- 按示例显式注册处理器接口，即使应用已启用 FastEndpoints 扫描。消费端直接从当前作用域解析并调用接口，不经过 HTTP 管道、全局命令中间件或事件发布器。仅支持无返回值的 `ICommand`。
- 每个命令必须恰好有一个处理器，每个事件至少有一个处理器。同一事件的处理器按注册顺序执行，首个异常会中断后续处理。重投时已完成的处理器可能再次执行，请按业务键保证幂等。
- 保留默认的自动确认。全部处理完成且作用域释放后，Pulsar 消费服务才确认消息。处理器数量错误或处理失败时，宿主等待 `failureDelay` 后请求重投。停机取消时不自动确认。如需手动或累计确认，请直接实现 `IPulsarConsumer<T>`。
