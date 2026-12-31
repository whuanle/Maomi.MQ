// <copyright file="MediatorConsumer{TCommand}.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.EventBus;
using Mediator;

namespace Maomi.MQ.Mediator;

/// <summary>
/// Mediator queue consumer.<br />
/// Requests and commands are dispatched with <see cref="ISender.Send(object, CancellationToken)"/>,
/// notifications are dispatched with <see cref="IPublisher.Publish(object, CancellationToken)"/>.
/// </summary>
/// <typeparam name="TCommand">Command type.</typeparam>
public class MediatorConsumer<TCommand> : IConsumer<TCommand>
    where TCommand : class, IMessage
{
    private readonly IEventMiddleware<TCommand> _eventMiddleware;
    private readonly IMediator _mediator;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediatorConsumer{TCommand}"/> class.
    /// </summary>
    /// <param name="eventMiddleware">Event middleware.</param>
    /// <param name="mediator">Mediator.</param>
    public MediatorConsumer(IEventMiddleware<TCommand> eventMiddleware, IMediator mediator)
    {
        _eventMiddleware = eventMiddleware;
        _mediator = mediator;
    }

    /// <inheritdoc/>
    public Task ExecuteAsync(MessageHeader messageHeader, TCommand message)
    {
        return _eventMiddleware.ExecuteAsync(messageHeader, message, EventHandlerAsync);
    }

    /// <inheritdoc/>
    public Task FaildAsync(MessageHeader messageHeader, Exception ex, int retryCount, TCommand message)
    {
        return _eventMiddleware.FaildAsync(messageHeader, ex, retryCount, message);
    }

    /// <inheritdoc/>
    public Task<ConsumerState> FallbackAsync(MessageHeader messageHeader, TCommand? message, Exception? ex)
    {
        return _eventMiddleware.FallbackAsync(messageHeader, message, ex);
    }

    private async Task EventHandlerAsync(MessageHeader messageHeader, TCommand message, CancellationToken cancellationToken)
    {
        if (message is INotification notification)
        {
            await _mediator.Publish(notification, cancellationToken);
            return;
        }

        await _mediator.Send(message, cancellationToken);
    }
}
