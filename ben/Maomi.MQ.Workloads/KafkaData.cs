// <copyright file="KafkaData.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

// Stateless event generation: consumers may validate records out of order or start at any offset.
internal sealed class KafkaData(string scenario, int seed)
{
    private const int Lanes = 64;
    private const int HotKeys = 24;
    private const int Lifetime = 16;
    private const long EpochMs = 1767225600000L;
    private static readonly string[] Services = ["gateway", "catalog", "orders", "inventory", "payment", "dispatch", "search", "account"];
    private static readonly string[] Regions = ["上海", "大阪", "São Paulo", "Frankfurt", "Delhi", "서울", "Montréal", "杭州"];
    private static readonly string[] Products = ["机械键盘", "USB-C Dock", "无线耳机", "Café moka", "ノートブック", "Monitor 4K", "桌面音箱", "充電器"];
    private static readonly string[] States = ["created", "confirmed", "allocated", "packed", "in_transit", "delivered"];
    private static readonly string[] Channels = ["storefront", "partner_app", "retail_pos", "marketplace"];
    private static readonly string[] Methods = ["wallet", "bank_transfer", "card", "voucher"];
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private readonly bool _cdc = scenario == "cdc";
    private readonly bool _long = scenario switch
    {
        "longlogs" => true,
        "logs" or "cdc" => false,
        _ => throw new ArgumentException("Expected logs, longlogs or cdc.", nameof(scenario)),
    };

    internal (string Key, byte[]? Body) Create(int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        if (_cdc)
        {
            var change = ChangeAt(id);
            var key = OrderKey(change.Slot);
            return (key, change.Op == "tombstone" ? null : CreateChange(id, key, change));
        }

        var hash = Hash(id);
        var stream = Stream(hash);
        Span<byte> prefix = stackalloc byte[1024];
        var headerSize = WritePrefix(prefix, id, stream, hash);
        var details = LogLines.Slice(hash, TargetBytes(hash) - headerSize - 2);
        var body = GC.AllocateUninitializedArray<byte>(headerSize + details.Length + 2);
        prefix[..headerSize].CopyTo(body);
        details.CopyTo(body.AsSpan(headerSize));
        body[^2] = (byte)'"';
        body[^1] = (byte)'}';
        return (stream, body);
    }

    internal string Category(int id) => _cdc ? ChangeAt(id).Op : LogCategory(Hash(id));

    internal bool Validate(int id, string key, byte[]? body)
    {
        if (id < 0 || string.IsNullOrEmpty(key)) return false;
        try
        {
            if (_cdc)
            {
                var change = ChangeAt(id);
                if (key != OrderKey(change.Slot)) return false;
                if (change.Op == "tombstone") return body is null;
                if (body is null) return false;
                using var document = JsonDocument.Parse(body);
                var envelope = document.RootElement;
                var payload = envelope.GetProperty("payload");
                var source = payload.GetProperty("source");
                var transaction = payload.GetProperty("transaction");
                return envelope.GetProperty("event_id").GetInt32() == id &&
                    payload.GetProperty("op").ValueEquals(change.Op) &&
                    payload.GetProperty("key").ValueEquals(key) &&
                    payload.GetProperty("ts_ms").GetInt64() == EpochMs + id &&
                    source.GetProperty("table").ValueEquals("orders") &&
                    source.GetProperty("db").ValueEquals("commerce") &&
                    source.GetProperty("connector").ValueEquals("mysql") &&
                    source.GetProperty("file").ValueEquals(BinLogFile(id)) &&
                    source.GetProperty("ts_ms").GetInt64() == EpochMs + id - 1 &&
                    source.GetProperty("snapshot").ValueEquals(change.Op == "r" ? "true" : "false") &&
                    source.GetProperty("pos").GetInt64() == Position(id) &&
                    transaction.GetProperty("id").ValueEquals(TransactionId(id)) &&
                    transaction.GetProperty("total_order").GetInt32() == 1 + id % 8 &&
                    transaction.GetProperty("data_collection_order").GetInt32() == 1 + id % 8 &&
                    RowMatches(payload.GetProperty("before"), change.Step == 0 ? null : Row(key, change, change.Step - 1)) &&
                    RowMatches(payload.GetProperty("after"), change.Op == "d" ? null : Row(key, change, change.Step));
            }

            var hash = Hash(id);
            if (body is null || Stream(hash) != key) return false;
            using var logDocument = JsonDocument.Parse(body);
            var log = logDocument.RootElement;
            if (log.GetProperty("event_id").GetInt32() != id ||
                !log.GetProperty("stream").ValueEquals(key) ||
                !log.GetProperty("level").ValueEquals(Level(hash)) ||
                log.GetProperty("ts_ms").GetInt64() != EpochMs + id ||
                log.GetProperty("details").ValueKind != JsonValueKind.String) return false;
            Span<byte> prefix = stackalloc byte[1024];
            var headerSize = WritePrefix(prefix, id, key, hash);
            var details = LogLines.Slice(hash, TargetBytes(hash) - headerSize - 2);
            return body.Length == headerSize + details.Length + 2 &&
                body.AsSpan(0, headerSize).SequenceEqual(prefix[..headerSize]) &&
                body.AsSpan(headerSize, details.Length).SequenceEqual(details);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private uint Hash(int id) => Mix(unchecked((uint)id + (uint)seed * 0x9e3779b9u));

    private static uint Mix(uint x)
    {
        unchecked
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            return x ^ (x >> 16);
        }
    }

    private string LogCategory(uint hash) => _long ? (hash % 10000) switch
    {
        < 7400 => "info",
        < 9500 => "error",
        _ => "large",
    } : (hash % 10000) switch
    {
        < 8500 => "info",
        < 9700 => "error",
        _ => "large",
    };

    private string Level(uint hash) => LogCategory(hash) == "info" ? "INFO" : "ERROR";

    private int TargetBytes(uint hash)
    {
        var bucket = hash % 10000;
        var range = (int)(Mix(hash ^ 0xacde1357u) & int.MaxValue);
        if (_long)
        {
            return bucket switch
            {
                < 7400 => 16 * 1024 + range % (24 * 1024),
                < 9500 => 40 * 1024 + range % (88 * 1024),
                < 9950 => 128 * 1024 + range % (128 * 1024),
                _ => 800 * 1024 + range % (50 * 1024),
            };
        }

        return bucket switch
        {
            < 8500 => 700 + range % 800,
            < 9700 => 2400 + range % 3200,
            < 9994 => 8 * 1024 + range % (12 * 1024),
            _ => 128 * 1024 + range % (384 * 1024),
        };
    }

    private static string Stream(uint hash) => FormattableString.Invariant($"{Services[hash >> 29]}-{(hash >> 17) % 97:D2}");

    private int WritePrefix(Span<byte> buffer, int id, string stream, uint hash)
    {
        var trace = Mix(hash + 1);
        var status = Level(hash) == "INFO" ? 200 : 503;
        var message = status == 200 ? "请求处理完成" : "Upstream timeout while fetching inventory";
        if (!Utf8.TryWrite(buffer, CultureInfo.InvariantCulture,
            $$"""{"event_id":{{id}},"stream":"{{stream}}","ts_ms":{{EpochMs + id}},"level":"{{Level(hash)}}","trace_id":"{{hash:x8}}{{trace:x8}}{{Mix(trace):x8}}{{Mix(trace ^ hash):x8}}","span_id":"{{trace:x8}}{{Mix(hash + 2):x8}}","region":"{{Regions[trace % 8]}}","method":"GET","path":"/v2/catalog/{{trace % 900000}}/stock","status":{{status}},"elapsed_ms":{{trace % 1000}},"message":"{{message}}","details":"|""",
            out var written))
        {
            throw new InvalidOperationException("Log header exceeds its buffer.");
        }

        return written;
    }

    // A deterministic, immutable pool of complete UTF-8 lines. Long records start at different
    // lines and vary in length. The two-character JSON escape for each newline is pre-encoded.
    private static class LogLines
    {
        private const int Lines = 24576;
        private static readonly int[] Offsets = new int[Lines + 1];
        private static readonly byte[] Data = Build();

        private static byte[] Build()
        {
            using var buffer = new MemoryStream(5 * 1024 * 1024);
            for (uint i = 0; i < Lines; i++)
            {
                var a = Mix(i + 13);
                var b = Mix(a);
                var c = Mix(b);
                var route = Services[b % 8];
                var region = Regions[c % 8];
                var line = (a % 4) switch
                {
                    0 => FormattableString.Invariant($"   at Shop.{route}.Handlers.ReserveAsync(OrderContext ctx, CancellationToken token) in /build/{route}/{b:x8}/Handlers.cs:line {c % 1400} span={a:x8}{b:x8}"),
                    1 => FormattableString.Invariant($"SELECT sku,available_qty,warehouse_id FROM inventory WHERE tenant_id={b % 1200} AND sku IN ({a % 910000},{b % 910000},{c % 910000}) LIMIT 80 /* query={a:x8}{c:x8} node={region} */"),
                    2 => FormattableString.Invariant($"request {a:x8}-{b:x8}-{c:x8} POST /v1/{route}/orders/{b} client=mobile/{b % 50}.{c % 10} region={region} product={Products[a % 8]} bytes={c % 8192} latency_us={a % 840000}"),
                    _ => FormattableString.Invariant($"upstream={route}-{c % 48}.svc:8080 connection={a:x8}{c:x8} retry={b % 3} queued_us={a % 20000} read_us={b % 400000} trace={a:x8}{b:x8}{c:x8}{Mix(c):x8} 请求节点={region}"),
                };
                buffer.Write(Encoding.UTF8.GetBytes(line));
                buffer.Write("\\n"u8);
                Offsets[i + 1] = (int)buffer.Length;
            }

            return buffer.ToArray();
        }

        public static ReadOnlySpan<byte> Slice(uint hash, int bytes)
        {
            int start = (int)(Mix(hash ^ 0xb5c733abu) % (Lines / 2));
            var first = Offsets[start];
            var index = Array.BinarySearch(Offsets, first + bytes);
            int end = index >= 0 ? index : ~index;
            return Data.AsSpan(first, Offsets[end] - first);
        }
    }

    // Each cold lane allocates a fresh key per lifecycle. The last two rounds interleave each
    // delete with its tombstone, so they remain adjacent even when a batch splits the pair.
    private readonly record struct Change(long Slot, int Step, int Start, string Op);

    private Change ChangeAt(int id)
    {
        var cycle = id / (Lanes * Lifetime);
        var index = id % (Lanes * Lifetime);
        var tail = index - (Lifetime - 2) * Lanes;
        var lane = tail < 0 ? index % Lanes : tail / 2;
        var step = tail < 0 ? index / Lanes : Lifetime - 2 + tail % 2;
        var slot = lane < HotKeys ? lane : lane + (long)cycle * (Lanes - HotKeys);
        var operation = step switch
        {
            0 when (cycle == 0 || lane >= HotKeys) && (Hash(id) & 3) == 0 => "r",
            0 => "c",
            Lifetime - 2 => "d",
            Lifetime - 1 => "tombstone",
            _ => "u",
        };
        return new Change(slot, step, cycle * (Lanes * Lifetime) + lane, operation);
    }

    private string OrderKey(long slot) => FormattableString.Invariant($"ord-{seed:x8}-{slot:D10}");
    private string TransactionId(int id) => FormattableString.Invariant($"mysql-{seed:x8}-{id / 8:D8}");
    private static string BinLogFile(int id) => FormattableString.Invariant($"mysql-bin.{1 + id / 100000:D6}");
    private static long Position(int id) => 4L + id % 100000 * 512L;

    private readonly record struct OrderRow(
        string id, int revision, string customer_id, string status, int amount_cents, string currency,
        string warehouse, string product, int quantity, string shipment_ref, long updated_at_ms,
        int tenant_id, string sales_channel, string payment_method, int tax_cents, int discount_cents,
        string fulfillment_center, string reservation_id, string destination, long created_at_ms);

    private OrderRow Row(string key, Change change, int step)
    {
        var stable = Hash(change.Start);
        var amount = (int)(stable % 750000) + 500;
        return new OrderRow(key, step, FormattableString.Invariant($"cust-{stable % 500000:D6}"),
            States[step * States.Length / (Lifetime - 2)], amount, "CNY",
            Regions[stable % 8], Products[(stable >> 12) % 8], 1 + (int)(stable % 12),
            FormattableString.Invariant($"pkg-{stable:x8}-{Mix(stable):x8}"), EpochMs + change.Start + step * Lanes,
            1 + (int)(stable % 400), Channels[(stable >> 4) % 4], Methods[(stable >> 8) % 4],
            amount * 6 / 100, amount * (int)((stable >> 10) % 12) / 100,
            FormattableString.Invariant($"fc-{stable % 68:D2}-zone-{stable % 19:D2}"),
            FormattableString.Invariant($"rsrv-{Mix(stable ^ 0x493Fu):x8}-{stable:x8}"),
            Regions[(stable >> 21) % 8], EpochMs + change.Start);
    }

    private byte[] CreateChange(int id, string key, Change change)
    {
        OrderRow? before = change.Step == 0 ? null : Row(key, change, change.Step - 1);
        OrderRow? after = change.Op == "d" ? null : Row(key, change, change.Step);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            event_id = id,
            payload = new
            {
                key,
                before,
                after,
                op = change.Op,
                ts_ms = EpochMs + id,
                source = new
                {
                    version = "2.7.3.Final",
                    connector = "mysql",
                    name = "shop_cluster",
                    ts_ms = EpochMs + id - 1,
                    snapshot = change.Op == "r" ? "true" : "false",
                    db = "commerce",
                    table = "orders",
                    server_id = 3412,
                    file = BinLogFile(id),
                    pos = Position(id),
                    row = id % 8,
                },
                transaction = new { id = TransactionId(id), total_order = 1 + id % 8, data_collection_order = 1 + id % 8 },
            },
        }, Json);
    }

    private static bool RowMatches(JsonElement actual, OrderRow? expected)
        => expected is null ? actual.ValueKind == JsonValueKind.Null :
            actual.ValueKind == JsonValueKind.Object && actual.Deserialize<OrderRow>(Json) == expected.Value;

    internal static void SelfTest()
    {
        foreach (var name in new[] { "logs", "longlogs", "cdc" })
        {
            var data = new KafkaData(name, 41);
            var replay = new KafkaData(name, 41);
            Parallel.For(0, 512, index =>
            {
                // Include a non-aligned restart in the middle of an order's lifetime.
                var id = index < 256 ? index : index + 99907;
                var (key, body) = data.Create(id);
                var second = replay.Create(id);
                if (key != second.Key || (body is null) != (second.Body is null) ||
                    !body.AsSpan().SequenceEqual(second.Body) || !data.Validate(id, key, body) ||
                    data.Validate(id, key + "x", body) || data.Validate(id, key, body is null ? "{}"u8.ToArray() : null))
                {
                    throw new InvalidOperationException($"Invalid {name} at {id}.");
                }
            });

            var sample = data.Create(1234567);
            var wrong = sample.Body!;
            wrong["{\"event_id\":"u8.Length] = (byte)'9';
            if (data.Validate(1234567, sample.Key, wrong) ||
                data.Validate(1234567, sample.Key, "{"u8.ToArray()))
            {
                throw new InvalidOperationException($"Accepted corrupted {name}.");
            }
        }

        var cdc = new KafkaData("cdc", 41);
        var known = new HashSet<string>();
        var live = new Dictionary<string, string>();
        var categories = new HashSet<string>();
        string? tombstone = null;
        for (int id = 0; id < 2 * Lanes * Lifetime; id++)
        {
            var (key, body) = cdc.Create(id);
            var op = cdc.Category(id);
            categories.Add(op);
            known.Add(key);
            if (!cdc.Validate(id, key, body)) throw new InvalidOperationException($"Invalid CDC record {id}.");
            if (tombstone != null)
            {
                if (op != "tombstone" || key != tombstone || body != null)
                    throw new InvalidOperationException($"Missing tombstone at {id}.");
                tombstone = null;
                continue;
            }

            using var document = JsonDocument.Parse(body!);
            var payload = document.RootElement.GetProperty("payload");
            var before = payload.GetProperty("before").GetRawText();
            var after = payload.GetProperty("after").GetRawText();
            if (before != live.GetValueOrDefault(key, "null") || !payload.GetProperty("op").ValueEquals(op))
                throw new InvalidOperationException($"Discontinuous CDC history at {id}.");
            if (op == "d")
            {
                live.Remove(key);
                tombstone = key;
            }
            else
            {
                live[key] = after;
            }
        }

        if (tombstone != null || live.Count != 0 || known.Count != 2 * Lanes - HotKeys ||
            !categories.SetEquals(["r", "c", "u", "d", "tombstone"]))
            throw new InvalidOperationException("Incomplete CDC workload coverage.");
    }
}
