// <copyright file="InstrumentationTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.MaomiMQ;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Maomi.MQ.Instrumentation.UnitTests;

public class InstrumentationTests
{
    private const string Publisher = "Maomi.MQ.Publisher";
    private const string Consumer = "Maomi.MQ.Consumer";
    private const string Kafka = "Maomi.MQ.Kafka";
    private const string Pulsar = "Maomi.MQ.Pulsar";
    private const string Extra = "Maomi.MQ.Custom";
    private const string PublisherListener = "MaomiMQPublisherHandlerDiagnosticListener";
    private const string ConsumerListener = "MaomiMQConsumerHandlerDiagnosticListener";

    [Fact]
    public void TracesExportEveryBuiltInSourceOnceAndIgnoreUnknownSources()
    {
        string[] expected = [Publisher, Consumer, "Maomi.MQ", "Maomi.MQ.EventBus", "Maomi.MQ.Execute",
            "Maomi.MQ.Retry", "Maomi.MQ.Fallback", "Maomi.MQ.EventBus.Execute", Kafka, Pulsar];
        var exported = new List<string>();
        using var listener = new DiagnosticListener(PublisherListener);
        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddMaomiMQInstrumentation()
            .AddProcessor(new SimpleActivityExportProcessor(new Capture<Activity>(a => exported.Add(a.Source.Name))))
            .Build();

        Assert.False(listener.IsEnabled());
        foreach (var name in expected.Append(Extra))
        {
            using var source = new ActivitySource(name);
            using var activity = source.StartActivity("send");
        }

        Assert.Equal(expected, exported);
    }

    [Fact]
    public void MetricsWorkWithoutTracingForExistingAndLateMeters()
    {
        var exported = new List<(string Name, long Sum)>();
        using var early = new Meter(Publisher);
        var send = early.CreateCounter<long>("messages");
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMaomiMQInstrumentation()
            .AddReader(CounterReader(exported))
            .Build();
        using var consumer = new Meter(Consumer);
        using var kafka = new Meter(Kafka);
        using var pulsar = new Meter(Pulsar);
        using var extra = new Meter(Extra);
        send.Add(1);
        consumer.CreateCounter<long>("messages").Add(2);
        kafka.CreateCounter<long>("messages").Add(3);
        pulsar.CreateCounter<long>("messages").Add(4);
        extra.CreateCounter<long>("messages").Add(5);

        Assert.True(provider.ForceFlush());
        Assert.Equal(new[] { (Publisher, 1L), (Consumer, 2L), (Kafka, 3L), (Pulsar, 4L) },
            exported.OrderBy(point => point.Sum));
    }

    [Fact]
    public void TraceSelectionAndCustomSourcesAreIndependentOfMetricSelection()
    {
        using var listener = new DiagnosticListener(ConsumerListener);
        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddMaomiMQInstrumentation(options =>
            {
                options.Systems = MaomiMQSystems.Kafka | MaomiMQSystems.Pulsar;
                options.Sources.Add(Extra);
                options.RecordException = true;
            }).Build();
        using var metrics = Sdk.CreateMeterProviderBuilder()
            .AddMaomiMQInstrumentation(MaomiMQSystems.RabbitMQ | MaomiMQSystems.Pulsar)
            .AddReader(CounterReader([]))
            .Build();

        Assert.False(listener.IsEnabled());
        foreach (var name in new[] { Publisher, Consumer, Kafka, Pulsar, Extra })
        {
            using var source = new ActivitySource(name);
            using var meter = new Meter(name);
            Assert.Equal(name is Kafka or Pulsar or Extra, source.HasListeners());
            Assert.Equal(name is Publisher or Consumer or Pulsar, meter.CreateCounter<long>("messages").Enabled);
        }
    }

    [Theory]
    [InlineData(PublisherListener, Publisher)]
    [InlineData(ConsumerListener, Consumer)]
    public void LegacyEnrichmentIsScopedToTheMatchingActivityAndDisposed(string listenerName, string sourceName)
    {
        var enriched = new List<string>();
        using var source = new ActivitySource(sourceName);
        using var kafka = new ActivitySource(Kafka);
        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddMaomiMQInstrumentation(options =>
            {
                options.RecordException = true;
                options.Enrich = (activity, name, payload) =>
                {
                    enriched.Add(name);
                    throw new InvalidOperationException("Application callback failed");
                };
            }).Build();
        using var listener = new DiagnosticListener(listenerName);
        using var parent = kafka.StartActivity("process");
        Assert.NotNull(parent);
        using (var child = source.StartActivity("send"))
        {
            Assert.NotNull(child);
            listener.Write("start", new object());
            listener.Write("error", new InvalidOperationException("First"));
            listener.Write("error", new InvalidOperationException("Second"));
            Assert.Equal(ActivityStatusCode.Error, child.Status);
            Assert.Equal("exception", Assert.Single(child.Events).Name);
        }

        listener.Write("stop", new InvalidOperationException("Already stopped"));
        Assert.Equal(ActivityStatusCode.Unset, parent.Status);
        Assert.Empty(parent.Events);
        Assert.Equal(new[] { "start", "error", "error" }, enriched);
        parent.Stop();
        tracer.Dispose();
        Assert.False(listener.IsEnabled());
    }

    [Fact]
    public void HostLogsAreIndependentAndCorrelateWithActiveTraces()
    {
        var exported = new List<(string? Category, ActivityTraceId TraceId)>();
        var capture = new Capture<LogRecord>(log => exported.Add((log.CategoryName, log.TraceId)));
        using var factory = LoggerFactory.Create(logging => logging.AddOpenTelemetry(options =>
            options.AddProcessor(new SimpleLogRecordExportProcessor(capture))));
        var logger = factory.CreateLogger(Kafka);
        var ambientTraceId = Activity.Current?.TraceId ?? default;
        logger.LogInformation("Before tracing");
        using var tracer = Sdk.CreateTracerProviderBuilder().AddMaomiMQInstrumentation().Build();
        using var source = new ActivitySource(Kafka);
        using var activity = source.StartActivity("consume");
        Assert.NotNull(activity);
        logger.LogInformation("Consuming");
        Assert.Collection(exported,
            log => Assert.Equal((Kafka, ambientTraceId), log),
            log => Assert.Equal((Kafka, activity.TraceId), log));
    }

    [Fact]
    public void OptionsRejectUnknownSystems()
    {
        const MaomiMQSystems unknown = (MaomiMQSystems)8;
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Sdk.CreateTracerProviderBuilder().AddMaomiMQInstrumentation(o => o.Systems = unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Sdk.CreateMeterProviderBuilder().AddMaomiMQInstrumentation(unknown));
    }

    private static BaseExportingMetricReader CounterReader(List<(string, long)> exported)
        => new(new Capture<Metric>(metric =>
        {
            foreach (ref readonly var point in metric.GetMetricPoints())
            {
                exported.Add((metric.MeterName, point.GetSumLong()));
            }
        }));

    private sealed class Capture<T>(Action<T> append) : BaseExporter<T> where T : class
    {
        public override ExportResult Export(in Batch<T> batch)
        {
            foreach (var item in batch)
            {
                append(item);
            }

            return ExportResult.Success;
        }
    }
}
