# OpenTelemetry.Instrumentation.MaomiMQ 使用指南

> 本地资料不足时，查阅完整在线文档：https://docs.whuanle.cn/zh/maomi_mq

此包为 Maomi.MQ 的发布、消费、重试和事件总线操作接入 OpenTelemetry traces 与 metrics。它提供 instrumentation，不会自动添加 exporter、启动 Collector 或部署监控后端。

## 功能清单

- 为 Maomi.MQ 发布、消费、重试、fallback 和事件总线执行等操作生成 tracing 活动。
- 支持通过 OpenTelemetry Tracing pipeline 导出 trace，并可配置是否记录异常。
- 将 Maomi.MQ Publisher 与 Consumer meters 接入 Metrics pipeline。
- 支持与 OpenTelemetry SDK、OTLP exporter、Collector、Jaeger、Prometheus/Grafana 等生态组件组合。
- 不负责安装 exporter、设置应用服务名、采样策略、部署 Collector 或监控后端；这些由宿主应用配置。

## 安装

```bash
dotnet add package Maomi.MQ.RabbitMQ
dotnet add package Maomi.MQ.Instrumentation
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

如果只需要 traces 或 metrics，可按需选择 OpenTelemetry SDK/exporter 包。

## 注册 Tracing 和 Metrics

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddMaomiMQInstrumentation(options => options.RecordException = true)
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMaomiMQInstrumentation()
        .AddOtlpExporter());
```

配置 OTLP endpoint、协议和认证信息，应按所用 exporter 的配置方式从应用配置注入。`AddMaomiMQInstrumentation` 会订阅包内 Maomi.MQ 的 ActivitySource；metrics 扩展会订阅 `Maomi.MQ.Publisher` 和 `Maomi.MQ.Consumer` meters。

## 使用条件和排查

1. 应用还需引用并配置适当的 OpenTelemetry SDK 与 exporter。
2. 确认 OTLP endpoint 可达，并且后端接收相应协议。
3. 要看到消费活动，应用需使用 `Maomi.MQ.RabbitMQ` 并启动 Host。
4. 在 Collector 或后端检查 exporter 错误、服务名与采样配置；没有采样到的 trace 不会出现在 UI 中。

参考：[Maomi.MQ 可观测性文档](https://docs.whuanle.cn/zh/maomi_mq/7.opentelemetry.html)。
