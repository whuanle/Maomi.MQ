using Maomi.MQ.Default;
using Yitter.IdGenerator;

namespace Maomi.MQ.UnitTests.Default;

public class DefaultIdProviderTests
{
    [Fact]
    public void NextId_ShouldKeepOriginalWorkerWhenAnotherProviderIsCreated()
    {
        var first = new DefaultIdProvider(5);
        var second = new DefaultIdProvider(6);

        // The six worker bits follow the ten sequence bits.
        Assert.Equal(5L, (first.NextId() >> 10) & 0x3F);
        Assert.Equal(6L, (second.NextId() >> 10) & 0x3F);
    }

    [Fact]
    public void Constructor_ShouldLeaveYitterGlobalGeneratorUntouched()
    {
        var original = YitIdHelper.IdGenInstance;

        var provider = new DefaultIdProvider(7);
        Assert.True(provider.NextId() > 0);

        Assert.Same(original, YitIdHelper.IdGenInstance);
    }

    [Fact]
    public async Task NextId_ShouldShareOneSequenceAcrossConcurrentProvidersForSameWorker()
    {
        var providers = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => new DefaultIdProvider(8))));
        var ids = new long[32_000];

        Parallel.For(0, ids.Length, i => ids[i] = providers[i % providers.Length].NextId());

        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void NextId_ShouldReturnPositiveValue()
    {
        var provider = new DefaultIdProvider(1);
        var id = provider.NextId();

        Assert.True(id > 0);
    }

    [Fact]
    public void NextId_ShouldReturnDifferentValuesAcrossCalls()
    {
        var provider = new DefaultIdProvider(1);

        var id1 = provider.NextId();
        var id2 = provider.NextId();

        Assert.NotEqual(id1, id2);
    }

    [Fact]
    public async Task NextId_ShouldBeUniqueInParallel()
    {
        var provider = new DefaultIdProvider(1);
        var ids = new long[4000];

        await Task.WhenAll(Enumerable.Range(0, ids.Length).Select(i => Task.Run(() => ids[i] = provider.NextId())));

        Assert.Equal(ids.Length, ids.Distinct().Count());
    }
}
