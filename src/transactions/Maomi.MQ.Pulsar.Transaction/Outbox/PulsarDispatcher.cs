// <copyright file="PulsarDispatcher.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Text.Json;
using Maomi.MQ.Pulsar.Diagnostics;
using Maomi.MQ.Pulsar.Transaction.Database;
using Maomi.MQ.Pulsar.Transaction.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// Leases one durable send at a time and waits for the broker receipt outside the SQL transaction.<br />
/// 每次租用一条消息，在数据库事务外等待 Broker 回执.
/// </summary>
internal sealed class PulsarDispatcher(
    PulsarSession session,
    PulsarStore store,
    RouteTable routes,
    PulsarTransactionOptions options,
    ILogger<PulsarDispatcher>? logger = null) : IPulsarOutboxDispatcher
{
    /// <inheritdoc/>
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await session.OpenAsync(cancellationToken);
        await store.EnsureAsync(connection, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> ReplayAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        await using var connection = await session.OpenAsync(cancellationToken);
        return await store.ReplayAsync(connection, eventId.ToString("N"), Now(), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> CleanupAsync(DateTimeOffset before, int take = 500, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(before, DateTimeOffset.UtcNow);
        await using var connection = await session.OpenAsync(cancellationToken);
        return await store.CleanupAsync(connection, before.ToUnixTimeMilliseconds(), take, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> DispatchOnceAsync(CancellationToken cancellationToken = default)
    {
        var lease = Guid.NewGuid().ToString("N");
        OutboxRow? row;
        await using (var claim = await session.OpenAsync(cancellationToken))
        {
            var now = Now();
            row = await store.ClaimAsync(claim, lease, now, now + (long)options.LeaseDuration.TotalMilliseconds, cancellationToken);
        }

        if (row == null)
        {
            return false;
        }

        string brokerId;
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(row.Body);
            if (envelope?.Metadata?.EventId?.ToString("N") != row.Id)
            {
                throw new InvalidDataException("The stored event ID does not match its outbox row.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.SendTimeout);
            ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, isRemote: true, out var parent);
            using var span = PulsarDiagnostics.Start("outbox.dispatch", ActivityKind.Internal, envelope.Topic, parent);
            span?.SetTag("maomi.mq.event.id", row.Id);
            try
            {
                var receipt = await routes.Get(row.Route).PublishAsync(envelope, timeout.Token);
                brokerId = receipt.ToString();
            }
            catch (Exception ex)
            {
                PulsarDiagnostics.Error(span, ex);
                throw;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var attempt = row.Attempts + 1;
            long? retryAt = attempt < options.MaxAttempts ? Now() + RetryMilliseconds(attempt) : null;
            await using var failure = await session.OpenAsync(cancellationToken);
            var saved = await store.FailAsync(failure, row.Id, lease, ex.GetType().Name, retryAt, cancellationToken);
            PulsarTransactionMetrics.Sent(!saved ? "lease_lost" : retryAt.HasValue ? "retry" : "exhausted");
            logger?.LogError(ex, "Pulsar outbox {EventId} on {Route} failed on attempt {Attempt}. Next retry (Unix ms): {RetryAt}, lease matched: {Matched}", row.Id, row.Route, attempt, retryAt, saved);
            return true;
        }

        // A lost receipt write leaves the lease recoverable. Never mark a successful send as a terminal failure.
        // 回执落库失败时保留租约供后续恢复，避免将已发送的消息误标为终止失败.
        await using var completion = await session.OpenAsync(cancellationToken);
        var completed = await store.CompleteAsync(completion, row.Id, lease, brokerId, Now(), cancellationToken);
        PulsarTransactionMetrics.Sent(completed ? "published" : "lease_lost");
        if (!completed)
        {
            logger?.LogWarning("Pulsar outbox lease changed before storing receipt for {EventId}", row.Id);
        }

        return true;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private long RetryMilliseconds(int attempt) =>
        (long)Math.Min(options.MaxRetryDelay.TotalMilliseconds, options.RetryDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 31)));
}
