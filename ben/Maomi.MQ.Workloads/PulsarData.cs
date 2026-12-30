// <copyright file="PulsarData.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Text.Json;

// Run-specific timing stays outside the reproducible JSON document.
internal sealed class PulsarData(string scenario, int count, int seed)
{
    internal const int Window = 32;
    internal const int MaxHotOrders = 16;

    internal sealed record Line(string Sku, int Units, int UnitPriceCents);
    internal sealed record Event(int Id, string EntityId, int Version, string Action, DateTimeOffset OccurredAt,
        string Account, string Region, string Currency, int AmountCents, Line[] Items);

    private static readonly string[] Regions = ["east", "west", "north", "south"];
    private static readonly string[] Stages = ["created", "paid", "allocated", "packed", "shipped"];
    private static readonly DateTimeOffset Epoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public readonly bool Jobs = scenario == "jobs";
    public readonly int HotMessages = scenario == "hotorders" ? (count + 1) / 2 : 0;
    public int HotKeys => Math.Min(MaxHotOrders, (HotMessages + 4) / 5);
    private int RegularKeys => (count - HotMessages + 4) / 5;
    public int Entities => Jobs ? count : HotKeys + RegularKeys;

    // Each window contains at most one version per order. Never race sends for the same key.
    public int SendWindow => Jobs ? 512 : HotMessages == 0 ? Math.Min(Window, RegularKeys)
        : Math.Min(Window, 2 * Math.Min(HotKeys, Math.Max(1, RegularKeys)));

    public bool ShouldRetry(int id) => Jobs && id % 200 == seed % Math.Min(count, 200);
    public bool IsSlow(int id) => Jobs && id % 100 == (seed + 31) % Math.Min(count, 100);

    public (int Entity, int Version) Route(int id)
    {
        if (Jobs) return (id, 1);
        if (HotMessages == 0) return (id % RegularKeys, id / RegularKeys + 1);
        int index = id / 2;
        return id % 2 == 0
            ? (index % HotKeys, index / HotKeys + 1)
            : (HotKeys + index % RegularKeys, index / RegularKeys + 1);
    }

    private string Action(int entity, int version)
    {
        if (Jobs) return "post-invoice";
        if (entity >= HotKeys) return Stages[version - 1];
        int last = (HotMessages - entity - 1) / HotKeys + 1;
        if (version < 3) return Stages[version - 1];
        if (version == last) return "shipped";
        return version == last - 1 ? "packed" : "line-allocated";
    }

    private string Key(int entity) => FormattableString.Invariant($"{(Jobs ? "invoice" : "order")}-{seed:D6}-{entity:D8}");

    public Event Create(int id)
    {
        var (entity, version) = Route(id);
        uint sample = unchecked((uint)entity * 2654435761u + (uint)seed * 1000003u);
        var lines = new Line[2 + sample % 3];
        var total = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            sample = unchecked(sample * 1664525 + 1013904223);
            var line = new Line(FormattableString.Invariant($"SKU-{sample % 10000:D5}"),
                1 + (int)(sample % 4), 100 + (int)(sample % 15000));
            lines[i] = line;
            total += line.Units * line.UnitPriceCents;
        }

        return new Event(id, Key(entity), version, Action(entity, version), Epoch.AddMilliseconds(id * 10L),
            FormattableString.Invariant($"customer-{sample % 50000:D5}"), Regions[sample % 4], "CNY", total, lines);
    }

    public bool Valid(Event item, string? key)
    {
        if ((uint)item.Id >= (uint)count || item.EntityId != key || item.Items.Length is < 2 or > 4) return false;
        var (entity, version) = Route(item.Id);
        if (item.Version != version || item.EntityId != Key(entity) || item.Action != Action(entity, version)) return false;
        int sum = 0;
        foreach (var line in item.Items) sum += line.Units * line.UnitPriceCents;
        return sum > 0 && sum == item.AmountCents && item.Currency == "CNY";
    }

    public static void SelfTest()
    {
        foreach (var name in new[] { "orders", "hotorders", "jobs" })
        foreach (int size in new[] { 1, 2, 9, 31, 64, 199, 200, 513, 50000 })
        {
            var data = new PulsarData(name, size, 42);
            var last = new int[data.Entities];
            var keys = new HashSet<int>();
            for (int i = 0; i < size; i++)
            {
                if (i % data.SendWindow == 0) keys.Clear();
                var route = data.Route(i);
                if (!keys.Add(route.Entity) || ++last[route.Entity] != route.Version)
                    throw new InvalidDataException($"Invalid {name} schedule at {i}.");
                if (size > 1000 && i % 123 != 0) continue;
                var item = data.Create(i);
                var json = JsonSerializer.SerializeToUtf8Bytes(item, JsonSerializerOptions.Web);
                var decoded = JsonSerializer.Deserialize<Event>(json, JsonSerializerOptions.Web)!;
                if (!data.Valid(decoded, item.EntityId) || data.Valid(decoded with { AmountCents = 0 }, item.EntityId))
                    throw new InvalidDataException($"Invalid {name} JSON at {i}.");
            }
        }
    }
}
