using Maomi.MQ.Consumer;
using Maomi.MQ.EventBus;
using Maomi.MQ.Mediator;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Maomi.MQ.RabbitMQ.Mediator.UnitTests;

public class MediatorTypeFilterTests
{
    [Fact]
    public void Constructor_ShouldThrow_WhenEventMiddlewareIsInvalid()
    {
        // Arrange
        Type invalidMiddleware = typeof(string);

        // Act
        TypeLoadException exception = Assert.Throws<TypeLoadException>(() => new MediatorTypeFilter(eventMiddleware: invalidMiddleware));

        // Assert
        Assert.Contains("is not a valid event middleware", exception.Message);
    }

    [Fact]
    public void Filter_ShouldRegisterConsumerAndMiddleware_WhenTypeIsValid()
    {
        // Arrange
        ServiceCollection services = new();
        MediatorTypeFilter filter = new();

        // Act
        filter.Filter(services, typeof(ValidCommand));

        // Assert
        Assert.Contains(services, x => x.ServiceType == typeof(IConsumer<ValidCommand>));
        Assert.Contains(services, x => x.ServiceType == typeof(IEventMiddleware<ValidCommand>));
    }

    [Fact]
    public void Filter_ShouldRegisterConsumer_WhenTypeIsNotification()
    {
        // Arrange
        ServiceCollection services = new();
        MediatorTypeFilter filter = new();

        // Act
        filter.Filter(services, typeof(ValidNotification));

        // Assert
        Assert.Contains(services, x => x.ServiceType == typeof(IConsumer<ValidNotification>));
        Assert.Contains(services, x => x.ServiceType == typeof(IEventMiddleware<ValidNotification>));
    }

    [Fact]
    public void Filter_ShouldUseInterceptorOverrideOptions()
    {
        // Arrange
        ServiceCollection services = new();
        ConsumerInterceptor interceptor = (options, _) =>
        {
            ConsumerOptions overridden = new()
            {
                Queue = options.Queue + "-override",
            };

            return (true, overridden);
        };

        MediatorTypeFilter filter = new(interceptor);

        // Act
        filter.Filter(services, typeof(ValidCommand));
        IReadOnlyCollection<ConsumerType> consumers = filter.Build(services).ToList();

        // Assert
        ConsumerType consumerType = Assert.Single(consumers);
        Assert.Equal("mediator-queue-override", consumerType.Queue);
    }

    [Fact]
    public void Filter_ShouldIgnoreType_WhenNoAttribute()
    {
        // Arrange
        ServiceCollection services = new();
        MediatorTypeFilter filter = new();

        // Act
        filter.Filter(services, typeof(NoConsumerAttributeCommand));

        // Assert
        Assert.Empty(services);
        Assert.Empty(filter.Build(services));
    }

    [Fact]
    public void Filter_ShouldThrow_WhenQueueDuplicated()
    {
        // Arrange
        ServiceCollection services = new();
        MediatorTypeFilter filter = new();

        // Act
        filter.Filter(services, typeof(ValidCommand));

        // Assert
        Assert.Throws<ArgumentException>(() => filter.Filter(services, typeof(AnotherValidCommand)));
    }

    [Fact]
    public void Build_ShouldReturnAllRegisteredConsumers()
    {
        // Arrange
        ServiceCollection services = new();
        MediatorTypeFilter filter = new();

        // Act
        filter.Filter(services, typeof(ValidCommand));
        filter.Filter(services, typeof(UniqueCommand));
        IReadOnlyCollection<ConsumerType> consumers = filter.Build(services).ToList();

        // Assert
        Assert.Equal(2, consumers.Count);
        Assert.Contains(consumers, x => x.Queue == "mediator-queue");
        Assert.Contains(consumers, x => x.Queue == "mediator-queue-2");
    }

    [MediatorConsumer("mediator-queue")]
    private sealed class ValidCommand : ICommand
    {
    }

    [MediatorConsumer("mediator-queue")]
    private sealed class AnotherValidCommand : ICommand
    {
    }

    [MediatorConsumer("mediator-queue-2")]
    private sealed class UniqueCommand : ICommand
    {
    }

    [MediatorConsumer("mediator-queue-3")]
    private sealed class ValidNotification : INotification
    {
    }

    private sealed class NoConsumerAttributeCommand : ICommand
    {
    }
}
