// <copyright file="RabbitMqTracingTests.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Consumer;
using Maomi.MQ.Diagnostics;
using Maomi.MQ.RabbitMQ.UnitTests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Diagnostics;
using System.Text;

namespace Maomi.MQ.RabbitMQ.UnitTests.Diagnostics;

[Collection(nameof(PublisherDiagnosticsTests))]
public class RabbitMqTracingTests
{
    [Fact]
    public void StopEventEnrichesOnlyTheCurrentPublishBeforeExport()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var diagnostics = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        using var traces = Listen();
        using var subscription = new Events((name, value) =>
        {
            if (name == DiagnosticName.Event.PublisherStop && value is MessageHeader header)
            {
                Activity.Current?.SetTag("stopped.id", header.Id);
            }
        });
        var first = new MessageHeader { Id = "outer" };
        var second = new MessageHeader { Id = "inner" };
        using var outer = diagnostics.Start(first, "ex", "route");
        using var inner = diagnostics.Start(second, "ex", "route");
        Assert.NotNull(outer);
        Assert.NotNull(inner);

        diagnostics.Stop(second, "ex", "route", inner);
        Assert.True(inner.IsStopped);
        Assert.Equal("inner", inner.GetTagItem("stopped.id"));
        Assert.Same(outer, Activity.Current);
        Assert.Null(outer.GetTagItem("stopped.id"));

        diagnostics.Stop(first, "ex", "route", outer);
        Assert.Equal("outer", outer.GetTagItem("stopped.id"));
    }

    [Fact]
    public async Task ThrowingDiagnosticSubscribersCannotTurnSuccessIntoARetry()
    {
        var harness = new RabbitMqTestHarness();
        using var provider = CreateProvider(harness);
        using var traces = Listen();
        var seen = new List<string>();
        using var subscription = new Events((name, _) =>
        {
            seen.Add(name);
            throw new InvalidOperationException("Observer failed");
        });
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(provider);
        await publisher.PublishAsync("ex", "route", new { Value = 1 });
        Assert.Single(Sends(harness));
        var consumer = new ConsumerDiagnostics(provider);
        using var activity = consumer.StartConsume(default, Delivery(new BasicProperties()), new ConsumerOptions { Queue = "queue" });
        Assert.NotNull(activity);
        consumer.StopConsume(default, activity);
        Assert.True(activity.IsStopped);
        Assert.Equal(new[] { DiagnosticName.Event.PublisherStart, DiagnosticName.Event.PublisherStop,
            DiagnosticName.Event.ConsumerStart, DiagnosticName.Event.ConsumerStop }, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaomiOnlyTracingPropagatesEachPublishWithoutMutatingReusableHeaders(bool raw)
    {
        var harness = new RabbitMqTestHarness();
        using var provider = CreateProvider(harness);
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(provider);
        var consumer = new ConsumerDiagnostics(provider);
        var sent = new List<Activity>();
        using var traces = Listen(sent);
        var properties = new BasicProperties
        {
            Headers = new Dictionary<string, object?> { ["tenant"] = "team" },
            CorrelationId = "corr",
        };
        for (int index = 0; index < 2; index++)
        {
            using var parent = new Activity("upstream").SetIdFormat(ActivityIdFormat.W3C).Start();
            parent.TraceStateString = "vendor=request" + index;
            var channel = harness.SharedChannelMock.Object;
            if (raw)
            {
                await publisher.PublishChannelAsync(channel, "ex", "route", new MessageHeader { Id = "raw" }, [1], properties);
            }
            else
            {
                await publisher.PublishChannelAsync(channel, "ex", "route", new { Value = 1 }, properties);
            }

            Assert.Same(parent, Activity.Current);
        }

        Assert.Single(properties.Headers);
        var messages = Sends(harness);
        Assert.Equal(2, messages.Length);
        Assert.Equal(2, sent.Count);
        Assert.NotEqual(sent[0].TraceId, sent[1].TraceId);
        for (int index = 0; index < 2; index++)
        {
            var outbound = messages[index];
            Assert.NotSame(properties, outbound);
            Assert.NotSame(properties.Headers, outbound.Headers);
            Assert.Equal("corr", outbound.CorrelationId);
            Assert.Equal("team", outbound.Headers!["tenant"]);
            Assert.Equal(sent[index].Id, outbound.Headers["traceparent"]);
            Assert.Equal("vendor=request" + index, outbound.Headers["tracestate"]);

            // AMQP decodes string header values as UTF-8 byte arrays.
            var inbound = new BasicProperties(outbound)
            {
                Headers = outbound.Headers.ToDictionary(p => p.Key, p => (object?)Encoding.UTF8.GetBytes((string)p.Value!))
            };
            using var unrelated = new Activity("unrelated host activity").Start();
            using var consume = consumer.StartConsume(default, Delivery(inbound), new ConsumerOptions { Queue = "q" });
            Assert.NotNull(consume);
            Assert.Equal(sent[index].TraceId, consume.TraceId);
            Assert.Equal(sent[index].SpanId, consume.ParentSpanId);
            Assert.Equal(sent[index].TraceStateString, consume.TraceStateString);
            consumer.StopConsume(default, consume);
            Assert.Same(unrelated, Activity.Current);
        }
    }

    [Fact]
    public async Task ExplicitContextSurvivesMaomiAndNativeInjectionOnlyTouchesTheSendCopy()
    {
        var harness = new RabbitMqTestHarness();
        using var provider = CreateProvider(harness);
        using var traces = Listen();
        var publisher = ActivatorUtilities.CreateInstance<DefaultMessagePublisher>(provider);
        const string explicitParent = "00-11111111111111111111111111111111-2222222222222222-01";
        var properties = new BasicProperties
        {
            Headers = new Dictionary<string, object?> { ["traceparent"] = explicitParent, ["tracestate"] = "app=original" },
        };
        await publisher.PublishAsync("ex", "route", new { Value = 1 }, properties);
        var outbound = Assert.Single(Sends(harness));
        Assert.Equal(explicitParent, outbound.Headers!["traceparent"]);
        Assert.Equal("app=original", outbound.Headers["tracestate"]);

        using var clientSpan = new Activity("native publish").SetIdFormat(ActivityIdFormat.W3C).Start();
        clientSpan.TraceStateString = "app=client";
        RabbitMQActivitySource.ContextInjector(clientSpan, outbound.Headers);
        Assert.Equal(clientSpan.Id, outbound.Headers["traceparent"]);
        Assert.Equal(explicitParent, properties.Headers["traceparent"]);
        Assert.Equal("app=original", properties.Headers["tracestate"]);
    }

    private static ServiceProvider CreateProvider(RabbitMqTestHarness harness)
        => harness.ServiceCollection.AddSingleton<IPublisherDiagnostics, PublisherDiagnostics>().BuildServiceProvider();

    private static BasicProperties[] Sends(RabbitMqTestHarness harness)
        => harness.SharedChannelMock.Invocations.Where(i => i.Method.Name == nameof(IChannel.BasicPublishAsync))
            .Select(i => (BasicProperties)i.Arguments[3]).ToArray();

    private static BasicDeliverEventArgs Delivery(BasicProperties properties)
        => new("tag", 1, false, "ex", "route", properties, new byte[1], default);

    private static ActivityListener Listen(List<Activity>? sent = null)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is DiagnosticName.ActivitySource.Publisher or DiagnosticName.ActivitySource.Consumer,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == DiagnosticName.ActivitySource.Publisher)
                {
                    sent?.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class Events : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> subscriptions = [];
        private readonly Action<string, object?> onEvent;

        public Events(Action<string, object?> onEvent)
        {
            this.onEvent = onEvent;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name is DiagnosticName.Listener.Publisher or DiagnosticName.Listener.Consumer)
            {
                subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value) => onEvent(value.Key, value.Value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }

        public void Dispose()
        {
            foreach (var subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
