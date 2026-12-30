using Maomi.MQ.Models;

namespace Maomi.MQ.RabbitMQ.UnitTests.Models;

public class MqOptionsBuilderTests
{
    [Fact]
    public void Defaults_ShouldBeReasonable()
    {
        var builder = new MqOptionsBuilder();

        Assert.False(string.IsNullOrWhiteSpace(builder.AppName));
        Assert.InRange(builder.WorkId, 0, 63);
        Assert.Equal(builder.WorkId, new MqOptionsBuilder().WorkId);
        Assert.Equal(builder.WorkId, new MqOptions().WorkId);
        Assert.True(builder.AutoQueueDeclare);
        Assert.Null(builder.MessageSerializers);
    }
}
