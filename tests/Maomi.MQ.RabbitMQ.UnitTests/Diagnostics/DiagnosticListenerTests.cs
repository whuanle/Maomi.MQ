using Maomi.MQ.Consumer;
using Maomi.MQ.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Diagnostics;

namespace Maomi.MQ.RabbitMQ.UnitTests.Diagnostics;

[Collection(nameof(PublisherDiagnosticsTests))]
public class DiagnosticListenerTests
{
    [Fact]
    public void MessageEvents_FollowSubscriptionsWithoutChangingPayloads()
    {
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var publisher = new PublisherDiagnostics(provider, new MqOptions { AppName = "app" });
        var consumer = new ConsumerDiagnostics(provider);
        var header = new MessageHeader { Id = "message-id", AppId = "app", ContentType = "application/json" };
        var options = new ConsumerOptions { Queue = "queue" };
        var delivery = new BasicDeliverEventArgs("tag", 1, false, "ex", "key", new BasicProperties(), default, default);
        var error = new InvalidOperationException("test");
        using var trace = new ActivityListener
        {
            ShouldListenTo = source => source.Name is DiagnosticName.ActivitySource.Publisher or DiagnosticName.ActivitySource.Consumer,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(trace);

        void Run()
        {
            using var send = publisher.Start(header, "ex", "key");
            publisher.Exception(header, "ex", "key", error, send);
            publisher.Stop(header, "ex", "key", send);
            using var receive = consumer.StartConsume(header, delivery, options);
            consumer.ExceptionConsume(header, error, receive);
            consumer.StopConsume(header, receive);
            Assert.Equal(ActivityStatusCode.Error, send?.Status);
            Assert.Equal(ActivityStatusCode.Error, receive?.Status);
        }

        Run();
        // Different components can publish under the same listener name.
        var sources = new List<DiagnosticListener>();
        using var discovery = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name is DiagnosticName.Listener.Publisher or DiagnosticName.Listener.Consumer)
            {
                sources.Add(listener);
            }
        }));
        var events = new List<KeyValuePair<string, object?>>();
        var observer = new Observer<KeyValuePair<string, object?>>(events.Add);
        for (var i = 0; i < 2; i++)
        {
            var subscriptions = sources.Select(source => source.Subscribe(observer)).ToArray();
            try
            {
                Run();
            }
            finally
            {
                foreach (var subscription in subscriptions)
                {
                    subscription.Dispose();
                }
            }

            Assert.Equal(new[]
            {
                DiagnosticName.Event.PublisherStart, DiagnosticName.Event.PublisherExecption, DiagnosticName.Event.PublisherStop,
                DiagnosticName.Event.ConsumerStart, DiagnosticName.Event.ConsumerExecption, DiagnosticName.Event.ConsumerStop
            }, events.Select(e => e.Key));
            Assert.Same(error, events[1].Value);
            Assert.All(events.Where(e => e.Key != DiagnosticName.Event.PublisherExecption),
                e => Assert.Equal(header.Id, Assert.IsType<MessageHeader>(e.Value).Id));
            events.Clear();
            Run();
            Assert.Empty(events);
        }
    }

    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnError(Exception error) => throw error;
        public void OnCompleted() { }
    }
}
