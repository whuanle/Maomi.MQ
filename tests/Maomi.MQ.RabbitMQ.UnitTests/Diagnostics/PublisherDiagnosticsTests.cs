using Maomi.MQ;
using Maomi.MQ.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Maomi.MQ.RabbitMQ.UnitTests.Diagnostics;

// ActivityListener subscriptions are process-wide.
[CollectionDefinition(nameof(PublisherDiagnosticsTests), DisableParallelization = true)]
public class PublisherDiagnosticsCollection { }

[Collection(nameof(PublisherDiagnosticsTests))]
public class PublisherDiagnosticsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(ActivitySamplingResult.None)]
    [InlineData(ActivitySamplingResult.AllDataAndRecorded)]
    public void PublishMetrics_CountEachAttemptRegardlessOfSampling(ActivitySamplingResult? sampling)
    {
        using var traces = ListenToPublisher(sampling);
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var diagnostics = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        var meter = provider.GetRequiredService<IMeterFactory>().Create(DiagnosticName.Meter.Publisher);
        var measurements = new List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>();
        using var metrics = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        metrics.SetMeasurementEventCallback<int>((i, n, tags, _) => measurements.Add((i.Name, n, tags.ToArray())));
        metrics.SetMeasurementEventCallback<long>((i, n, tags, _) => measurements.Add((i.Name, n, tags.ToArray())));
        metrics.Start();

        var header = new MessageHeader { AppId = "app", ContentType = "application/json" };
        foreach (var failed in new[] { false, true })
        {
            using var activity = diagnostics.Start(header, "ex", "route");
            Assert.Equal(sampling == ActivitySamplingResult.AllDataAndRecorded, activity != null);
            if (failed)
            {
                diagnostics.Exception(header, "ex", "route", new InvalidOperationException(), activity);
            }

            diagnostics.RecordMessageSize(header, "ex", "route", failed ? 0 : 12, activity);
            diagnostics.Stop(header, "ex", "route", activity);
        }

        Assert.Equal(new long[] { 1, 1 }, Values(DiagnosticName.Meter.PublisherMessageCount));
        Assert.Equal(new long[] { 1 }, Values(DiagnosticName.Meter.PublisherFaildMessageCount));
        Assert.Equal(new long[] { 12, 0 }, Values(DiagnosticName.Meter.PublisherMessageSent));
        Assert.All(measurements, measurement => AssertTags(measurement.Tags));

        IEnumerable<long> Values(string name) => measurements.Where(x => x.Name == name).Select(x => x.Value);
    }

    [Fact]
    public void TraceWithoutMetrics_PreservesExceptionTagsAndPayloadSize()
    {
        using var traces = ListenToPublisher(ActivitySamplingResult.AllDataAndRecorded);
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var diagnostics = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        var header = new MessageHeader { AppId = "app", ContentType = "application/json" };
        using var activity = diagnostics.Start(header, "ex", "route");
        Assert.NotNull(activity);

        diagnostics.Exception(header, "ex", "route", new InvalidOperationException(), activity);
        diagnostics.RecordMessageSize(header, "ex", "route", 12, activity);
        diagnostics.Stop(header, "ex", "route", activity);

        AssertTags(Assert.Single(activity.Events, e => e.Name == "exception").Tags);
        Assert.Equal(12L, activity.GetTagItem("messaging.message_payload_size_bytes"));
    }

    [Fact]
    public void Publisher_ReusesDiagnosticsAcrossListenerChanges()
    {
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var diagnostics = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        var header = new MessageHeader { AppId = "app", ContentType = "application/json" };
        Assert.Null(diagnostics.Start(header, "ex", "route"));

        using var parent = new Activity("upstream").Start();
        for (var i = 0; i < 2; i++)
        {
            using (ListenToPublisher(ActivitySamplingResult.AllDataAndRecorded))
            {
                var message = header with { Id = $"message-{i}" };
                using var activity = diagnostics.Start(message, "ex", "route");
                Assert.NotNull(activity);
                Assert.Same(parent, activity.Parent);
                Assert.Equal(message.Id, activity.GetTagItem("messaging.message_id"));

                diagnostics.RecordMessageSize(message, "ex", "route", 12, activity);
                diagnostics.Stop(message, "ex", "route", activity);

                Assert.Equal(12L, activity.GetTagItem("messaging.message_payload_size_bytes"));
                Assert.Equal(ActivityStatusCode.Ok, activity.Status);
                Assert.Same(parent, Activity.Current);
            }

            Assert.Null(diagnostics.Start(header, "ex", "route"));
        }
    }

    [Fact]
    public void ListenerAddedAfterConstruction_RecordsPublishException()
    {
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var diagnostics = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        using var traces = ListenToPublisher(ActivitySamplingResult.AllDataAndRecorded);
        var header = new MessageHeader { AppId = "app", ContentType = "application/json" };
        using var activity = diagnostics.Start(header, "ex", "route");
        Assert.NotNull(activity);

        diagnostics.Exception(header, "ex", "route", new InvalidOperationException(), activity);

        AssertTags(Assert.Single(activity.Events, e => e.Name == "exception").Tags);
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        diagnostics.Stop(header, "ex", "route", activity);
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    private static ActivityListener? ListenToPublisher(ActivitySamplingResult? sampling)
    {
        if (sampling == null)
        {
            return null;
        }

        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DiagnosticName.ActivitySource.Publisher,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling.Value
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static void AssertTags(IEnumerable<KeyValuePair<string, object?>> tags)
    {
        var values = tags.ToDictionary(x => x.Key, x => x.Value);
        Assert.Equal("app", values["AppId"]);
        Assert.Equal("ex", values["Exchange"]);
        Assert.Equal("route", values["RoutingKey"]);
        Assert.Equal("application/json", values["ContentType"]);
    }

    [Fact]
    public void StartStopExceptionRecord_ShouldNotThrow()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();

        var options = new MqOptions
        {
            AppName = "app",
            WorkId = 1,
            AutoQueueDeclare = true,
            ConnectionFactory = new Moq.Mock<IConnectionFactory>().Object,
            MessageSerializers = Array.Empty<IMessageSerializer>(),
        };

        var diagnostics = new PublisherDiagnostics(provider, options);

        var header = new MessageHeader
        {
            Id = "id",
            AppId = "app",
            ContentType = "application/json",
            Type = "type",
        };

        var activity = diagnostics.Start(header, "ex", "route");
        diagnostics.RecordMessageSize(header, "ex", "route", 12, activity);
        diagnostics.Exception(header, "ex", "route", new Exception("boom"), activity);
        diagnostics.Stop(header, "ex", "route", activity);
    }
}
