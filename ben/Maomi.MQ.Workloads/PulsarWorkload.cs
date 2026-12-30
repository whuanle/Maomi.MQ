// <copyright file="PulsarWorkload.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotPulsar;
using Maomi.MQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal static class PulsarWorkload
{
    private const string Subscription = "business-worker";

    internal static async Task<object> RunAsync(string scenario, int count, int concurrency, int seed,
        WorkloadTuning tuning, CancellationToken ct)
    {
        if (scenario is not ("orders" or "hotorders" or "jobs")) throw new ArgumentException("Unknown Pulsar scenario.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        var service = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_URL")
            ?? throw new InvalidOperationException("MAOMI_PULSAR_URL is required."));
        using var admin = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MAOMI_PULSAR_ADMIN_URL")
                ?? throw new InvalidOperationException("MAOMI_PULSAR_ADMIN_URL is required.")),
            Timeout = TimeSpan.FromSeconds(10),
        };
        string name = $"maomi-workload-{scenario}-{Guid.NewGuid():N}";
        string path = $"admin/v2/persistent/public/default/{name}";
        string topic = $"persistent://public/default/{name}";
        Console.Error.WriteLine($"Testing {scenario} on {topic}.");
        int warmupCount = Math.Min(count, 1024);
        var warmup = new PulsarRun(scenario, warmupCount, concurrency, seed, true, tuning);
        var measured = new PulsarRun(scenario, count, concurrency, seed, false, tuning);
        try
        {
            await using var provider = new ServiceCollection()
                .AddSingleton(new Phases(warmup, measured))
                .AddMaomiPulsar("workload", options =>
                {
                    options.Client.ServiceUrl(service);
                    options.Producer("business", topic, Schema.ByteArray, p => p.MaxPendingMessages = 1024);
                    void Configure(ConsumerOptions<byte[]> c)
                    {
                        c.SubscriptionType = scenario == "jobs" ? SubscriptionType.Shared : SubscriptionType.KeyShared;
                        c.AllowOutOfOrderDeliver = false;
                        c.InitialPosition = SubscriptionInitialPosition.Earliest;
                        c.MessagePrefetchCount = 1024;
                    }

                    if (tuning.Adaptive)
                    {
                        var feedback = new PulsarAutoTuneOptions
                        {
                            MinConcurrency = 1,
                            InitialConcurrency = 2,
                            MinSamples = 12,
                            SampleInterval = TimeSpan.FromMilliseconds(tuning.IntervalMs),
                            TargetHandlerDuration = TimeSpan.FromMilliseconds(tuning.TargetMs),
                            OnChanged = tuning.PulsarChanged,
                            UseResourceFeedback = tuning.Feedback,
                            BacklogProvider = tuning.Feedback ? tuning.RecentBacklog : null,
                            OnSample = tuning.Feedback ? sample => tuning.RecordSample(
                                sample.Backlog, sample.CpuRatio, sample.MemoryRatio, sample.GcPauseRatio,
                                sample.Throughput, sample.MeanDurationMs, sample.Reason) : null,
                        };
                        options.SubscribeAdaptive<byte[], Handler>(topic, Subscription, Schema.ByteArray, concurrency,
                            feedback, Configure, autoAcknowledge: false);
                    }
                    else
                    {
                        options.Subscribe<byte[], Handler>(topic, Subscription, Schema.ByteArray, concurrency,
                            Configure, autoAcknowledge: false);
                    }
                }).BuildServiceProvider(validateScopes: true);

            var host = (BackgroundService)provider.GetRequiredService<IHostedService>();
            var producer = provider.GetRequiredKeyedService<IPulsarConnection>("workload").GetProducer<byte[]>("business");
            await host.StartAsync(ct);
            Snapshot last;
            try
            {
                Task worker = host.ExecuteTask!;
                while (await StatsAsync(admin, path, ct) is not { Consumers: > 0 })
                {
                    await CheckWorkerAsync(worker);
                    await Task.Delay(100, ct);
                }

                using var sampleStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task? sampling = tuning.Feedback ? SampleAsync(admin, path, measured, tuning, sampleStop.Token) : null;
                try
                {
                    await warmup.ProduceAsync(producer, worker, ct);
                    await WaitForCompletionAsync(warmup, worker, ct);
                    if (!warmup.Finished.IsCompletedSuccessfully)
                        throw new TimeoutException("Pulsar warm-up did not finish.");
                    var warmupState = await DrainAsync(admin, path, worker, ct);
                    if (warmupState is not { Backlog: 0, Unacked: 0 })
                        throw new InvalidOperationException("The broker did not drain the warm-up subscription.");

                    using var process = Process.GetCurrentProcess();
                    sampling ??= SampleAsync(admin, path, measured, tuning, sampleStop.Token);
                    var cpu = process.TotalProcessorTime;
                    long allocated = GC.GetTotalAllocatedBytes(true);
                    await measured.ProduceAsync(producer, worker, ct);
                    await WaitForCompletionAsync(measured, worker, ct);
                    process.Refresh();
                    measured.StopMeasurement(GC.GetTotalAllocatedBytes(true) - allocated,
                        (process.TotalProcessorTime - cpu).TotalMilliseconds);
                }
                finally
                {
                    await sampleStop.CancelAsync();
                    try { if (sampling != null) await sampling; }
                    catch (OperationCanceledException) when (sampleStop.IsCancellationRequested) { }
                }

                // Let late duplicate deliveries arrive and verify actual broker state outside the timed region.
                await Task.Delay(200, ct);
                last = await DrainAsync(admin, path, worker, ct);
                await CheckWorkerAsync(worker);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            }

            return measured.Report(warmupCount, last.Backlog, last.Unacked);
        }
        finally
        {
            // The generated GUID is the only resource addressed. Cleanup remains active after Ctrl+C.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await DeleteAsync(admin, $"{path}/subscription/{Subscription}", cleanup.Token);
            await DeleteAsync(admin, path, cleanup.Token);
        }
    }

    private static async Task CheckWorkerAsync(Task worker)
    {
        if (!worker.IsCompleted) return;
        await worker;
        throw new InvalidOperationException("Pulsar consumer stopped prematurely.");
    }

    private static async Task WaitForCompletionAsync(PulsarRun run, Task worker, CancellationToken token)
    {
        // A missing delivery should yield counters and passed=false rather than an indefinite wait.
        int previous = run.Completed;
        while (!run.Finished.IsCompleted)
        {
            await CheckWorkerAsync(worker);
            var wake = await Task.WhenAny(run.Finished, worker, Task.Delay(TimeSpan.FromSeconds(15), token));
            token.ThrowIfCancellationRequested();
            if (wake == worker) await CheckWorkerAsync(worker);
            if (wake == run.Finished) break;
            int current = run.Completed;
            if (current == previous) return;
            previous = current;
        }

        await run.Finished;
    }

    private static async Task<Snapshot?> StatsAsync(HttpClient admin, string path, CancellationToken ct)
    {
        using var response = await admin.GetAsync($"{path}/stats?getPreciseBacklog=true", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var stats = await response.Content.ReadFromJsonAsync<JsonDocument>(ct);
        if (!stats!.RootElement.GetProperty("subscriptions").TryGetProperty(Subscription, out var subscription)) return null;
        return new Snapshot(subscription.GetProperty("msgBacklog").GetInt64(),
            subscription.GetProperty("unackedMessages").GetInt64(),
            subscription.GetProperty("consumers").GetArrayLength());
    }

    private static async Task SampleAsync(HttpClient admin, string path, PulsarRun run, WorkloadTuning tuning, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct))
        {
            long started = Stopwatch.GetTimestamp();
            Snapshot? snapshot;
            try
            {
                snapshot = await StatsAsync(admin, path, ct);
            }
            catch (Exception ex) when (tuning.Feedback && !ct.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException)
            {
                // A failed observation should not stop the tuner. Final broker checks remain mandatory.
                snapshot = null;
            }
            if (tuning.Feedback) tuning.UpdateBacklog(snapshot?.Backlog, started);
            if (snapshot is not { } stats || !run.StartedBy(started)) continue;
            run.BrokerSamples++;
            run.PeakBrokerBacklog = (int)Math.Max(run.PeakBrokerBacklog, stats.Backlog);
        }
    }

    private static async Task<Snapshot> DrainAsync(HttpClient admin, string path, Task worker, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            await CheckWorkerAsync(worker);
            var snapshot = await StatsAsync(admin, path, ct)
                ?? throw new InvalidOperationException("Pulsar subscription disappeared.");
            if (snapshot is { Backlog: 0, Unacked: 0 } || Stopwatch.GetElapsedTime(started).TotalSeconds >= 10)
                return snapshot;
            await Task.Delay(100, ct);
        }
    }

    private static async Task DeleteAsync(HttpClient admin, string path, CancellationToken token)
    {
        while (true)
        {
            using var response = await admin.DeleteAsync(path, token);
            if (response.StatusCode == HttpStatusCode.NotFound || response.IsSuccessStatusCode) return;
            if (response.StatusCode is not (HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict))
                response.EnsureSuccessStatusCode();
            await Task.Delay(200, token);
        }
    }

    private readonly record struct Snapshot(long Backlog, long Unacked, int Consumers);
    private sealed record Phases(PulsarRun Warmup, PulsarRun Measured);

    private sealed class Handler(Phases phases) : IPulsarConsumer<byte[]>
    {
        public Task ConsumeAsync(PulsarConsumeContext<byte[]> context) =>
            (context.Message.Properties.ContainsKey("warmup") ? phases.Warmup : phases.Measured).HandleAsync(context);
    }
}
