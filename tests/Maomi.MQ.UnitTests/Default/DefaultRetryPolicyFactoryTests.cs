using Maomi.MQ.Default;
using Microsoft.Extensions.Logging;
using Moq;

namespace Maomi.MQ.UnitTests.Default;

public class DefaultRetryPolicyFactoryTests
{
    [Fact]
    public async Task ConcurrentRequestsShareTheCachedTaskOnlyWithinOneQueueAndFactory()
    {
        var logger = Mock.Of<ILogger<DefaultRetryPolicyFactory>>();
        var factory = new DefaultRetryPolicyFactory(logger);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 32).Select(async id =>
        {
            await start.Task;
            return factory.CreatePolicy("orders", id.ToString());
        }).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(requests);
        Assert.All(results, task => Assert.Same(results[0], task));
        Assert.NotSame(await results[0], await factory.CreatePolicy("Orders", "0"));
        Assert.NotSame(await results[0], await new DefaultRetryPolicyFactory(logger).CreatePolicy("orders", "0"));
    }

    [Fact]
    public async Task FailureBuildingAPolicyDoesNotPoisonTheQueueCache()
    {
        var factory = new FailOnceFactory();
        await Assert.ThrowsAsync<IOException>(() => factory.CreatePolicy("orders", "1"));
        var recovered = await factory.CreatePolicy("orders", "2");
        Assert.Same(recovered, await factory.CreatePolicy("orders", "3"));
        Assert.Equal(2, factory.Attempts);
    }

    private sealed class FailOnceFactory() : DefaultRetryPolicyFactory(Mock.Of<ILogger<DefaultRetryPolicyFactory>>())
    {
        public int Attempts { get; private set; }

        protected override Paramore.Fences.Retry.AsyncRetryPolicy CreateRetryPolicy(string queue)
            => ++Attempts == 1 ? throw new IOException() : base.CreateRetryPolicy(queue);
    }

    [Fact]
    public async Task CreatePolicy_SameQueue_ShouldReusePolicyInstance()
    {
        var logger = new Mock<ILogger<DefaultRetryPolicyFactory>>();
        var factory = new DefaultRetryPolicyFactory(logger.Object);

        var p1 = await factory.CreatePolicy("queue-a", "1");
        var p2 = await factory.CreatePolicy("queue-a", "2");

        Assert.Same(p1, p2);
    }

    [Fact]
    public async Task CreatePolicy_DifferentQueue_ShouldCreateDifferentPolicyInstance()
    {
        var logger = new Mock<ILogger<DefaultRetryPolicyFactory>>();
        var factory = new DefaultRetryPolicyFactory(logger.Object);

        var p1 = await factory.CreatePolicy("queue-a", "1");
        var p2 = await factory.CreatePolicy("queue-b", "1");

        Assert.NotSame(p1, p2);
    }

    [Fact]
    public async Task Policy_ShouldRetryThreeTimesThenSucceed()
    {
        var logger = new Mock<ILogger<DefaultRetryPolicyFactory>>();
        var factory = new DefaultRetryPolicyFactory(logger.Object);
        var policy = await factory.CreatePolicy("queue-a", "1");
        var count = 0;

        await policy.ExecuteAsync(() =>
        {
            count++;
            if (count < 4)
            {
                throw new InvalidOperationException("retry");
            }

            return Task.CompletedTask;
        });

        Assert.Equal(4, count);
    }

    [Fact]
    public async Task FaildAsync_ShouldCompleteWithoutThrowing()
    {
        var logger = new Mock<ILogger<DefaultRetryPolicyFactory>>();
        var factory = new DefaultRetryPolicyFactory(logger.Object);

        await factory.FaildAsync("q", new Exception("x"), TimeSpan.FromSeconds(1), 2, new Paramore.Fences.Context());
    }
}
