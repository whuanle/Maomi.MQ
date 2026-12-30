# Maomi.MQ.Instrumentation 使用指南

在使用任意一种 Maomi.MQ 库的 .NET Host 中注册一次，即可按名称收集 RabbitMQ、Kafka 和 Pulsar 的追踪与指标。接入包只直接依赖 `OpenTelemetry.Api`。应用自行安装所需的消息库，已有 RabbitMQ 项目的注册代码可继续使用。

## 同时导出追踪、指标和日志

以下示例使用 OTLP。已有 SDK 和导出器时，保留宿主原有配置，分别在追踪和指标构建器中调用一次 `AddMaomiMQInstrumentation()` 即可。日志沿用宿主的 `ILogger` 管道，避免重复添加日志提供程序。

```bash
dotnet add package Maomi.MQ.Instrumentation
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddMaomiMQInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMaomiMQInstrumentation()
        .AddOtlpExporter());

builder.Logging.AddOpenTelemetry(logging => logging.AddOtlpExporter());
```

宿主可通过 `OTEL_SERVICE_NAME` 和 `OTEL_EXPORTER_OTLP_ENDPOINT` 指定服务名与 Collector 地址。日志在存在活动上下文时可关联 TraceId 和 SpanId。停用追踪后，指标与日志仍可独立使用。

## 按消息库筛选

例如同一应用使用三种 MQ，要求只追踪 Kafka 和 Pulsar，同时仅收集 Kafka 指标。将上例的 `builder.Services` 注册替换为以下配置，并在文件顶部导入 `OpenTelemetry.Instrumentation.MaomiMQ`。

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddMaomiMQInstrumentation(options =>
        {
            options.Systems = MaomiMQSystems.Kafka | MaomiMQSystems.Pulsar;
            options.Sources.Add("MyApp.OrderPipeline");
        })
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMaomiMQInstrumentation(MaomiMQSystems.Kafka)
        .AddOtlpExporter());
```

`Systems` 默认值为 `All`。`None` 关闭内置来源。`Sources` 仅追加追踪源，不受筛选影响。需要采集客户端自身的遥测时，按该客户端的实际来源另行注册。`Systems` 不会更改宿主日志级别或类别筛选。

| 消息库 | ActivitySource | Meter |
| --- | --- | --- |
| RabbitMQ | `Maomi.MQ`、`Maomi.MQ.EventBus`、`Maomi.MQ.Publisher`、`Maomi.MQ.Consumer`、`Maomi.MQ.Execute`、`Maomi.MQ.Retry`、`Maomi.MQ.Fallback`、`Maomi.MQ.EventBus.Execute` | `Maomi.MQ.Publisher`、`Maomi.MQ.Consumer` |
| Kafka | `Maomi.MQ.Kafka` | `Maomi.MQ.Kafka` |
| Pulsar | `Maomi.MQ.Pulsar` | `Maomi.MQ.Pulsar` |

## 兼容性与排查

- RabbitMQ 旧版 `Enrich` 和 `RecordException` 选项仍处理发布、消费的 DiagnosticListener 事件。仅当对应活动正在记录数据时执行回调。`RecordException` 处理异常类型的事件载荷，消息库自身已记录的异常不受该选项控制。
- Kafka 和 Pulsar 直接通过各自的 ActivitySource 与 Meter 发出遥测。若需加工所有来源的活动，可在宿主追踪管道中添加处理器。避免把消息 ID、Offset、用户 Key 或消息体加入指标标签。
- 已有指标却看不到追踪时，检查采样、来源选择和导出器。要看到真实消息活动，还需要启动对应消息库并实际收发消息。接入包不会自动创建消息客户端或部署 Collector。
