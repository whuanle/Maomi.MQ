// <copyright file="PulsarRun.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Text.Json;
using DotPulsar;
using Maomi.MQ;

internal sealed class PulsarRun(string scenario, int count, int concurrency, int seed, bool warmup, WorkloadTuning tuning)
{
    private readonly PulsarData _data = new(scenario, count, seed);
    private readonly long[] _sentAt = new long[count];
    private readonly long[] _elapsed = new long[count];
    private readonly int[] _attempts = new int[count];
    private readonly int[] _receipts = new int[count];
    private readonly int[] _versions = new int[count];
    private readonly int[] _busy = new int[count];
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _confirmed, _acknowledged, _unique, _duplicates, _invalid, _orderErrors, _overlaps;
    private int _deliveries, _retryExpected, _requested, _redeliveries, _brokerRedeliveries, _unexpectedRetries;
    private int _active, _peakActive, _peakBacklog, _slow, _skippedEffects, _atPublishEnd;
    private long _bytes, _expectedAmount, _appliedAmount, _started, _lastAck, _sent;
    private long _allocated;
    private double _cpuMs;

    public Task Finished => _finished.Task;
    public int Completed => Volatile.Read(ref _unique);
    public int PeakBrokerBacklog { get; set; }
    public int BrokerSamples { get; set; }

    public bool StartedBy(long timestamp)
    {
        var start = Volatile.Read(ref _started);
        return start != 0 && start <= timestamp;
    }

    public async Task ProduceAsync(IPulsarProducer<byte[]> producer, Task worker, CancellationToken token)
    {
        var pending = new Task<MessageId>[_data.SendWindow];
        int phases = !warmup && tuning.SplitPhases ? 3 : 1;
        int first = 0;
        Volatile.Write(ref _started, Stopwatch.GetTimestamp());
        for (int phase = 1; phase <= phases; phase++)
        {
            int end = phase * count / phases;
            using var pressure = tuning.StartPressure(phase, token);
            // Do not overlap the slow third with either baseline, including any required redeliveries.
            while (first < end || (phase < phases && Completed < end))
            {
                token.ThrowIfCancellationRequested();
                if (worker.IsCompleted)
                {
                    await worker;
                    throw new InvalidOperationException("Pulsar consumer stopped prematurely.");
                }
                if (_finished.Task.IsFaulted) await _finished.Task;
                if (first == end)
                {
                    await Task.Delay(2, token);
                    continue;
                }

                int length = Math.Min(pending.Length, end - first);
                for (int i = 0; i < length; i++)
                {
                    int id = first + i;
                    Volatile.Write(ref _sentAt[id], Stopwatch.GetTimestamp());
                    var item = _data.Create(id);
                    byte[] body = JsonSerializer.SerializeToUtf8Bytes(item, JsonSerializerOptions.Web);
                    _bytes += body.Length;
                    _expectedAmount += item.AmountCents;
                    if (_data.ShouldRetry(id)) _retryExpected++;
                    var metadata = new MessageMetadata { Key = item.EntityId };
                    if (warmup) metadata["warmup"] = "1";
                    _peakBacklog = Math.Max(_peakBacklog, id + 1 - Volatile.Read(ref _unique));
                    pending[i] = producer.SendAsync(body, metadata, token).AsTask();
                }

                await Task.WhenAll(length == pending.Length ? pending : pending[..length]);
                _confirmed += length;
                first += length;
            }
        }

        _sent = Stopwatch.GetTimestamp();
        _atPublishEnd = count - Volatile.Read(ref _unique);
    }

    public async Task HandleAsync(PulsarConsumeContext<byte[]> context)
    {
        int current = Interlocked.Increment(ref _active);
        int prior;
        while ((prior = Volatile.Read(ref _peakActive)) < current &&
               Interlocked.CompareExchange(ref _peakActive, current, prior) != prior) { }

        try
        {
            Interlocked.Increment(ref _deliveries);
            var message = context.Message;
            if (message.RedeliveryCount > 0) Interlocked.Increment(ref _brokerRedeliveries);
            var item = JsonSerializer.Deserialize<PulsarData.Event>(message.Value(), JsonSerializerOptions.Web);
            if (item == null || !_data.Valid(item, message.Key))
            {
                Interlocked.Increment(ref _invalid);
                throw new InvalidDataException("Pulsar JSON, routing key or invoice total failed validation.");
            }

            int id = item.Id;
            int attempts = Interlocked.Increment(ref _attempts[id]);
            if (attempts > 1)
            {
                Interlocked.Increment(ref _redeliveries);
                if (attempts != 2 || !_data.ShouldRetry(id)) Interlocked.Increment(ref _unexpectedRetries);
            }

            var (entity, version) = _data.Route(id);
            if (!_data.Jobs && Interlocked.Increment(ref _busy[entity]) != 1)
                Interlocked.Increment(ref _overlaps);

            try
            {
                if (!_data.Jobs && Interlocked.Exchange(ref _versions[entity], version) != version - 1)
                    Interlocked.Increment(ref _orderErrors);

                if (!warmup && tuning.PhaseMs > 0 && WorkloadTuning.InMiddle(id, count))
                    await Task.Delay(tuning.PhaseMs, context.CancellationToken);

                if (attempts == 1 && _data.IsSlow(id))
                {
                    Interlocked.Increment(ref _slow);
                    await Task.Delay(10, context.CancellationToken);
                }

                // A simulated business commit precedes the injected failure. The second delivery must not charge twice.
                if (Interlocked.CompareExchange(ref _receipts[id], item.AmountCents, 0) == 0)
                    Interlocked.Add(ref _appliedAmount, item.AmountCents);
                else
                    Interlocked.Increment(ref _skippedEffects);

                if (attempts == 1 && _data.ShouldRetry(id))
                {
                    Interlocked.Increment(ref _requested);
                    await context.RedeliverAsync();
                    return;
                }

                await context.AcknowledgeAsync();
                Interlocked.Increment(ref _acknowledged);
                long now = Stopwatch.GetTimestamp();
                long ticks = Math.Max(1, now - Volatile.Read(ref _sentAt[id]));
                if (Interlocked.CompareExchange(ref _elapsed[id], ticks, 0) != 0)
                {
                    Interlocked.Increment(ref _duplicates);
                    return;
                }

                if (Interlocked.Increment(ref _unique) == count)
                {
                    _lastAck = now;
                    _finished.TrySetResult();
                }
            }
            finally
            {
                if (!_data.Jobs) Interlocked.Decrement(ref _busy[entity]);
            }
        }
        catch (Exception error)
        {
            _finished.TrySetException(error);
            throw;
        }
        finally { Interlocked.Decrement(ref _active); }
    }

    public void StopMeasurement(long allocated, double cpuMs)
    {
        _allocated = allocated;
        _cpuMs = cpuMs;
        if (_lastAck == 0) _lastAck = Stopwatch.GetTimestamp();
    }

    public object Report(int warmupCount, long brokerBacklog, long unackedMessages)
    {
        var ticks = _elapsed.Where(x => x > 0).ToArray();
        Array.Sort(ticks);
        double? Percentile(double fraction) => ticks.Length == 0 ? null :
            1000d * ticks[(int)Math.Ceiling(fraction * ticks.Length) - 1] / Stopwatch.Frequency;
        long stop = Math.Max(_sent, _lastAck);
        double seconds = Stopwatch.GetElapsedTime(_started, stop).TotalSeconds;
        int missing = count - _unique;
        int effects = _receipts.Count(x => x != 0);
        int orderErrors = _orderErrors + _overlaps;
        bool passed = _confirmed == count && missing == 0 && _acknowledged == count && _duplicates == 0 &&
            _invalid == 0 && orderErrors == 0 && effects == count && _expectedAmount == _appliedAmount &&
            _redeliveries == _retryExpected && _requested == _retryExpected && _unexpectedRetries == 0 &&
            _deliveries == count + _retryExpected && _skippedEffects == _retryExpected &&
            brokerBacklog == 0 && unackedMessages == 0;

        return new
        {
            passed, scenario, count, concurrency, seed, warmupCount, seconds,
            tuning.Adaptive, tuning.IntervalMs, tuning.TargetMs, tuning.PhaseMs,
            tuning.Feedback, tuning.CpuWorkers, samples = tuning.Samples(_started),
            adjustments = tuning.Adjustments(_started),
            phases = tuning.Phases(_started, _sentAt, _elapsed),
            provider = "pulsar", subscriptionType = _data.Jobs ? "Shared" : "KeyShared",
            messagesPerSecond = seconds > 0 ? _unique / seconds : 0,
            p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
            sendSeconds = Stopwatch.GetElapsedTime(_started, _sent).TotalSeconds,
            catchUpMs = Stopwatch.GetElapsedTime(_sent, stop).TotalMilliseconds,
            peakBacklog = _peakBacklog, backlogAtPublishEnd = _atPublishEnd,
            peakBrokerBacklog = PeakBrokerBacklog, brokerSamples = BrokerSamples, brokerBacklog, unackedMessages,
            allocatedBytes = _allocated, bytesPerMessage = (double)_allocated / count,
            payloadBytesPerMessage = (double)_bytes / count, cpuMs = _cpuMs, cpuCores = _cpuMs / (1000 * seconds),
            confirmed = _confirmed, acknowledged = _acknowledged, unique = _unique, missing,
            duplicates = _duplicates, orderErrors, sameKeyOverlaps = _overlaps, invalid = _invalid,
            deliveries = _deliveries, redeliveries = _redeliveries, brokerReportedRedeliveries = _brokerRedeliveries,
            expectedRedeliveries = _retryExpected, requestedRedeliveries = _requested, unexpectedRedeliveries = _unexpectedRetries,
            effects, idempotentSkips = _skippedEffects, appliedCents = _appliedAmount, expectedCents = _expectedAmount,
            slowJobs = _slow, peakHandlers = _peakActive, sendWindow = _data.SendWindow, entities = _data.Entities,
            hotKeys = _data.HotKeys, hotMessages = _data.HotMessages,
        };
    }
}
