"""Recompute key figures from this directory with Python 3.9+ and no mounts."""

import csv
from collections import Counter, defaultdict
from math import ceil
from pathlib import Path
from statistics import geometric_mean, median

ROOT = Path(__file__).resolve().parent


def read(name):
    with (ROOT / name).open(encoding="utf-8", newline="") as stream:
        return list(csv.DictReader(stream))


def describe(values):
    values = sorted(map(float, values))
    n = len(values)
    if n < 3:
        return f"n={n} raw={values}"
    center = median(values)
    text = f"n={n} {center:.3f} [{values[0]:.3f}–{values[-1]:.3f}]"
    if values[-1] - values[0] > center or (values[0] > 0 and values[-1] >= 2 * values[0]):
        text += " HV"
    if n >= 20:
        text += f" P95={values[ceil(0.95 * n) - 1]:.3f}"
    return text


def pair():
    # Pair within a round, take the median per case/size, then weight cases equally.
    groups = defaultdict(dict)
    for row in read("pair/items.csv"):
        times = [float(row[f"r{i}_ms"]) / float(row[f"lf_r{i}_ms"]) for i in (1, 2, 3)]
        group = groups[row["arm"], row["scope"]]
        key = row["case"], row["size"]
        if key in group or key[0] == "FR1":
            raise ValueError(key)
        group[key] = median(times)
    for (arm, scope), group in groups.items():
        if len(group) != 26:
            raise ValueError((arm, scope, len(group)))
        print(arm, scope, f"{geometric_mean(group.values()):.6f}")

    for source, left, right in [("imports", "", "lf_"), ("logical", "logical_", "nomount_")]:
        ratios = defaultdict(list)
        for row in read(f"pair/{source}.csv"):
            if row.get("scope", "total") == "total":
                ratios[row["arm"]].append(median(
                    float(row[f"{left}r{i}_ms"]) / float(row[f"{right}r{i}_ms"]) for i in (1, 2, 3)
                ))
        for arm, values in ratios.items():
            print(source, arm, len(values), f"{geometric_mean(values):.6f}")

    shares = defaultdict(list)
    for row in read("pair/daemon-commits.csv"):
        if row["case"] == "W2" and int(row["cycle"]) > 1:
            shares[row["arm"], row["round"]].append(float(row["publish_ms"]) / float(row["commit_ms"]))
    for key, values in sorted(shares.items()):
        print(*key, "W2 publish/commit", f"{median(values):.2%}")


def turn():
    clients = read("turn/samples.csv")
    warm = Counter()
    times = defaultdict(list)
    for row in clients:
        if row["operation"] != "Sample":
            continue
        if row["phase"] == "conc":
            if row["side"] == "win":
                warm[row["warm"]] += 1
        else:
            state = {"1": "warm", "0": "cold", "": ""}[row["warm"]]
            times[row["phase"], row["arm"], state].append(row["cycle3_ms"])
    for key, values in times.items():
        print(*key, "cycle3_ms", describe(values))
    print("Windows concurrent rents", warm["0"], "cold", warm["1"], "warm")
    waves = defaultdict(list)
    for row in read("turn/waves.csv"):
        waves[row["side"], int(row["K"])].append(row)
    for (side, k), rows in waves.items():
        seconds = [float(r["active_span_ms"]) / 1000 for r in rows]
        completed = [int(r["ok_count"]) for r in rows]
        rates = [n / s for n, s in zip(completed, seconds)]
        print(side, k, "clients/s by wave", describe(rates),
              f"aggregate={sum(completed) / sum(seconds):.4f}",
              "retries", sum(int(r["retries"]) for r in rows))


def main():
    upstream = read("upstream/cases.csv")
    for version in ("new", "old"):
        print("upstream", version, Counter(r[f"{version}_status"] for r in upstream))
    pair()
    scale = defaultdict(list)
    for r in read("scale/rounds.csv"):
        if r["metric"] in {"startAll", "exportAll", "clone_plus_read"}:
            scale[r["grid"], r["arm"], r["metric"]].append(r["ms"])
    for key, values in sorted(scale.items()):
        print(*key, "ms", describe(values))
    turn()
    edits = defaultdict(list)
    for platform, metric in [("windows", "total_ms"), ("linux", "op_core_ms")]:
        for r in read(f"edits/{platform}.csv"):
            if r.get("selected", "True") == "True":
                key = (int(r["size"]) // 1048576, r["case"], platform, r["arm"], metric)
                edits[key].append(r[metric])
    for key, values in sorted(edits.items()):
        print(*key, "ms", describe(values))
    reads = defaultdict(list)
    for r in read("mixed/reads.csv"):
        reads[r["arm"]].append(r["read_ms"])
    for r in read("mixed/space.csv"):
        if r["stage"] == "final":
            size = int(r["physical_post_dedup_bytes"])
            print(r["arm"], size, "bytes", f"{int(r['canonical_logical_bytes']) / size:.3f}x",
                  "read_ms", describe(reads[r["arm"]]))
    matrix = read("platforms/matrix.csv")
    print(*matrix[0].keys(), sep="\t")
    for r in matrix:
        print(*r.values(), sep="\t")
    print("soak warm cycle3_ms", describe(r["cycle3_ms"] for r in read("soak/rounds.csv") if r["warm"] == "1"))


if __name__ == "__main__":
    main()
