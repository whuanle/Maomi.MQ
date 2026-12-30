using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal sealed class Measurement(Settings settings, Diagnostics diagnostics)
{
    private readonly TaskCompletionSource warmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long[] elapsed = new long[settings.Count + settings.Warmup];
    private readonly int[] previous = Enumerable.Repeat(-1, settings.Partitions).ToArray();
    private int warmCount, unique, duplicates, invalid, orderErrors, batches, largestBatch;
    private long allocated, spans, measurements;
    private double seconds, sendSeconds, cpuMs;
    private int confirmed;

    public bool Passed => warmCount == settings.Warmup && unique == settings.Count && confirmed == settings.Count
        && duplicates == 0 && invalid == 0 && orderErrors == 0 && seconds > 0;

    // A monotonic clock is valid because both endpoints execute in this process.
    public byte[] Payload(int sequence)
    {
        var bytes = new byte[settings.Payload];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, sequence);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), Stopwatch.GetTimestamp());
        return bytes;
    }

    public void Batch(int size)
    {
        Interlocked.Increment(ref batches);
        if (size > settings.Batch || size <= 0) Interlocked.Increment(ref invalid);
        int old;
        while ((old = Volatile.Read(ref largestBatch)) < size &&
            Interlocked.CompareExchange(ref largestBatch, size, old) != old) { }
    }

    public void Receive(ReadOnlySpan<byte> payload, int? partition = null, int? key = null)
    {
        var now = Stopwatch.GetTimestamp();
        if (payload.Length != settings.Payload) { Interlocked.Increment(ref invalid); return; }
        int id = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (key.HasValue && key.Value != id) Interlocked.Increment(ref invalid);
        long latency = now - BinaryPrimitives.ReadInt64LittleEndian(payload[4..]);
        if ((uint)id >= elapsed.Length || latency < 0) { Interlocked.Increment(ref invalid); return; }
        if (Interlocked.CompareExchange(ref elapsed[id], Math.Max(1, latency), 0) != 0)
        {
            Interlocked.Increment(ref duplicates);
            return;
        }

        if (partition is int p && ((uint)p >= previous.Length || Interlocked.Exchange(ref previous[p], id) >= id))
            Interlocked.Increment(ref orderErrors);
        if (id < settings.Warmup)
        {
            if (Interlocked.Increment(ref warmCount) == settings.Warmup) warmed.TrySetResult();
        }
        else if (Interlocked.Increment(ref unique) == settings.Count)
        {
            finished.TrySetResult();
        }
    }

    public async Task Measure(Func<int, int, CancellationToken, Task> send, Task consumer, CancellationToken token,
        Func<Task>? waitForDrain = null)
    {
        async Task Wait(Task phase)
        {
            var done = await Task.WhenAny(phase, consumer).WaitAsync(token);
            await done;
            if (done == consumer) throw new InvalidOperationException("Consumer stopped early.");
        }

        async Task Produce(int start, int count)
        {
            for (int i = start; i < start + count; i += settings.Window)
            {
                int length = Math.Min(settings.Window, start + count - i);
                await send(i, length, token);
                if (start > 0) confirmed += length;
                if (consumer.IsCompleted) await Wait(consumer);
            }
        }

        await Produce(0, settings.Warmup);
        await Wait(warmed.Task);
        await Task.Delay(300, token);
        if (waitForDrain != null) await Wait(waitForDrain());
        batches = 0;
        largestBatch = 0;
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var before = GC.GetTotalAllocatedBytes(true);
        var startSpans = diagnostics.Spans;
        var startMetrics = diagnostics.Measurements;
        var start = Stopwatch.GetTimestamp();
        try
        {
            await Produce(settings.Warmup, settings.Count);
            sendSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            await Wait(finished.Task);
        }
        finally
        {
            seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            allocated = GC.GetTotalAllocatedBytes(true) - before;
            process.Refresh();
            cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        }

        // Observe late duplicates and allow the next periodic offset commit before stopping.
        await Wait(Task.Delay(350, token));
        if (waitForDrain != null) await Wait(waitForDrain());
        spans = diagnostics.Spans - startSpans;
        measurements = diagnostics.Measurements - startMetrics;
    }

    public async Task Hosted(IServiceProvider provider, Func<int, int, CancellationToken, Task> send, CancellationToken token,
        Func<Task>? waitForDrain = null)
    {
        var service = (BackgroundService)provider.GetRequiredService<IHostedService>();
        await service.StartAsync(token);
        try { await Measure(send, service.ExecuteTask!, token, waitForDrain); }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)); }
    }

    public object Report(string? failure)
    {
        var samples = elapsed.AsSpan(settings.Warmup).ToArray();
        Array.Sort(samples);
        double? Percentile(double p) => unique == 0 ? null :
            samples[samples.Length - unique + (int)Math.Ceiling(p * unique) - 1] * 1000d / Stopwatch.Frequency;

        return new
        {
            settings, failure, passed = failure == null && Passed, confirmed, unique,
            runtime = Environment.Version.ToString(), logicalCpus = Environment.ProcessorCount,
            missing = settings.Count - unique, warmupMissing = settings.Warmup - warmCount,
            duplicates, invalid, orderErrors, batches, largestBatch,
            seconds, sendSeconds, messagesPerSecond = seconds > 0 ? unique / seconds : 0,
            sendsPerSecond = sendSeconds > 0 ? confirmed / sendSeconds : 0,
            p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
            allocatedBytes = allocated, bytesPerMessage = unique > 0 ? allocated / (double)unique : 0,
            cpuMs, cpuCores = seconds > 0 ? cpuMs / 1000 / seconds : 0, spans, measurements,
        };
    }
}
