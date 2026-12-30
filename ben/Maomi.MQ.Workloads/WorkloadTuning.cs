// <copyright file="WorkloadTuning.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

internal sealed record WorkloadTuning(bool Adaptive, int IntervalMs, int TargetMs, int PhaseMs,
    bool Feedback = false, int CpuWorkers = 0)
{
    private readonly ConcurrentQueue<Change> _changes = new();
    private readonly ConcurrentQueue<Sample> _samples = new();
    private BrokerReading? _backlog;

    public bool SplitPhases => PhaseMs > 0 || CpuWorkers > 0;

    public CpuPressure? StartPressure(int phase, CancellationToken token)
        => phase == 2 && CpuWorkers > 0 ? new CpuPressure(CpuWorkers, token) : null;

    // Capture a coherent pair without putting an HTTP request or a lock on the feedback path.
    public void UpdateBacklog(long? backlog, long requestStarted)
        => Volatile.Write(ref _backlog, backlog is >= 0 ? new BrokerReading(backlog.Value, requestStarted) : null);

    public long? RecentBacklog()
    {
        var reading = Volatile.Read(ref _backlog);
        return reading != null && Stopwatch.GetElapsedTime(reading.Timestamp).TotalSeconds < 1
            ? reading.Backlog : null;
    }

    public void RecordSample(long? backlog, double cpuRatio, double memoryRatio, double gcPauseRatio,
        double throughput, double meanDurationMs, string reason)
        => _samples.Enqueue(new(Stopwatch.GetTimestamp(), backlog, cpuRatio, memoryRatio, gcPauseRatio,
            throughput, meanDurationMs, reason));

    public object Samples(long start) => _samples.Select(s => new
    {
        elapsedMs = (s.Timestamp - start) * 1000d / Stopwatch.Frequency,
        s.Backlog, s.CpuRatio, s.MemoryRatio, s.GcPauseRatio, s.Throughput, s.MeanDurationMs, s.Reason,
    }).ToArray();

    // The controller only timestamps and enqueues. Serialization happens after measurement.
    public void KafkaChanged(int batchSize, long batchBytes)
        => _changes.Enqueue(new(Stopwatch.GetTimestamp(), batchSize, batchBytes, null));

    public void PulsarChanged(int concurrency)
        => _changes.Enqueue(new(Stopwatch.GetTimestamp(), null, null, concurrency));

    public Adjustment[] Adjustments(long start) => _changes.Select(change => new Adjustment(
        (change.Timestamp - start) * 1000d / Stopwatch.Frequency, change.Timestamp < start,
        change.BatchSize, change.BatchBytes, change.Concurrency)).ToArray();

    public static bool InMiddle(int index, int count) => index >= count / 3 && index < 2 * count / 3;

    public PhaseSummary[] Phases(long start, long[] sentAt, long[] latency, int skip = 0)
    {
        int count = latency.Length - skip;
        return Enumerable.Range(1, 3).Select(phase =>
        {
            int first = skip + (phase - 1) * count / 3;
            int last = skip + phase * count / 3;
            long[] ticks = new long[last - first];
            int n = 0;
            long end = 0;
            for (int i = first; i < last; i++)
            {
                if (latency[i] <= 0) continue;
                ticks[n++] = latency[i];
                end = Math.Max(end, sentAt[i] + latency[i]);
            }

            Array.Sort(ticks, 0, n);
            return new PhaseSummary(phase, n, phase == 2 ? PhaseMs : 0,
                n == 0 ? null : Stopwatch.GetElapsedTime(start, end).TotalMilliseconds,
                n == 0 ? null : ticks[(int)Math.Ceiling(n * .99) - 1] * 1000d / Stopwatch.Frequency);
        }).ToArray();
    }

    public static void SelfTest()
    {
        var tuning = new WorkloadTuning(true, 500, 100, 30);
        tuning.KafkaChanged(256, 524288);
        tuning.PulsarChanged(4);
        var before = tuning.Adjustments(long.MaxValue);
        var after = tuning.Adjustments(0);
        if (!before.All(a => a.Warmup && a.ElapsedMs < 0) || after.Any(a => a.Warmup || a.ElapsedMs < 0) ||
            after is not [{ BatchSize: 256, BatchBytes: 524288 }, { Concurrency: 4 }])
            throw new InvalidDataException("Incorrect tuning timeline.");

        var second = Stopwatch.Frequency;
        var summaries = tuning.Phases(0, new long[8], [99 * second, second, second, 2 * second, second,
            3 * second, 0, second], 1);
        if (summaries is not [{ Count: 2, DelayMs: 0, P99Ms: 1000 }, { Count: 2, DelayMs: 30, P99Ms: 2000 },
            { Count: 2, DelayMs: 0, P99Ms: 3000, EndMs: 3000 }] ||
            !Enumerable.Range(-1, 9).Where(i => InMiddle(i, 7)).SequenceEqual([2, 3]))
            throw new InvalidDataException("Incorrect workload phase boundaries.");

        var feedback = new WorkloadTuning(true, 500, 100, 0, true, 2);
        if (feedback.RecentBacklog() != null) throw new InvalidDataException("Unknown backlog was treated as zero.");
        feedback.UpdateBacklog(40, Stopwatch.GetTimestamp() - 2 * second);
        if (feedback.RecentBacklog() != null) throw new InvalidDataException("Expired backlog returned.");
        feedback.UpdateBacklog(0, Stopwatch.GetTimestamp());
        if (feedback.RecentBacklog() != 0) throw new InvalidDataException("Missing fresh backlog.");
        feedback.UpdateBacklog(null, Stopwatch.GetTimestamp());
        if (feedback.RecentBacklog() != null) throw new InvalidDataException("Missing sample retained stale backlog.");

        feedback.RecordSample(null, .1, .2, .03, 1000, 17, "held");
        feedback.RecordSample(37, .8, .4, .02, 900, 20, "cpu");
        var samples = JsonSerializer.SerializeToElement(feedback.Samples(long.MaxValue), JsonSerializerOptions.Web);
        if (samples.GetArrayLength() != 2 || samples[0].GetProperty("elapsedMs").GetDouble() >= 0 ||
            samples[0].GetProperty("backlog").ValueKind != JsonValueKind.Null ||
            samples[1].GetProperty("backlog").GetInt64() != 37 || samples[1].GetProperty("cpuRatio").GetDouble() != .8 ||
            samples[1].GetProperty("memoryRatio").GetDouble() != .4 || samples[1].GetProperty("gcPauseRatio").GetDouble() != .02 ||
            samples[1].GetProperty("throughput").GetDouble() != 900 || samples[1].GetProperty("meanDurationMs").GetDouble() != 20 ||
            samples[1].GetProperty("reason").GetString() != "cpu")
            throw new InvalidDataException("Invalid resource feedback timeline.");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (!feedback.SplitPhases || feedback.StartPressure(1, stop.Token) != null ||
            feedback.StartPressure(3, stop.Token) != null || tuning.StartPressure(2, stop.Token) != null)
            throw new InvalidDataException("Unexpected CPU pressure outside the requested phase.");
        var middle = feedback.StartPressure(2, stop.Token)!;
        using (middle)
        {
            if (middle.Active != 2) throw new InvalidDataException("Incorrect CPU worker count.");
        }
        if (middle.Active != 0) throw new InvalidDataException("CPU pressure survived phase completion.");
        using var cancelled = feedback.StartPressure(2, stop.Token)!;
        stop.Cancel();
        if (!SpinWait.SpinUntil(() => cancelled.Active == 0, TimeSpan.FromSeconds(2)))
            throw new InvalidDataException("CPU pressure survived cancellation.");
    }

    internal sealed record Adjustment(double ElapsedMs, bool Warmup, int? BatchSize, long? BatchBytes, int? Concurrency);
    internal sealed record PhaseSummary(int Phase, int Count, int DelayMs, double? EndMs, double? P99Ms);
    private readonly record struct Change(long Timestamp, int? BatchSize, long? BatchBytes, int? Concurrency);
    private readonly record struct Sample(long Timestamp, long? Backlog, double CpuRatio, double MemoryRatio,
        double GcPauseRatio, double Throughput, double MeanDurationMs, string Reason);
    private sealed record BrokerReading(long Backlog, long Timestamp);
}
