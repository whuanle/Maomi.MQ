// <copyright file="PulsarProducer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using DotPulsar;
using DotPulsar.Abstractions;
using Maomi.MQ.Pulsar.Diagnostics;

namespace Maomi.MQ.Pulsar.Producer;

/// <summary>
/// Adds W3C propagation and telemetry to native sends.<br />
/// 发送原生消息时传播 W3C 追踪上下文并记录遥测数据.
/// </summary>
/// <typeparam name="T">Message type encoded by the producer schema.<br />生产者的 Schema 要编码的消息类型.</typeparam>
internal sealed class PulsarProducer<T>(IProducer<T> producer, string topic) : IPulsarProducer<T>, IAsyncDisposable
{
    /// <inheritdoc/>
    public IProducer<T> Native => producer;

    /// <inheritdoc/>
    public async ValueTask<MessageId> SendAsync(T value, MessageMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = PulsarDiagnostics.Start("send", ActivityKind.Producer, topic, Activity.Current?.Context ?? default);
        metadata ??= new MessageMetadata();
        var current = activity ?? Activity.Current;
        if (current?.IdFormat == ActivityIdFormat.W3C && current.Id is { } traceParent)
        {
            metadata["traceparent"] = traceParent;
            if (!string.IsNullOrEmpty(current.TraceStateString))
            {
                metadata["tracestate"] = current.TraceStateString;
            }
        }

        var start = Stopwatch.GetTimestamp();
        var outcome = "success";
        try
        {
            var id = await producer.Send(metadata, value, cancellationToken);
            activity?.SetTag("messaging.message.id", id.ToString());
            return id;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            outcome = "error";
            PulsarDiagnostics.Error(activity, ex);
            throw;
        }
        finally
        {
            PulsarDiagnostics.Record("send", outcome, start);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => producer.DisposeAsync();
}
