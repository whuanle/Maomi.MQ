// <copyright file="KafkaRun.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Confluent.Kafka;
using Maomi.MQ;

internal sealed class KafkaRun(KafkaSettings s) : IKafkaBatchConsumer<string, byte[]>
{
    private readonly KafkaData data = new(s.Scenario, s.Seed);
    private readonly long[] sentAt = new long[s.Count + s.Warmup];
    private readonly long[] latency = new long[s.Count + s.Warmup];
    private readonly ulong[] fingerprints = new ulong[s.Count + s.Warmup];
    private readonly int[] previousByPartition = Enumerable.Repeat(-1, s.Partitions).ToArray();
    private readonly long[] nextOffset = new long[s.Partitions];
    private readonly int[] partitionCount = new int[s.Partitions];
    private readonly long[] partitionBytes = new long[s.Partitions];
    private readonly Dictionary<string, int> previousSent = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> previousReceived = new(StringComparer.Ordinal);
    private readonly int[] predecessor = s.Scenario == "cdc" ? new int[s.Count + s.Warmup] : [];
    private readonly Dictionary<string, PayloadStats> categories = new();
    private readonly int[] sizes = new int[s.Count];
    private int completed, invalid, duplicates, orderErrors, batches, largeSingles, peakBacklog, maxBatch;
    private int confirmed, inFlight, peakHandlers;
    private long payloadBytes, txBytes, statsSamples, generationTicks;

    public void ObserveProducer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("tx_bytes", out var bytes) && !root.TryGetProperty("txbytes", out bytes)) return;
        Interlocked.Exchange(ref txBytes, bytes.GetInt64());
        Interlocked.Increment(ref statsSamples);
    }

    // Include the null marker separately: a Kafka tombstone and a zero-length value are different.
    private static ulong Fingerprint(byte[]? body)
    {
        if (body == null) return 0;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(body, hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash) | 1UL;
    }

    public async Task ConsumeAsync(KafkaBatchContext<string, byte[]> batch, CancellationToken token)
    {
        var active = Interlocked.Increment(ref inFlight);
        try
        {
            var partition = batch.Record.Partition.Value;
            var records = batch.Records;
            var bytes = 0L;
            var measured = false;
            if (s.SinkMs > 0) await Task.Delay(s.SinkMs, token);
            if (s.Tuning.PhaseMs > 0)
            {
                // The producer waits for the previous third to finish before sending the next.
                var firstId = BinaryPrimitives.ReadInt32LittleEndian(records[0].Message.Headers.GetLastBytes("sequence"));
                if (WorkloadTuning.InMiddle(firstId - s.Warmup, s.Count))
                    await Task.Delay(s.Tuning.PhaseMs, token);
            }
            foreach (var record in records)
            {
                var m = record.Message;
                var id = BinaryPrimitives.ReadInt32LittleEndian(m.Headers.GetLastBytes("sequence"));
                var length = m.Value?.Length ?? 0;
                bytes += length;
                if (id >= s.Warmup)
                {
                    measured = true;
                    partitionCount[partition]++;
                    partitionBytes[partition] += length;
                }
                if (record.Partition.Value != partition || id <= previousByPartition[partition])
                    Interlocked.Increment(ref orderErrors);
                previousByPartition[partition] = id;

                if ((uint)id >= latency.Length) throw new InvalidDataException("Invalid sequence.");
                if (Fingerprint(m.Value) != fingerprints[id] || !data.Validate(id, m.Key, m.Value))
                    Interlocked.Increment(ref invalid);
                if (predecessor.Length > 0)
                {
                    // Cross-check the previous event actually processed for this exact primary key.
                    if (!previousReceived.TryUpdate(m.Key, id, predecessor[id]) &&
                        !(predecessor[id] == -1 && previousReceived.TryAdd(m.Key, id)))
                        Interlocked.Increment(ref orderErrors);
                }
                var elapsed = Math.Max(1, Stopwatch.GetTimestamp() - sentAt[id]);
                if (Interlocked.CompareExchange(ref latency[id], elapsed, 0) != 0)
                    Interlocked.Increment(ref duplicates);
                else
                    Interlocked.Increment(ref completed);
            }
            if (records.Count > s.Batch || (bytes > s.BatchBytes && records.Count != 1))
                Interlocked.Increment(ref invalid);
            if (measured)
            {
                Interlocked.Increment(ref batches);
                if (bytes > s.BatchBytes) Interlocked.Increment(ref largeSingles);
                RecordMax(ref maxBatch, records.Count);
                RecordMax(ref peakHandlers, active);
            }
        }
        finally { Interlocked.Decrement(ref inFlight); }
    }

    private static void RecordMax(ref int slot, int value)
    {
        int old;
        while ((old = Volatile.Read(ref slot)) < value &&
               Interlocked.CompareExchange(ref slot, value, old) != old) { }
    }

    public async Task<object> Execute(string topic, IKafkaProducer<string, byte[]> producer,
        Confluent.Kafka.IConsumer<Ignore, Ignore> probe, Task consumer, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        var partitions = Enumerable.Range(0, s.Partitions).Select(i => new TopicPartition(topic, i)).ToArray();

        async Task Check()
        {
            ct.ThrowIfCancellationRequested();
            if (!consumer.IsCompleted) return;
            await consumer;
            throw new InvalidOperationException("Consumer exited before the group caught up.");
        }

        async Task Send(int first, int end)
        {
            var window = new List<Message<string, byte[]>>(s.Window);
            var id = first;
            while (id < end)
            {
                await Check();
                var generationStart = Stopwatch.GetTimestamp();
                long windowBytes = 0;
                while (id < end && window.Count < s.Window && windowBytes < s.WindowBytes)
                {
                    var (key, body) = data.Create(id);
                    fingerprints[id] = Fingerprint(body);
                    if (predecessor.Length > 0)
                    {
                        predecessor[id] = previousSent.GetValueOrDefault(key, -1);
                        previousSent[key] = id;
                    }
                    var sequence = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(sequence, id);
                    window.Add(new Message<string, byte[]>
                    {
                        Key = key, Value = body!,
                        Headers = new Headers { { "sequence", sequence } },
                    });
                    var length = body?.Length ?? 0;
                    windowBytes += length;
                    if (first != 0)
                    {
                        sizes[id - s.Warmup] = length;
                        var kind = data.Category(id);
                        if (!categories.TryGetValue(kind, out var stats)) categories[kind] = stats = new();
                        stats.Append(length);
                        payloadBytes += length;
                    }
                    sentAt[id++] = Stopwatch.GetTimestamp();
                }
                generationTicks += Stopwatch.GetTimestamp() - generationStart;
                var deliveries = await producer.ProduceBatchAsync(topic, window, s.Window, ct);
                if (deliveries.Length != window.Count) throw new InvalidDataException("Missing delivery report.");
                foreach (var delivery in deliveries)
                {
                    var p = delivery.Partition.Value;
                    if (delivery.Status != PersistenceStatus.Persisted || delivery.Offset.Value != nextOffset[p]++)
                        throw new InvalidDataException("Unexpected producer offset or delivery state.");
                }
                confirmed += deliveries.Length;
                peakBacklog = Math.Max(peakBacklog, confirmed - Volatile.Read(ref completed));
                window.Clear();
            }
        }

        async Task Drain()
        {
            while (true)
            {
                await Check();
                if (Volatile.Read(ref completed) == confirmed)
                {
                    try
                    {
                        var offsets = probe.Committed(partitions, TimeSpan.FromSeconds(5));
                        if (offsets.Count == s.Partitions && offsets.All(p =>
                            nextOffset[p.Partition.Value] == 0 ? p.Offset == Offset.Unset :
                            p.Offset.Value == nextOffset[p.Partition.Value])) return;
                    }
                    catch (KafkaException e) when (e.Error.Code is ErrorCode.GroupLoadInProgress
                        or ErrorCode.GroupCoordinatorNotAvailable or ErrorCode.NotCoordinatorForGroup) { }
                }
                await Task.Delay(50, ct);
            }
        }

        async Task<long> WireBytes()
        {
            var target = Interlocked.Read(ref statsSamples) + 2;
            var until = Environment.TickCount64 + 5000;
            while (Interlocked.Read(ref statsSamples) < target)
            {
                if (Environment.TickCount64 >= until) throw new TimeoutException("Missing producer statistics.");
                await Check();
                await Task.Delay(30, ct);
            }
            return Interlocked.Read(ref txBytes);
        }

        await Send(0, s.Warmup);
        Console.Error.WriteLine($"Warmup sent {confirmed}, processed {completed}, producer samples {statsSamples}.");
        await Drain();
        var beforeWire = await WireBytes();
        generationTicks = peakBacklog = 0;
        process.Refresh();
        var beforeCpu = process.TotalProcessorTime;
        var beforeBytes = GC.GetTotalAllocatedBytes(true);
        var beforeGen2 = GC.CollectionCount(2);
        var start = Stopwatch.GetTimestamp();
        if (!s.Tuning.SplitPhases)
        {
            await Send(s.Warmup, sentAt.Length);
        }
        else
        {
            for (int phase = 1; phase <= 3; phase++)
            {
                int end = s.Warmup + phase * s.Count / 3;
                using var pressure = s.Tuning.StartPressure(phase, ct);
                await Send(confirmed, end);
                while (phase < 3 && Volatile.Read(ref completed) < end)
                {
                    await Check();
                    await Task.Delay(2, ct);
                }
            }
        }
        var sendSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var backlogAtPublishEnd = Math.Max(0, confirmed - Volatile.Read(ref completed));
        while (Volatile.Read(ref completed) < confirmed)
        {
            await Check();
            await Task.Delay(5, ct);
        }
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var allocatedBytes = GC.GetTotalAllocatedBytes(true) - beforeBytes;
        var gen2 = GC.CollectionCount(2) - beforeGen2;
        process.Refresh();
        var cpuMs = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
        var peakWorkingSet = process.PeakWorkingSet64;
        await Drain();
        var committedSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var producerWireBytes = await WireBytes() - beforeWire;

        // Keep payload sizes associated with latencies until the per-size summaries are computed.
        var measured = latency.AsSpan(s.Warmup).ToArray();
        int[] bounds = [0, 1024, 16384, 131072, 524288, int.MaxValue];
        var bySize = bounds.Select((upper, i) =>
        {
            int lower = i == 0 ? -1 : bounds[i - 1];
            var values = measured.Where((_, j) => sizes[j] > lower && sizes[j] <= upper).Order().ToArray();
            return new { lowerExclusive = lower, upperInclusive = upper, count = values.Length,
                p99Ms = values.Length == 0 ? (double?)null : Milliseconds(values, .99) };
        }).Where(r => r.count > 0).ToArray();
        Array.Sort(measured);
        Array.Sort(sizes);
        var missing = s.Count - (completed - s.Warmup);
        return new
        {
            s.Scenario, s.Count, s.Seed, s.Concurrency, s.Partitions, s.Replicas, s.Warmup,
            s.Tuning.Adaptive, s.Tuning.IntervalMs, s.Tuning.TargetMs, s.Tuning.PhaseMs,
            s.Tuning.Feedback, s.Tuning.CpuWorkers, samples = s.Tuning.Samples(start),
            adjustments = s.Tuning.Adjustments(start),
            phases = s.Tuning.Phases(start, sentAt, latency, s.Warmup),
            s.Batch, s.BatchBytes, s.Window, s.WindowBytes, s.Prefetch, s.SinkMs, s.FetchBackoffMs,
            compression = s.Compression.ToString(), topic, runtime = Environment.Version.ToString(),
            passed = missing == 0 && duplicates == 0 && invalid == 0 && orderErrors == 0 && producerWireBytes > 0,
            confirmed = confirmed - s.Warmup, unique = completed - s.Warmup,
            missing, duplicates, invalid, orderErrors, batches, maxBatch, largeSingles, peakHandlers,
            peakBacklog, backlogAtPublishEnd, catchUpMs = 1000 * (seconds - sendSeconds),
            seconds, sendSeconds, committedSeconds, messagesPerSecond = s.Count / seconds,
            generationMs = generationTicks * 1000d / Stopwatch.Frequency,
            payloadBytes, payloadBytesPerMessage = payloadBytes / (double)s.Count, maxPayloadBytes = sizes[^1],
            payloadP99Bytes = sizes[(int)Math.Ceiling(s.Count * .99) - 1], producerWireBytes,
            payloadMiBPerSecond = payloadBytes / 1048576d / seconds,
            p50Ms = Milliseconds(measured, .5), p95Ms = Milliseconds(measured, .95), p99Ms = Milliseconds(measured, .99),
            peakWorkingSet, gen2, allocatedBytes, bytesPerMessage = allocatedBytes / (double)s.Count,
            cpuMs, cpuCores = cpuMs / seconds / 1000, categories, bySize, partitionCount, partitionBytes,
            committedIncludingWarmup = nextOffset,
        };
    }

    private static double Milliseconds(long[] sorted, double q) =>
        sorted[(int)Math.Ceiling(sorted.Length * q) - 1] * 1000d / Stopwatch.Frequency;

    private sealed class PayloadStats
    {
        public int Count { get; private set; }
        public long Bytes { get; private set; }
        public int MaxBytes { get; private set; }

        public void Append(int length)
        {
            Count++;
            Bytes += length;
            MaxBytes = Math.Max(MaxBytes, length);
        }
    }
}
