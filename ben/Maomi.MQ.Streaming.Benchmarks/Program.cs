using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.Error.WriteLine("kafka-native | kafka-maomi | pulsar-native | pulsar-maomi [--count 100000] [--warmup 4096] [--payload 512] [--window 1024] [--batch 256] [--partitions 4] [--replicas 1] [--concurrency 4] [--diagnostics off|on] [--timeout 120] [--mock]");
    return args.Length == 0 ? 2 : 0;
}

Settings config;
try { config = Settings.Parse(args); }
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine("Invalid benchmark arguments. Use --help.");
    return 2;
}

using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(config.Timeout));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
using var diagnostics = new Diagnostics(config);
var run = new Measurement(config, diagnostics);
string? failure = null;
try
{
    if (config.IsKafka)
        await KafkaBenchmark.Run(config, run, shutdown.Token);
    else
        await PulsarBenchmark.Run(config, run, shutdown.Token);
}
catch (Exception error)
{
    failure = shutdown.IsCancellationRequested ? "TimeoutOrCancellation" : error.GetType().Name;
    Console.Error.WriteLine($"{config.Topic}: {failure}");
}
Console.WriteLine(JsonSerializer.Serialize(run.Report(failure), JsonSerializerOptions.Web));
return failure == null && run.Passed ? 0 : 1;

internal sealed record Settings(string Mode, int Count, int Warmup, int Payload, int Window, int Batch,
    int Partitions, short Replicas, int Concurrency, int Timeout, bool Diagnostics, bool Mock)
{
    public string Topic { get; } = "maomi-bench-" + Guid.NewGuid().ToString("N");
    public bool IsKafka => Mode.StartsWith("kafka-");
    public bool IsMaomi => Mode.EndsWith("-maomi");

    public static Settings Parse(string[] args)
    {
        if (args[0] is not ("kafka-native" or "kafka-maomi" or "pulsar-native" or "pulsar-maomi"))
            throw new ArgumentException();
        var values = new Dictionary<string, string>();
        for (int i = 1; i < args.Length; i++)
        {
            var key = args[i];
            values.Add(key, key == "--mock" ? "true" :
                i + 1 < args.Length ? args[++i] : throw new ArgumentException());
        }

        int Number(string key, int fallback, int max, int min = 1)
        {
            var value = values.Remove(key, out var raw) ? int.Parse(raw) : fallback;
            return value >= min && value <= max ? value : throw new ArgumentException();
        }

        var diagnostics = values.Remove("--diagnostics", out var enabled) && enabled switch
        {
            "on" => true,
            "off" => false,
            _ => throw new ArgumentException(),
        };
        var result = new Settings(args[0], Number("--count", 100000, 50_000_000), Number("--warmup", 4096, 10_000_000),
            Number("--payload", 512, 900_000, 12), Number("--window", 1024, 65536), Number("--batch", 256, 65536),
            Number("--partitions", 4, 1024), (short)Number("--replicas", 1, 32), Number("--concurrency", 4, 1024),
            Number("--timeout", 120, 86400), diagnostics, values.Remove("--mock"));
        if (values.Count != 0 || (result.Mock && (!result.IsKafka || result.Partitions != 4 || result.Replicas != 1)))
            throw new ArgumentException();
        return result;
    }
}

internal sealed class Diagnostics : IDisposable
{
    private readonly ActivityListener traces = new();
    private readonly MeterListener meters = new();
    private long spans;
    private long measurements;

    public Diagnostics(Settings settings)
    {
        if (!settings.Diagnostics) return;
        string source = settings.IsKafka ? "Maomi.MQ.Kafka" : "Maomi.MQ.Pulsar";
        traces.ShouldListenTo = s => s.Name == source;
        traces.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
        traces.ActivityStopped = _ => Interlocked.Increment(ref spans);
        ActivitySource.AddActivityListener(traces);
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == source) listener.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref measurements));
        meters.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref measurements));
        meters.Start();
    }

    public long Spans => Interlocked.Read(ref spans);
    public long Measurements => Interlocked.Read(ref measurements);

    public void Dispose()
    {
        traces.Dispose();
        meters.Dispose();
    }
}
