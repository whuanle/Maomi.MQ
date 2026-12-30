using Maomi.MQ.Default;
using Maomi.MQ.Defaults;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.Transports.UnitTests;

public class TransportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameNameCoexistsWithRabbitInEitherOrder(bool rabbitFirst)
    {
        var services = new ServiceCollection().AddLogging();
        void Rabbit() => services.AddMaomiMQCore(23).AddMaomiMQ(o => o.Rabbit = _ => { }, []);

        if (rabbitFirst) Rabbit();
        services.AddMaomiKafka("events", o =>
        {
            o.Client.BootstrapServers = "localhost:9092";
            o.Client.Set("test.mock.num.brokers", "1");
            o.AddProducer<string, byte[]>();
        });
        services.AddMaomiPulsar("events", o => o.Client.ServiceUrl(new Uri("pulsar://localhost:6650")));
        if (!rabbitFirst) Rabbit();

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var kafka = sp.GetRequiredKeyedService<IKafkaProducer<string, byte[]>>("events");
        var pulsar = sp.GetRequiredKeyedService<IPulsarConnection>("events");
        Assert.Same(kafka, provider.GetRequiredKeyedService<IKafkaProducer<string, byte[]>>("events"));
        Assert.Same(pulsar, provider.GetRequiredKeyedService<IPulsarConnection>("events"));
        Assert.Same(sp.GetRequiredService<IMessagePublisher>(), sp.GetRequiredService<IChannelMessagePublisher>());
        Assert.Equal(23, sp.GetRequiredService<MqOptions>().WorkId);
        Assert.Equal(23L, (Assert.Single(sp.GetServices<IIdProvider>()).NextId() >> 10) & 63);
        Assert.Single(sp.GetServices<IRetryPolicyFactory>());
    }

    [Fact]
    public void TopicClientsDoNotRegisterRabbitServices()
    {
        var services = new ServiceCollection()
            .AddMaomiKafka("events", o => o.Client.BootstrapServers = "localhost:9092")
            .AddMaomiPulsar("events", _ => { });
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMessagePublisher)
            || d.ServiceType == typeof(IIdProvider) || d.ServiceType == typeof(IRetryPolicyFactory)
            || d.ServiceType == typeof(IMessageSerializer));
    }

    [Fact]
    public void CoreForwardsLegacyTypeIdentities()
    {
        var core = typeof(IConsumer<>).Assembly;
        Assert.Equal("Maomi.MQ.Core", core.GetName().Name);
        Assert.Same(core, typeof(ConsumerState).Assembly);
        Assert.Same(core, typeof(MessageHeader).Assembly);
        Type[] moved = [typeof(IIdProvider), typeof(DefaultIdProvider), typeof(IMessageSerializer), typeof(DefaultJsonMessageSerializer)];
        foreach (var type in moved)
        {
            Assert.Equal("Maomi.MQ.Primitives", type.Assembly.GetName().Name);
            Assert.Same(type, Type.GetType($"{type.FullName}, Maomi.MQ.Core", throwOnError: true));
            Assert.Contains(type, core.GetForwardedTypes());
        }
    }

    [Fact]
    public void EachLibraryOnlyReferencesItsOwnClient()
    {
        AssertClient(typeof(IKafkaProducer<,>), "Confluent.Kafka");
        AssertClient(typeof(IPulsarConnection), "DotPulsar");
        AssertClient(typeof(IIdProvider), null);

        static void AssertClient(Type type, string? client)
        {
            var references = type.Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
            if (client != null) Assert.Contains(client, references);
            Assert.DoesNotContain(references, name => name!.StartsWith("Maomi.MQ", StringComparison.Ordinal)
                || (name is "Confluent.Kafka" or "DotPulsar" or "RabbitMQ.Client" && name != client));
        }
    }
}
