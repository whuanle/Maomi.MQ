using Maomi.MQ;
using Maomi.MQ.Consumer;
using Maomi.MQ.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Diagnostics.Metrics;

namespace Maomi.MQ.RabbitMQ.UnitTests.Diagnostics;

public class ConsumerDiagnosticsTests
{
    [Theory]
    [InlineData("maomimq_consumer_message_pull_count", 1)]
    [InlineData("maomimq_consumer_message_received", 12)]
    [InlineData("maomimq_consumer_message_faild_count", 1)]
    public void MetricsCanBeEnabledIndividuallyAfterStartup(string name, long expected)
    {
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var diagnostics = new ConsumerDiagnostics(provider);
        var meter = provider.GetRequiredService<IMeterFactory>().Create(DiagnosticName.Meter.Consumer);
        var options = new ConsumerOptions { Queue = "q" };
        var header = new MessageHeader { AppId = "app", ContentType = "application/json" };
        var delivery = new BasicDeliverEventArgs("tag", 1, false, "ex", "route", new BasicProperties(), new byte[12], default);
        var measurements = new List<long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter == meter && instrument.Name == name)
                {
                    owner.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => measurements.Add(value));
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measurements.Add(value));
        listener.Start();
        using var activity = diagnostics.StartConsume(header, delivery, options);
        diagnostics.RecordFail(header, options);
        diagnostics.StopConsume(header, activity);
        Assert.Equal(expected, Assert.Single(measurements));
    }

    [Fact]
    public void StartAndStopConsume_ShouldNotThrow()
    {
        var diagnostics = CreateDiagnostics();
        var header = new MessageHeader { Id = "id", AppId = "app", ContentType = "application/json", Type = "t" };
        var options = new ConsumerOptions { Queue = "queue-a", BindExchange = "ex", RoutingKey = "route" };

        var properties = new BasicProperties
        {
            MessageId = "id",
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ContentType = "application/json",
            Type = "t",
            AppId = "app",
        };

        var args = new BasicDeliverEventArgs(
            "ctag",
            1,
            false,
            "ex",
            "route",
            properties,
            ReadOnlyMemory<byte>.Empty,
            CancellationToken.None);

        var activity = diagnostics.StartConsume(header, args, options);
        diagnostics.StopConsume(header, activity);
    }

    [Fact]
    public void StartStopExecuteRetryFallbackAndException_ShouldNotThrow()
    {
        var diagnostics = CreateDiagnostics();
        var header = new MessageHeader { Id = "id", AppId = "app", ContentType = "application/json", Type = "t" };

        var execute = diagnostics.StartExecute(header);
        diagnostics.ExceptionExecute(header, new Exception("boom"), execute);
        diagnostics.StopExecute(header, execute);

        var retry = diagnostics.StartRetry(header);
        diagnostics.ExceptionRetry(header, new Exception("boom"), retry);
        diagnostics.StopRetry(header, retry);

        var fallback = diagnostics.StartFallback(header);
        diagnostics.ExceptionFallback(header, new Exception("boom"), fallback);
        diagnostics.StopFallback(header, ConsumerState.Nack, fallback);
    }

    [Fact]
    public void RecordFail_ShouldNotThrow()
    {
        var diagnostics = CreateDiagnostics();
        var header = new MessageHeader { Id = "id", AppId = "app", ContentType = "application/json", Type = "t" };
        var options = new ConsumerOptions { Queue = "queue-a", BindExchange = "ex", RoutingKey = "route" };

        diagnostics.RecordFail(header, options);
    }

    private static ConsumerDiagnostics CreateDiagnostics()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        return new ConsumerDiagnostics(provider);
    }
}
