using System.Buffers;
using Confluent.Kafka;
using Google.Protobuf.WellKnownTypes;
using Maomi.MQ.Defaults;
using Maomi.MQ.Message.MessagePack.UnitTests;
using Maomi.MQ.Message.Protobuf_net.UnitTests;
using Maomi.MQ.Message.Thrift.UnitTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maomi.MQ.Transports.UnitTests;

public sealed class SerializationTests
{
    [Fact]
    public void AllFormatsShareTheSamePayloadAcrossTransports()
    {
        IMessageSerializer[] serializers =
        [
            new GoogleProtobufMessageSerializer(),
            new ProtobufNetMessageSerializer(),
            new MessagePackSerializer(),
            new ThriftMessageSerializer(),
            new DefaultJsonMessageSerializer(),
        ];

        Check(new StringValue { Value = "订单" }, serializers[0]);
        Check(new ProtobufNetEvent { Id = 153, Name = "paid" }, serializers[1]);
        Check(new MessagePackEvent { Id = 7, Name = "mp", Tags = ["a", "b"] }, serializers[2]);
        Check(new ThriftEvent { Id = 29, Name = "thrift" }, serializers[3]);
        Check(new Order(12, "json"), serializers[4]);

        void Check<T>(T value, IMessageSerializer expected)
        {
            var serializer = serializers.ResolveSerializer<T>();
            Assert.Same(expected, serializer);
            var payload = expected.Serializer(value);
            var kafka = new KafkaMessageSerializer<T>(serializer);
            var pulsar = serializer.AsPulsarSchema<T>();
            Assert.Equal(payload, kafka.Serialize(value, default));
            Assert.Equal(payload, pulsar.Encode(value).ToArray());
            Assert.Equal(DotPulsar.Schema.ByteArray.SchemaInfo.Type, pulsar.SchemaInfo.Type);
            Assert.Equal(expected.ContentType, pulsar.SchemaInfo.Properties["content-type"]);
            Assert.Equivalent(value, kafka.Deserialize(payload, false, default), strict: true);
            Assert.Equivalent(value, pulsar.Decode(new ReadOnlySequence<byte>(payload), null), strict: true);
            var first = new Segment(payload.AsMemory(0, 1));
            var last = first.Append(payload.AsMemory(1));
            var segmented = new ReadOnlySequence<byte>(first, 0, last, payload.Length - 1);
            Assert.Equivalent(value, pulsar.Decode(segmented, null), strict: true);
        }
    }

    [Fact]
    public void EmptyProtobufAndKafkaNullAreDifferent()
    {
        var codec = new GoogleProtobufMessageSerializer();
        var kafka = new KafkaMessageSerializer<Empty>(codec);
        Assert.Null(kafka.Serialize(null!, default));
        Assert.Null(kafka.Deserialize([], true, default));
        Assert.Empty(kafka.Serialize(new Empty(), default));
        Assert.Equal(new Empty(), kafka.Deserialize([], false, default));
        var schema = codec.AsPulsarSchema<Empty>();
        Assert.Equal(new Empty(), schema.Decode(schema.Encode(new Empty()), null));
        var ints = new KafkaMessageSerializer<int>(new DefaultJsonMessageSerializer());
        Assert.Throws<InvalidOperationException>(() => ints.Deserialize([], true, default));
    }

    [Fact]
    public void RejectsInvalidBindingsBeforeConnecting()
    {
        var serializer = new GoogleProtobufMessageSerializer();
        IMessageSerializer[] serializers = [serializer];
        Assert.Throws<InvalidOperationException>(() => serializers.ResolveSerializer<Order>());
        Assert.Throws<ArgumentException>(() => new KafkaOptions().AddProducer<string, Order>(serializer));
        Assert.Throws<ArgumentException>(() => serializer.AsPulsarSchema<Order>());
        Assert.Throws<ArgumentException>(() => new KafkaOptions().Subscribe<string, StringValue, Sink>(
            "orders", "test", new ThriftMessageSerializer()));
    }

    [Fact]
    public async Task PulsarUsesSameSchemaForProducerAndHostedConsumer()
    {
        var schema = new GoogleProtobufMessageSerializer().AsPulsarSchema<StringValue>();
        await using var sp = new ServiceCollection().AddMaomiPulsar("events", p =>
        {
            p.Producer("orders", "orders", schema);
            p.Subscribe<StringValue, Sink>("orders", "billing", schema);
        }).BuildServiceProvider();
        Assert.Single(sp.GetServices<IHostedService>());
        var connection = sp.GetRequiredKeyedService<IPulsarConnection>("events");
        Assert.NotNull(connection.GetProducer<StringValue>("orders"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KafkaRoundTripWithNativeKeyBuilderAndTypedValue(bool batch)
    {
        var config = new AdminClientConfig();
        config.Set("test.mock.num.brokers", "1");
        using var admin = new AdminClientBuilder(config).Build();
        var broker = Assert.Single(admin.GetMetadata(TimeSpan.FromSeconds(5)).Brokers);
        var sink = new Sink();
        var serializer = new GoogleProtobufMessageSerializer();
        var key = new KafkaMessageSerializer<string>(new DefaultJsonMessageSerializer());
        await using var sp = new ServiceCollection().AddSingleton(sink).AddMaomiKafka("events", k =>
        {
            k.Client.BootstrapServers = $"{broker.Host}:{broker.Port}";
            k.AddProducer<string, StringValue>(serializer, configureBuilder: b => b.SetKeySerializer(key));
            if (batch)
                k.SubscribeBatch<string, StringValue, Sink>("orders", "logging", serializer, Configure);
            else
                k.Subscribe<string, StringValue, Sink>("orders", "billing", serializer, Configure);

            void Configure(KafkaSubscription<string, StringValue> s)
            {
                s.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
                s.ConfigureBuilder = b => b.SetKeyDeserializer(key);
            }
        }).BuildServiceProvider();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var producer = sp.GetRequiredKeyedService<IKafkaProducer<string, StringValue>>("events");
        var value = new StringValue { Value = "订单" };
        await producer.ProduceAsync("orders", new() { Key = "A", Value = value }, timeout.Token);
        var worker = sp.GetRequiredService<IHostedService>();
        await worker.StartAsync(timeout.Token);
        try
        {
            var result = await sink.Received.Task.WaitAsync(timeout.Token);
            Assert.Equal(("A", value, batch), result);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed record Order(int Id, string Name);

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private sealed class Sink : IKafkaConsumer<string, StringValue>, IKafkaBatchConsumer<string, StringValue>, IPulsarConsumer<StringValue>
    {
        public TaskCompletionSource<(string, StringValue, bool)> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ConsumeAsync(KafkaConsumeContext<string, StringValue> context, CancellationToken cancellationToken)
        {
            Received.TrySetResult((context.Record.Message.Key, context.Record.Message.Value, false));
            return Task.CompletedTask;
        }

        public Task ConsumeAsync(KafkaBatchContext<string, StringValue> context, CancellationToken cancellationToken)
        {
            var message = context.Records[0].Message;
            Received.TrySetResult((message.Key, message.Value, true));
            return Task.CompletedTask;
        }

        public Task ConsumeAsync(PulsarConsumeContext<StringValue> context) => Task.CompletedTask;
    }
}
