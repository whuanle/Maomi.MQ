using Maomi.MQ.Transaction.Default;
using Maomi.MQ.Transaction.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.Transaction.UnitTests;

public class TransactionOptionsTests
{
    [Fact]
    public void CustomTableNamesRetainPollingAndRetryDefaults()
    {
        var publisher = new MQPublisherTransactionOptions { TableName = "orders_out" };
        var consumer = new MQConsumerTransactionOptions { TableName = "orders_in" };
        Assert.Equal(5, publisher.MaxRetry);
        Assert.Equal(20, publisher.MaxFetchCountPerLoop);
        Assert.Equal(1, publisher.DispatchConcurrency);
        Assert.Equal(8, publisher.ConfirmBatchSize);
        Assert.Equal(TimeSpan.FromSeconds(1), publisher.ScanDbInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), publisher.LockTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), consumer.ProcessingTimeout);
        using var services = new ServiceCollection().BuildServiceProvider();
        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 29 }, Enumerable.Range(1, 6)
            .Select(i => publisher.RetryInterval(services, "orders", default, i).TotalSeconds));
    }

    [Theory]
    [InlineData("DispatchConcurrency")]
    [InlineData("ConfirmBatchSize")]
    [InlineData("Connection")]
    [InlineData("TableName")]
    [InlineData("NodeId")]
    [InlineData("ScanDbInterval")]
    [InlineData("MaxFetchCountPerLoop")]
    public void InvalidOptionsFailDuringRegistration(string setting)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMaomiMQTransaction(o =>
        {
            o.ProviderName = "mysql";
            if (setting != "Connection") o.Connection = _ => throw new NotSupportedException();
            if (setting == "DispatchConcurrency") o.Publisher = new() { DispatchConcurrency = 0 };
            if (setting == "ConfirmBatchSize") o.Publisher = new() { ConfirmBatchSize = 129 };
            if (setting == "NodeId") o.NodeId = new string('x', 96);
            if (setting == "TableName") o.Publisher = new() { TableName = o.Consumer.TableName };
            if (setting == "ScanDbInterval") o.Publisher = new() { ScanDbInterval = TimeSpan.Zero };
            if (setting == "MaxFetchCountPerLoop") o.Publisher = new() { MaxFetchCountPerLoop = 0 };
        }));
        Assert.Contains(setting, error.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    public void RejectUnusableIdsBeforeRegistration(string id)
    {
        Assert.Throws<InvalidOperationException>(() => MessageIdConverter.ParseRequired(id, "test"));
    }
}
