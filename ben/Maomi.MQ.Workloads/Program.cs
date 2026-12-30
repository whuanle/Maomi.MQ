// <copyright file="Program.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Text.Json;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.Error.WriteLine("""
        Maomi.MQ.Workloads logs|longlogs|cdc|orders|hotorders|jobs|selftest
          --count N --seed 42 --concurrency 8 --timeout 240
          --adaptive 0|1 --interval-ms 500 --target-ms 100 --phase-ms 0
          --feedback 0|1 (requires --adaptive 1) --cpu-workers 0..4 (middle third only)
          Adaptive mode requires Kafka batch >= 128 and batch-kib >= 256, or Pulsar jobs concurrency >= 2.
          Kafka: --window 1024 --window-mib 8 --batch 256 --batch-kib 512 --prefetch 4
                 --compression lz4|none|zstd --partitions 6 --replicas 3 --sink-ms 0 --fetch-backoff-ms 1000
        Use only dedicated instances. See README.md for required environment variables.
        """);
    return args.Length == 0 ? 2 : 0;
}

try
{
    var scenario = args[0];
    if (scenario == "selftest")
    {
        KafkaData.SelfTest();
        PulsarData.SelfTest();
        WorkloadTuning.SelfTest();
        Console.WriteLine("Workload data validation passed.");
        return 0;
    }

    var options = new Dictionary<string, string>();
    for (int i = 1; i < args.Length; i += 2)
    {
        if (i + 1 == args.Length) throw new ArgumentException("Missing value for " + args[i]);
        options.Add(args[i], args[i + 1]);
    }
    int Read(string key, int fallback, int max, int min = 1)
    {
        if (!options.Remove("--" + key, out var raw)) return fallback;
        if (int.TryParse(raw, out int n) && n >= min && n <= max) return n;
        throw new ArgumentException($"--{key} must be in [{min}, {max}].");
    }

    int count = Read("count", scenario switch { "longlogs" => 16000, "logs" or "cdc" => 250000, _ => 50000 }, 5_000_000);
    int concurrency = Read("concurrency", 8, 256);
    int seed = Read("seed", 42, 1_000_000);
    var tuning = new WorkloadTuning(Read("adaptive", 0, 1, 0) == 1, Read("interval-ms", 500, 60000),
        Read("target-ms", 100, 60000), Read("phase-ms", 0, 5000, 0),
        Read("feedback", 0, 1, 0) == 1, Read("cpu-workers", 0, 4, 0));
    if (tuning.Feedback && !tuning.Adaptive)
        throw new ArgumentException("--feedback 1 requires --adaptive 1.");
    if (tuning.Adaptive && tuning.IntervalMs < 100)
        throw new ArgumentException("Adaptive tuning requires --interval-ms >= 100.");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Read("timeout", 240, 7200)));
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };

    KafkaSettings? kafka = null;
    if (scenario is "logs" or "longlogs" or "cdc")
    {
        var compression = options.Remove("--compression", out var mode) ? mode : "lz4";
        kafka = new KafkaSettings(scenario, count, seed, concurrency, Read("partitions", 6, 128),
            (short)Read("replicas", 3, 9), Read("window", 1024, 32768), Read("window-mib", 8, 128) * 1024 * 1024,
            Read("batch", 256, 65536), Read("batch-kib", 512, 65536) * 1024, Read("prefetch", 4, 128),
            Read("sink-ms", 0, 5000, 0), Read("fetch-backoff-ms", 1000, 60000, 0), compression switch
            {
                "lz4" => Confluent.Kafka.CompressionType.Lz4,
                "none" => Confluent.Kafka.CompressionType.None,
                "zstd" => Confluent.Kafka.CompressionType.Zstd,
                _ => throw new ArgumentException("Unknown compression mode."),
            }, tuning);
        if (tuning.Adaptive && (kafka.Batch < 128 || kafka.BatchBytes < 262144))
            throw new ArgumentException("Adaptive Kafka requires --batch >= 128 and --batch-kib >= 256.");
    }
    else if (scenario is not ("orders" or "hotorders" or "jobs")) throw new ArgumentException("Unknown workload.");
    else if (tuning.Adaptive && (scenario != "jobs" || concurrency < 2))
        throw new ArgumentException("Adaptive Pulsar requires jobs (Shared) and --concurrency >= 2.");
    if (options.Count != 0) throw new ArgumentException("Unsupported option: " + options.Keys.First());

    object result = kafka != null
        ? await KafkaWorkload.RunAsync(kafka, deadline.Token)
        : await PulsarWorkload.RunAsync(scenario, count, concurrency, seed, tuning, deadline.Token);
    var json = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
    Console.WriteLine(json.GetRawText());
    return json.GetProperty("passed").GetBoolean() ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Console.WriteLine(JsonSerializer.Serialize(new { scenario = args[0], passed = false, failure = ex.GetType().Name }));
    return 1;
}
