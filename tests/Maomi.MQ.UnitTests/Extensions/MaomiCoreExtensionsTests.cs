using Maomi.MQ;
using Maomi.MQ.Default;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.UnitTests.Extensions;

public class MaomiCoreExtensionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    public void RepeatedRegistrationRetainsExplicitWorkerAndRejectsConflicts(int id)
    {
        var services = new ServiceCollection();
        services.AddMaomiMQCore(null).AddMaomiMQCore((ushort)id).AddMaomiMQCore(null);
        Assert.Throws<InvalidOperationException>(() => services.AddMaomiMQCore((ushort)(63 - id)));

        using var provider = services.BuildServiceProvider();
        var generator = Assert.Single(provider.GetServices<IIdProvider>());
        Assert.Equal((long)id, (generator.NextId() >> 10) & 63);
    }

    [Fact]
    public void CoreRegistrationPreservesCustomRetryAndIdProviders()
    {
        var ids = Moq.Mock.Of<IIdProvider>();
        var retries = Moq.Mock.Of<IRetryPolicyFactory>();
        var services = new ServiceCollection();
        services.AddSingleton(ids).AddSingleton(retries).AddMaomiMQCore(null);
        using var provider = services.BuildServiceProvider();
        Assert.Same(ids, Assert.Single(provider.GetServices<IIdProvider>()));
        Assert.Same(retries, Assert.Single(provider.GetServices<IRetryPolicyFactory>()));
    }

    [Fact]
    public void AddMaomiMQCore_ShouldRejectWorkerOutsideSixBitRange()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddMaomiMQCore(64));
        Assert.Empty(services);
    }

    [Fact]
    public void AddMaomiMQCore_WithWorkId_ShouldRegisterCoreServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddMaomiMQCore(5);

        using var provider = services.BuildServiceProvider();

        Assert.IsType<DefaultRetryPolicyFactory>(provider.GetRequiredService<IRetryPolicyFactory>());
        Assert.IsType<DefaultIdProvider>(provider.GetRequiredService<IIdProvider>());
    }

    [Fact]
    public void AddMaomiMQCore_WithNullWorkId_ShouldStillRegisterIdProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddMaomiMQCore(null);

        using var provider = services.BuildServiceProvider();
        var idProvider = provider.GetRequiredService<IIdProvider>();

        Assert.True(idProvider.NextId() > 0);
    }
}
