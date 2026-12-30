"""Verify a workload matrix and summarize all trials, including the slowest."""
import csv
import json
import re
import sys
from collections import defaultdict
from pathlib import Path
from statistics import median


def read_runs(source, matrix):
    if source.is_file():
        saved = [json.loads(line) for line in source.read_text().splitlines()]
        results = {row.pop("tag"): row for row in saved}
        if len(results) != len(saved):
            raise ValueError("Duplicate run in archive")
    else:
        results = None
    seen = set()
    for line in matrix.read_text().splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        tag, scenario, *args = line.split()
        if not re.fullmatch(r"[a-z0-9]+-[0-9]+", tag) or tag in seen or len(args) % 2:
            raise ValueError(line)
        seen.add(tag)
        data = results.pop(tag) if results is not None else json.loads((source / (tag + ".json")).read_text())
        if not data["passed"] or data["scenario"] != scenario:
            raise ValueError(f"{tag} failed: {data}")
        for name, expected in zip(args[::2], args[1::2]):
            field, factor = {
                "--batch-kib": ("batchBytes", 1024), "--window-mib": ("windowBytes", 1048576),
                "--fetch-backoff-ms": ("fetchBackoffMs", 1), "--sink-ms": ("sinkMs", 1),
                "--phase-ms": ("phaseMs", 1), "--interval-ms": ("intervalMs", 1),
                "--target-ms": ("targetMs", 1), "--cpu-workers": ("cpuWorkers", 1),
            }.get(name, (name[2:], 1))
            if field == "timeout":
                continue
            value = expected.capitalize() if field == "compression" else int(expected) * factor
            if data[field] != value:
                raise ValueError(f"{tag} unexpected {field}")
        n = data["count"]
        if "phases" in data:
            assert_phases(tag, data)
        if "feedback" in data:
            assert_samples(tag, data)
        if data["confirmed"] != n or data["unique"] != n or any(
            data[k] for k in ("missing", "duplicates", "orderErrors", "invalid")
        ):
            raise ValueError(f"{tag} integrity error")
        if "partitionCount" in data:
            if (sum(data["partitionCount"]) != n or sum(data["partitionBytes"]) != data["payloadBytes"]
                    or sum(data["committedIncludingWarmup"]) != n + data["warmup"]
                    or sum(b["count"] for b in data["bySize"]) != n):
                raise ValueError(f"{tag} inconsistent partition totals")
        elif (data["effects"] != n or data["acknowledged"] != n or data["brokerBacklog"]
              or data["unackedMessages"] or data["expectedCents"] != data["appliedCents"]
              or data["redeliveries"] != data["idempotentSkips"]):
            raise ValueError(f"{tag} inconsistent subscription totals")
        yield {"tag": tag, **data}
    if not seen or results:
        raise ValueError("Empty matrix or unexpected archive entries")


def assert_phases(tag, data):
    phases = data["phases"]
    n = data["count"]
    if len(phases) != 3:
        raise ValueError(f"{tag} expected three phases")
    for i, phase in enumerate(phases, 1):
        if (phase["phase"] != i or phase["count"] != i * n // 3 - (i - 1) * n // 3
                or phase["delayMs"] != (data["phaseMs"] if i == 2 else 0)):
            raise ValueError(f"{tag} inconsistent phase {i}")
    for change in data["adjustments"]:
        if not data["adaptive"]:
            raise ValueError(f"{tag} unexpected tuning of fixed subscription")
        if "partitionCount" in data:
            if not (128 <= change["batchSize"] <= data["batch"]
                    and 262144 <= change["batchBytes"] <= data["batchBytes"]):
                raise ValueError(f"{tag} out of range batch")
        elif not 1 <= change["concurrency"] <= data["concurrency"]:
            raise ValueError(f"{tag} out of range concurrency")


def assert_samples(tag, data):
    if data["feedback"] and not data["adaptive"]:
        raise ValueError(f"{tag} feedback without adaptive mode")
    last = -float("inf")
    for sample in data["samples"]:
        if not data["feedback"] or sample["elapsedMs"] < last:
            raise ValueError(f"{tag} unexpected sample")
        last = sample["elapsedMs"]
        if (sample["backlog"] is not None and sample["backlog"] < 0
                or not sample["reason"] or sample["throughput"] < 0 or sample["meanDurationMs"] < 0
                or any(not 0 <= sample[k] <= 1 for k in ("cpuRatio", "memoryRatio", "gcPauseRatio"))):
            raise ValueError(f"{tag} invalid resource measurement")


def summarize(rows, out):
    groups = defaultdict(list)
    for row in rows:
        groups[row["tag"].split("-")[0]].append(row)
    fields = ["messagesPerSecond", "p50Ms", "p95Ms", "p99Ms", "seconds", "sendSeconds",
              "catchUpMs", "peakBacklog", "backlogAtPublishEnd", "cpuMs", "bytesPerMessage",
              "payloadBytesPerMessage", "payloadMiBPerSecond", "producerWireBytes", "peakWorkingSet",
              "generationMs", "committedSeconds", "batches", "peakBrokerBacklog"]
    if all("feedback" in row for row in rows):
        for row in rows:
            row["changes"] = sum(0 <= a["elapsedMs"] <= 1000 * row["seconds"] for a in row["adjustments"])
            for phase in row["phases"]:
                row["p99MsPhase" + str(phase["phase"])] = phase["p99Ms"]
        fields += ["changes", "p99MsPhase1", "p99MsPhase2", "p99MsPhase3"]
    with out.open("w", newline="") as stream:
        writer = csv.writer(stream, lineterminator="\n")
        writer.writerow(["group", "runs", "countTotal", "minRate", "maxRate", "minP99Ms", "maxP99Ms"]
                        + ["median_" + name for name in fields])
        for name, group in groups.items():
            rates = [r["messagesPerSecond"] for r in group]
            tails = [r["p99Ms"] for r in group]
            limits = (min(rates), max(rates), min(tails), max(tails))
            writer.writerow([name, len(group), sum(r["count"] for r in group)]
                            + [round(v, 3) for v in limits]
                            + [round(median(r[k] for r in group), 3)
                               if all(r.get(k) is not None for r in group) else "" for k in fields])
            print(f"{name:12} {len(group)} runs   {median(rates):8.0f} msg/s   "
                  f"P99 {median(tails):8.1f} ms [{min(tails):.1f}, {max(tails):.1f}]")
    print(f'{len(rows)} passed, {sum(r["count"] for r in rows):,} events, '
          f'{sum(r.get("redeliveries", 0) for r in rows):,} redeliveries')


if __name__ == "__main__":
    source = Path(sys.argv[1])
    folder = source.parent if source.is_file() else source
    matrix = Path(sys.argv[2]) if len(sys.argv) > 2 else folder / "matrix.txt"
    rows = list(read_runs(source, matrix))
    if source.is_dir():
        with (source / "runs.ndjson").open("w", newline="") as stream:
            for row in rows:
                stream.write(json.dumps(row, separators=(",", ":")) + "\n")
    summarize(rows, folder / "summary.csv")
