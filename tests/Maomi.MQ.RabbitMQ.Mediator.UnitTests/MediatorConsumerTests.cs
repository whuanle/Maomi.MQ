using Maomi.MQ.EventBus;
using Maomi.MQ.Mediator;
using Mediator;
using Moq;

namespace Maomi.MQ.RabbitMQ.Mediator.UnitTests;

public class MediatorConsumerTests
{
    [Fact]
    public async Task ExecuteAsync_ShouldInvokeMediatorSend_WhenMessageIsCommand()
    {
        // Arrange
        MessageHeader messageHeader = new();
        TestCommand message = new();
        Mock<IEventMiddleware<TestCommand>> eventMiddlewareMock = new();
        Mock<IMediator> mediatorMock = new();
        EventHandlerDelegate<TestCommand>? capturedDelegate = null;

        eventMiddlewareMock
            .Setup(x => x.ExecuteAsync(messageHeader, message, It.IsAny<EventHandlerDelegate<TestCommand>>()))
            .Callback<MessageHeader, TestCommand, EventHandlerDelegate<TestCommand>>((_, _, next) => capturedDelegate = next)
            .Returns(Task.CompletedTask);

        mediatorMock
            .Setup(x => x.Send((object)message, It.IsAny<CancellationToken>()))
            .ReturnsAsync((object?)null);

        MediatorConsumer<TestCommand> consumer = new(eventMiddlewareMock.Object, mediatorMock.Object);

        // Act
        await consumer.ExecuteAsync(messageHeader, message);
        Assert.NotNull(capturedDelegate);
        await capturedDelegate!(messageHeader, message, CancellationToken.None);

        // Assert
        mediatorMock.Verify(x => x.Send((object)message, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldInvokeMediatorPublish_WhenMessageIsNotification()
    {
        // Arrange
        MessageHeader messageHeader = new();
        TestNotification message = new();
        Mock<IEventMiddleware<TestNotification>> eventMiddlewareMock = new();
        Mock<IMediator> mediatorMock = new();
        EventHandlerDelegate<TestNotification>? capturedDelegate = null;

        eventMiddlewareMock
            .Setup(x => x.ExecuteAsync(messageHeader, message, It.IsAny<EventHandlerDelegate<TestNotification>>()))
            .Callback<MessageHeader, TestNotification, EventHandlerDelegate<TestNotification>>((_, _, next) => capturedDelegate = next)
            .Returns(Task.CompletedTask);

        mediatorMock
            .Setup(x => x.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        MediatorConsumer<TestNotification> consumer = new(eventMiddlewareMock.Object, mediatorMock.Object);

        // Act
        await consumer.ExecuteAsync(messageHeader, message);
        Assert.NotNull(capturedDelegate);
        await capturedDelegate!(messageHeader, message, CancellationToken.None);

        // Assert
        mediatorMock.Verify(x => x.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Once);
        mediatorMock.Verify(x => x.Send(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FaildAsync_ShouldCallMiddlewareFaildAsync()
    {
        // Arrange
        MessageHeader messageHeader = new();
        Exception exception = new("test");
        TestCommand message = new();
        Mock<IEventMiddleware<TestCommand>> eventMiddlewareMock = new();
        Mock<IMediator> mediatorMock = new();

        eventMiddlewareMock
            .Setup(x => x.FaildAsync(messageHeader, exception, 2, message))
            .Returns(Task.CompletedTask);

        MediatorConsumer<TestCommand> consumer = new(eventMiddlewareMock.Object, mediatorMock.Object);

        // Act
        await consumer.FaildAsync(messageHeader, exception, 2, message);

        // Assert
        eventMiddlewareMock.Verify(x => x.FaildAsync(messageHeader, exception, 2, message), Times.Once);
    }

    [Fact]
    public async Task FallbackAsync_ShouldCallMiddlewareFallbackAsync()
    {
        // Arrange
        MessageHeader messageHeader = new();
        Exception exception = new("test");
        TestCommand message = new();
        Mock<IEventMiddleware<TestCommand>> eventMiddlewareMock = new();
        Mock<IMediator> mediatorMock = new();

        eventMiddlewareMock
            .Setup(x => x.FallbackAsync(messageHeader, message, exception))
            .ReturnsAsync(ConsumerState.Ack);

        MediatorConsumer<TestCommand> consumer = new(eventMiddlewareMock.Object, mediatorMock.Object);

        // Act
        ConsumerState state = await consumer.FallbackAsync(messageHeader, message, exception);

        // Assert
        Assert.Equal(ConsumerState.Ack, state);
        eventMiddlewareMock.Verify(x => x.FallbackAsync(messageHeader, message, exception), Times.Once);
    }

    public sealed class TestCommand : ICommand
    {
    }

    public sealed class TestNotification : INotification
    {
    }
}
