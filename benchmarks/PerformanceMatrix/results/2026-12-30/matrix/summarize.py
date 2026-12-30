#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Recompute the matrix + StoreScale comparison tables from the public CSVs only (stdlib).

Reads (same directory as this script, or --dir):
  matrix_batches.csv, matrix_runs.csv, storescale_runs.csv, storescale_rounds.csv, attempts.csv
Prints Markdown to stdout (no file is written).

Statistics blueprint (same as plan / 2026-12-29 results summarize.py):
  - n < 3: raw values only; otherwise median [min-max].
  - HV when (max-min) > median or (min > 0 and max >= 2*min).
  - nearest-rank P95 only when n >= 20 (no P95 here: n=3 per arm).
  - old/new comparison: pair within the same round (starry / old), take median per-round ratio [min-max],
    then equal-weight geometric mean across scenarios where the metric is defined (k/5).
"""
from __future__ import annotations

import argparse
import csv
import math
import statistics as st
import sys
from collections import defaultdict
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent

SCENARIOS = ["clone", "fleet", "index", "history", "large"]
VARIANTS = ["old", "starry"]
EXPECTED_CFG = {
    "clone": {"files": 10000, "size": 1024, "shape": "wide", "workers": 8, "lanes": 1, "dirty": 10},
    "fleet": {"files": 1000, "size": 8192, "shape": "wide", "workers": 8, "lanes": 4, "dirty": 10},
    "index": {"files": 10000, "size": 1024, "shape": "wide", "workers": 8, "lanes": 1, "dirty": 0},
    "history": {"files": 10000, "size": 1024, "shape": "wide", "workers": 8, "lanes": 1, "dirty": 10},
    "large": {"files": 1, "size": 104857600, "shape": "flat", "workers": 8, "lanes": 1, "dirty": 1},
}
EXPECTED_ROWS = {"clone": 1, "fleet": 1, "index": 1, "history": 2, "large": 2}

MATRIX_MS = ["fixture_ms", "initialize_ms", "cleanup_ms", "wall_ms", "cpu_ms", "open_ms", "edit_ms", "sync_ms",
             "load_ms", "hash_ms", "read_ms", "commit_ms", "publish_ms", "close_ms", "verify_ms", "reopen_ms",
             "plan_ms", "collect_ms", "restore_ms", "delivered_max_ms"]
MATRIX_COUNTERS = ["peak_bytes", "allocated_bytes", "index_alloc_bytes", "cloned_bytes", "copied_bytes",
                   "reference_limit_fallbacks", "sync_cloned_bytes", "sync_copied_bytes", "hashed_files",
                   "incremental_flag", "incremental_count", "journal_records", "scanned_directories",
                   "backup_unique_bytes", "gc_reclaimed_bytes"]
MATRIX_METRICS = MATRIX_MS + MATRIX_COUNTERS

STORE_MS = ["init_ms", "branch_ms", "change_ms", "diff_ms", "cold_ms", "reuse_prime_ms", "reuse_ms",
            "deferred_ms", "drain_ms", "cleanup_ms", "total_ms", "verify_ms", "wall_ms"]
STORE_COUNTERS = ["adopted", "recycled", "recycle_misses", "cold_rents", "reclaim_bytes", "diff_paths",
                  "verify_files"]
STORE_METRICS = STORE_MS + STORE_COUNTERS
STORESCALE_EXPECTED = [10000, 100000, 300000]


# ----------------------------------------------------------------------------- helpers

def read_csv(d: Path, name: str):
    p = d / name
    if not p.exists():
        return []
    with open(p, "r", encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def fnum(s):
    if s is None:
        return None
    t = str(s).strip()
    if t == "":
        return None
    try:
        v = float(t)
        return v if math.isfinite(v) else None
    except ValueError:
        return None


def inum(s):
    v = fnum(s)
    return int(v) if v is not None and v == int(v) else None


def stats(vals):
    v = sorted(x for x in vals if x is not None)
    n = len(v)
    if n == 0:
        return {"n": 0, "min": None, "median": None, "max": None, "p95": None, "hv": False}
    med = st.median(v)
    hv = n >= 3 and ((v[-1] - v[0]) > med or (v[0] > 0 and v[-1] >= 2 * v[0]))
    p95 = v[max(0, math.ceil(0.95 * n) - 1)] if n >= 20 else None
    return {"n": n, "min": v[0], "median": med, "max": v[-1], "p95": p95, "hv": hv}


def fmt_v(x, nd):
    if x is None:
        return "—"
    if nd == 0:
        return f"{x:.0f}"
    return f"{x:.{nd}f}"


def cell(vals, nd=3):
    s = stats(vals)
    if s["n"] == 0:
        return "—"
    if s["n"] < 3:
        return "raw[" + ", ".join(fmt_v(x, nd) for x in vals if x is not None) + f"] (n={s['n']})"
    out = f"{fmt_v(s['median'], nd)} [{fmt_v(s['min'], nd)}–{fmt_v(s['max'], nd)}]"
    if s["hv"]:
        out += " HV"
    if s["p95"] is not None:
        out += f" P95={fmt_v(s['p95'], nd)}"
    return out


def md(x):
    s = "" if x is None else str(x)
    return s.replace("|", "\\|").replace("\n", " ")


def table(headers, rows):
    out = ["| " + " | ".join(md(h) for h in headers) + " |",
           "| " + " | ".join("---" for _ in headers) + " |"]
    for r in rows:
        out.append("| " + " | ".join(md(c) for c in r) + " |")
    return "\n".join(out)


def trunc(s, n):
    s = "" if s is None else str(s)
    return s if len(s) <= n else s[: n - 1] + "…"


def nd_for(metric):
    return 3 if metric.endswith("_ms") else 0


def ratio_list(old_by_round, new_by_round):
    ratios = []
    for r in sorted(set(old_by_round) & set(new_by_round)):
        o, n = old_by_round[r], new_by_round[r]
        if o is None or n is None or o == 0:
            continue
        ratios.append(n / o)
    return ratios


def paired_median(ratios):
    return st.median(ratios) if ratios else None


# ----------------------------------------------------------------------------- main

def build(d: Path) -> str:
    mr = read_csv(d, "matrix_runs.csv")
    mb = read_csv(d, "matrix_batches.csv")
    sr = read_csv(d, "storescale_runs.csv")
    srounds = read_csv(d, "storescale_rounds.csv")
    att = read_csv(d, "attempts.csv")

    out = []
    A = out.append

    # ------------------------------------------------------------------ header / summary
    A("# Starry 0.3.0 · matrix · 同机旧版/新版 PerformanceMatrix 五场景对照 + StoreScale 统计")
    A("")
    A("> 本 Markdown 由同目录 `summarize.py` **仅读取公开 CSV**（Python 标准库）输出到 stdout；")
    A("> 不含本地路径、机器/卷/进程等本机身份或 ID；失败与未完整记录保留在 `attempts.csv` 与下文“失败与未完整”节。")
    A("")

    commits = defaultdict(set)
    for r in mr:
        if r.get("commit"):
            commits[r.get("variant", "")].add(r["commit"])
    commit_text = []
    if commits.get("old"):
        commit_text.append("old=旧版 " + "/".join(sorted(commits["old"])))
    if commits.get("starry"):
        commit_text.append("starry=新版 " + "/".join(sorted(commits["starry"])))
    A("- 版本：`old` = 旧版（FuFuReFS 0.2.0），`starry` = 新版（Starry 0.3.0）"
      + ("；commit：" + "；".join(commit_text) if commit_text else "；commit 列尚未导出"))
    A("- 来源为同机两个固定 Git 树的 PerformanceMatrix 原始计时和 Starry StoreScale 各三轮。")
    A("- 统计蓝图：n<3 只列原值；否则 中位 [min–max]；HV=(max−min)>median 或 (min>0 且 max≥2×min)；"
      "n≥20 才给最近秩 P95（本包每个臂 n=3，不列 P95）；配对比较用同轮 `starry/old` 比值的三轮中位，"
      "跨场景按同指标可用场景等权几何平均（k/5）。")
    A("")

    formal_batches = [b for b in mb if b.get("tier") == "formal"]
    formal_runs = [r for r in mr if r.get("tier") == "formal"]
    diag_runs = [r for r in mr if r.get("tier") == "diagnostic"]
    A("## 摘要")
    A("")
    if mb:
        if formal_batches:
            fb = formal_batches[-1]
            A(f"- PerformanceMatrix：正式批次 `{fb.get('batch')}`（30/30 已验证）；"
              f"其它完整批次 {sum(1 for b in mb if b.get('tier') == 'diagnostic')} 个记为 diagnostic，"
              f"未完整/失败批次 {sum(1 for b in mb if b.get('tier') == 'invalid')} 个"
              f"（另有未完整批次中个别 verified 单臂也标 diagnostic；明细见 §1、§4）。")
        else:
            A("- PerformanceMatrix：**尚无完整 formal 批次**（需要 3 轮 × 5 场景 × 2 版本 = 30 个 verified 原始 JSON）；等待 RUN/刷新。")
        A(f"- 原始 JSON：matrix_runs={len(mr)}（formal {len(formal_runs)} / diagnostic {len(diag_runs)}），batch={len(mb)}。")
    else:
        A("- PerformanceMatrix：尚无数据（原始矩阵 下无 compare.py 批次）；等待 RUN 后刷新 `export.py`。")
    if sr:
        ok_files = sorted({int(r["files_requested"]) for r in sr if r.get("tier") == "formal" and str(r.get("files_requested", "")).isdigit()})
        A(f"- StoreScale：日志 {len(sr)} 条；formal 任务 files={ok_files}；期望 {STORESCALE_EXPECTED}（最少 10k）。")
    else:
        A("- StoreScale：尚无 `storescale*-*.log` 日志；等待 `serial.py storescale10000/100000/300000` 后刷新。")
    A("")

    # ------------------------------------------------------------------ §1 matrix inventory
    A("## 1 · PerformanceMatrix 批次与数据清单")
    A("")
    if mb:
        rows_b = []
        for b in mb:
            rows_b.append([b.get("batch"), b.get("tier"), b.get("raw_json"), b.get("valid_runs"),
                           b.get("invalid_runs"), b.get("missing_runs"), b.get("complete"),
                           truncdetail(b.get("detail"), 180)])
        A(table(["batch", "tier", "raw_json", "valid_runs", "invalid_runs", "missing_runs", "complete", "detail"], rows_b))
        A("")
        A("- 期望：3 轮 × 5 场景 (clone/fleet/index/history/large) × 2 版本 (old/starry) = 30 个原始 JSON；"
          "`rounds=1, cache=250000, mode=Auto, copy_limit=0`（`两版驱动` 固定参数）。")
        A("- tier：最新完整 30/30 批次为 `formal`（统计只用它）；更早的完整批次为 `diagnostic`；未完整/有失败为 `invalid`；"
          "未完整/失败批次中个别通过验证的 arm 记 `diagnostic`（不进入 formal 统计）。")
    else:
        A("（尚无 matrix 批次文件；见 `attempts.csv` 或等待 RUN。）")
    A("")

    if formal_runs:
        # structure by (round, scenario, variant)
        by = {}
        dups = []
        for r in formal_runs:
            key = (str(r.get("round", "")), r.get("scenario", ""), r.get("variant", ""))
            if key in by:
                dups.append(key)
            by[key] = r
        A(f"正式批次：`{formal_batches[-1].get('batch')}`；formal arms = {len(formal_runs)}"
          + (f"；重复键 {dups}" if dups else "") + "。")
        A("")

        # --- config table + checks
        def col_all(scenario, col):
            return sorted({str(r.get(col, "")) for r in formal_runs if r.get("scenario") == scenario})

        check_rows = []

        def chk(name, ok, detail):
            check_rows.append([name, "PASS" if ok else "FAIL", detail])

        keys = [(str(rn), sc, v) for rn in (1, 2, 3) for sc in SCENARIOS for v in VARIANTS]
        missing_keys = [k for k in keys if k not in by]
        chk("3 轮 × 5 场景 × 2 版本 = 30 arms 齐全", len(formal_runs) == 30 and not missing_keys and not dups,
            f"n={len(formal_runs)}; missing={len(missing_keys)}; dup={len(dups)}")
        chk("全部 verified=1", all(str(r.get("verified", "")) == "1" for r in formal_runs),
            f"verified={sum(1 for r in formal_runs if r.get('verified') == '1')}/{len(formal_runs)}")
        cfg_ok = True
        cfg_bad = []
        for sc in SCENARIOS:
            exp = EXPECTED_CFG[sc]
            for r in formal_runs:
                if r.get("scenario") != sc:
                    continue
                if (inum(r.get("files")) != exp["files"] or inum(r.get("size")) != exp["size"]
                        or r.get("shape") != exp["shape"] or inum(r.get("workers")) != exp["workers"]
                        or inum(r.get("lanes")) != exp["lanes"] or inum(r.get("dirty")) != exp["dirty"]
                        or inum(r.get("rounds")) != 1 or inum(r.get("cache")) != 250000
                        or r.get("mode") != "Auto" or inum(r.get("copy_limit")) != 0):
                    cfg_ok = False
                    cfg_bad.append(f"{r.get('round')}-{sc}-{r.get('variant')}")
        chk("配置与 compare.py 一致（files/size/shape/workers/lanes/dirty/rounds=1/cache=250000/mode=Auto/copy_limit=0）",
            cfg_ok, "全部一致" if cfg_ok else "异常: " + ",".join(cfg_bad[:6]))
        input_ok = True
        input_detail = []
        for sc in SCENARIOS:
            dig = sorted({r.get("input", "") for r in formal_runs if r.get("scenario") == sc and r.get("input")})
            if len(dig) != 1:
                input_ok = False
            input_detail.append(f"{sc}={len(dig)}")
        chk("输入摘要：每场景 old==starry 且三轮一致（1 个 input 摘要）", input_ok, ", ".join(input_detail))
        rows_ok = True
        row_bad = []
        for sc in SCENARIOS:
            for r in formal_runs:
                if r.get("scenario") == sc and inum(r.get("rows_count")) != EXPECTED_ROWS[sc]:
                    rows_ok = False
                    row_bad.append(f"{r.get('round')}-{sc}-{r.get('variant')}")
        chk("每臂 rows_count 与场景一致（clone/fleet/index=1，history/large=2含lifecycle）",
            rows_ok, "全部一致" if rows_ok else "异常: " + ",".join(row_bad[:6]))
        A(table(["检查", "结果", "明细"], check_rows))
        A("")

        # order balance (info)
        orders = [r for r in formal_runs if str(r.get("order", "")) != ""]
        if orders:
            old_first = sum(1 for r in orders if r.get("variant") == "old" and str(r.get("order")) == "1")
            new_first = sum(1 for r in orders if r.get("variant") == "starry" and str(r.get("order")) == "1")
            A(f"- 运行顺序：有 order 记录 {len(orders)}/30；old 先跑 {old_first} 次，starry 先跑 {new_first} 次。")
        else:
            A("- 运行顺序：`summary.csv` 未提供 order 列（不影响配对统计；同轮成对）。")
        A("")

        # --- config table
        rows_cfg = []
        for sc in SCENARIOS:
            e = EXPECTED_CFG[sc]
            rows_cfg.append([sc, e["files"], e["size"], e["shape"], e["workers"], e["lanes"], e["dirty"],
                             EXPECTED_ROWS[sc], 3,
                             "; ".join(sorted({r.get("input", "")[:16] + "…" for r in formal_runs
                                               if r.get("scenario") == sc}))])
        A("**五场景配置与输入摘要（input 完整值见 matrix_runs.csv）**")
        A("")
        A(table(["场景", "files", "size(B)", "shape", "workers", "lanes", "dirty", "rows/臂", "轮数", "input 摘要前缀"], rows_cfg))
        A("")

        # metric value lookup
        vals = defaultdict(dict)  # (scenario, variant, metric) -> {round: float}
        for r in formal_runs:
            rn = str(r.get("round", ""))
            sc = r.get("scenario", "")
            var = r.get("variant", "")
            for m in MATRIX_METRICS:
                v = fnum(r.get(m))
                if v is not None:
                    vals[(sc, var, m)][rn] = v

        # --- headline: wall_ms
        A("### 1.1 总耗时 wall_ms（同轮配对，starry/old）")
        A("")
        rows_w = []
        for sc in SCENARIOS:
            o = vals.get((sc, "old", "wall_ms"), {})
            n = vals.get((sc, "starry", "wall_ms"), {})
            rr = ratio_list(o, n)
            med = paired_median(rr)
            direction = "—" if med is None else ("新版较小" if med < 1 else "新版较大" if med > 1 else "持平")
            rows_w.append([sc, cell(o.values(), 3), cell(n.values(), 3),
                           cell(rr, 4) if rr else "—", len(rr), direction])
        A(table(["场景", "old 旧版 ms", "starry 新版 ms", "三轮配对比值 starry/old", "n对", "方向"], rows_w))
        gm_wall = geometric_mean_of_scenarios(vals, "wall_ms")
        if gm_wall is not None:
            A("")
            A(f"- wall_ms 跨 5 场景等权几何平均（starry/old）：**{gm_wall:.4f}**（<1 表示新版总耗时更短；不构成因果或显著性结论）。")
        A("")

        # --- per-scenario details
        A("### 1.2 分场景指标对照（全部数值指标；比值定义 starry/old，<1 表示新版数值更小）")
        A("")
        for sc in SCENARIOS:
            rows_m = []
            for m in MATRIX_METRICS:
                o = vals.get((sc, "old", m), {})
                n = vals.get((sc, "starry", m), {})
                if not o and not n:
                    continue
                rr = ratio_list(o, n)
                nd = nd_for(m)
                med = paired_median(rr)
                direction = "—"
                if med is not None:
                    direction = ("新版较小" if med < 1 else "新版较大" if med > 1 else "持平")
                rows_m.append([m, cell(o.values(), nd), cell(n.values(), nd),
                               cell(rr, 4) if rr else "—", len(rr), direction])
            A(f"**场景 `{sc}`**（files={EXPECTED_CFG[sc]['files']}，size={EXPECTED_CFG[sc]['size']}，"
              f"shape={EXPECTED_CFG[sc]['shape']}，lanes={EXPECTED_CFG[sc]['lanes']}，dirty={EXPECTED_CFG[sc]['dirty']}）")
            A("")
            A(table(["指标", "old 旧版", "starry 新版", "三轮配对比值 starry/old", "n对", "方向"], rows_m))
            A("")

        # --- cross-scenario geometric mean table
        A("### 1.3 跨场景等权几何平均（同指标在可用场景上）")
        A("")
        rows_g = []
        gm_sort = []
        for idx, m in enumerate(MATRIX_METRICS):
            per_sc = {}
            for sc in SCENARIOS:
                rr = ratio_list(vals.get((sc, "old", m), {}), vals.get((sc, "starry", m), {}))
                if rr:
                    per_sc[sc] = st.median(rr)
            if len(per_sc) < 2:
                continue
            gm = None
            if all(v > 0 for v in per_sc.values()):
                gm = math.exp(sum(math.log(v) for v in per_sc.values()) / len(per_sc))
            lower = sum(1 for v in per_sc.values() if v < 1)
            higher = sum(1 for v in per_sc.values() if v > 1)
            same = len(per_sc) - lower - higher
            rows_g.append((len(per_sc), idx, [m, f"{len(per_sc)}/5", f"{gm:.4f}" if gm is not None else "N/A（含 0 比值）",
                                                lower, higher, same,
                                                ", ".join(f"{k}={v:.4f}" for k, v in per_sc.items())]))
        rows_g.sort(key=lambda t: (-t[0], t[1]))
        A(table(["指标", "场景数 k/5", "等权几何平均 starry/old", "新版较小场景数", "新版较大场景数", "持平", "各场景比值中位"],
                [r[2] for r in rows_g]))
        A("")
        A("> 仅有 1 个场景定义的指标（如 index 的 load/hash/read、clone 的 sync/cloned_bytes、fleet 的 delivered_max_ms）"
          "不做跨场景几何平均，见 §1.2 对应场景。")
        A("")
    elif mb:
        A("正式 30/30 批次尚未完成；有 diagnostic/invalid 记录时见 `matrix_runs.csv` / `attempts.csv`。")
        A("")

    # ------------------------------------------------------------------ §2 StoreScale
    A("## 2 · StoreScale 统计（新版本；StoreScale 日志）")
    A("")
    if not sr:
        A("尚无 `StoreScale 日志`（等待 `测量驱动 storescale10000/100000/300000` 运行后刷新）。")
        A("")
    else:
        rows_s = []
        for r in sr:
            rows_s.append([r.get("attempt"), r.get("tier"), r.get("task"), r.get("files_requested"),
                           r.get("status"), r.get("rc"), r.get("duration_s"), r.get("rounds_requested"),
                           r.get("rounds_observed"), r.get("fs"), r.get("block_clone"), r.get("cluster_bytes"),
                           r.get("dirs"), r.get("file_bytes"), r.get("diff_paths"), r.get("verify_files"),
                           r.get("median_row"), r.get("verified_all"), r.get("reuse_hit_all"), r.get("queued_all"),
                           truncdetail(r.get("detail"), 160)])
        A("### 2.1 日志任务清单（每行一条 log；最新成功为 formal，较早成功为 diagnostic，失败为 invalid）")
        A("")
        A(table(["attempt", "tier", "task", "files_req", "status", "rc", "dur_s", "rounds_req", "rounds_obs",
                 "fs", "block_clone", "cluster", "dirs", "file_bytes", "diff_paths", "verify_files",
                 "median_row", "verified_all", "reuse_hit_all", "queued_all", "detail"], rows_s))
        A("")

        formal_sr = [r for r in sr if r.get("tier") == "formal"]
        formal_by_files = {}
        for r in formal_sr:
            f = inum(r.get("files_requested"))
            if f is not None:
                formal_by_files[f] = r

        # rounds per formal attempt
        rnd = defaultdict(list)
        for r in srounds:
            if r.get("tier") != "formal":
                continue
            rnd[r.get("attempt")].append(r)
        for k in rnd:
            rnd[k].sort(key=lambda x: inum(x.get("round")) or 0)

        # coverage table
        cov_rows = []
        for f in STORESCALE_EXPECTED:
            r = formal_by_files.get(f)
            if r:
                state = "OK"
                note = f"attempt={r.get('attempt')}; rounds={r.get('rounds_observed')}; verified_all={r.get('verified_all')}"
            else:
                bad = [x for x in sr if inum(x.get("files_requested")) == f and x.get("tier") == "invalid"]
                state = "FAILED" if bad else "PENDING"
                note = ("invalid attempts=" + ",".join(x.get("attempt", "") for x in bad)) if bad else "尚未运行/无日志"
            cov_rows.append([f"storescale{f}", state, note])
        A("### 2.2 期望任务覆盖（serial.py：storescale10000 / 100000 / 300000，最少 10k）")
        A("")
        A(table(["任务", "状态", "说明"], cov_rows))
        A("")

        if formal_by_files:
            # metric stats per files
            stat_by = {}
            for f, run in formal_by_files.items():
                rows = rnd.get(run.get("attempt"), [])
                for m in STORE_METRICS:
                    stat_by[(f, m)] = [fnum(r.get(m)) for r in rows]

            A("### 2.3 规模统计（各任务三轮；格式：中位 [min–max]（HV））")
            A("")
            files_cols = [f for f in STORESCALE_EXPECTED if f in formal_by_files]
            extra = sorted(f for f in formal_by_files if f not in STORESCALE_EXPECTED)
            cols = files_cols + extra
            rows_sm = []
            for m in STORE_METRICS:
                row = [m]
                for f in cols:
                    runs = rnd.get(formal_by_files[f].get("attempt"), [])
                    row.append(cell(stat_by[(f, m)], nd_for(m)))
                row.append(",".join(str(len(rnd.get(formal_by_files[f].get("attempt"), []))) for f in cols))
                rows_sm.append(row)
            A(table(["指标"] + [f"files={f}" for f in cols] + ["n"], rows_sm))
            A("")

            # per-task identity / checks
            A("### 2.4 各任务元数据与一致性检查")
            A("")
            meta_rows = []
            for f in cols:
                r = formal_by_files[f]
                meta_rows.append([f, r.get("attempt"), r.get("fs"), r.get("block_clone"), r.get("cluster_bytes"),
                                  r.get("files"), r.get("dirs"), r.get("file_bytes"), r.get("diff_paths"),
                                  r.get("verify_files"), r.get("rounds_requested"), r.get("rounds_observed"),
                                  trunc(r.get("content_sha256", ""), 20), r.get("source_root", "")[:16] + "…",
                                  r.get("populate_ms"), r.get("median_total_ms"), r.get("median_wall_ms")])
            A(table(["files_req", "attempt", "fs", "block_clone", "cluster", "files", "dirs", "file_bytes",
                     "diff_paths", "verify_files", "rounds_req", "rounds_obs", "content_sha256",
                     "source_root", "populate_ms", "median_total_ms", "median_wall_ms"], meta_rows))
            A("")

            def run_checks(f):
                r = formal_by_files.get(f)
                if not r:
                    return None, None
                rows = rnd.get(r.get("attempt"), [])
                ms = []
                def add(name, ok, detail=""):
                    ms.append([name, "PASS" if ok else "FAIL", detail])
                add("formal 日志存在", True, f"attempt={r.get('attempt')}")
                rn = [inum(x.get("round")) for x in rows]
                add("rounds 完整（1..requested）", rn == list(range(1, (inum(r.get("rounds_requested")) or 0) + 1))
                    and len(rows) == inum(r.get("rounds_requested")), f"rounds={rn}")
                add("verified 全 True", str(r.get("verified_all")) == "1",
                    f"{sum(1 for x in rows if str(x.get('verified')).lower() in ('true', '1'))}/{len(rows)}")
                add("reuse_hit 全 True", str(r.get("reuse_hit_all")) == "1",
                    f"{sum(1 for x in rows if str(x.get('reuse_hit')).lower() in ('true', '1'))}/{len(rows)}")
                add("queued 全 True", str(r.get("queued_all")) == "1",
                    f"{sum(1 for x in rows if str(x.get('queued')).lower() in ('true', '1'))}/{len(rows)}")
                dp = sorted({str(x.get("diff_paths")) for x in rows})
                add("diff_paths 各轮一致且 = 1", dp == ["1"], f"diff_paths={dp}")
                digs = sorted({x.get("content_sha256", "") for x in rows if x.get("content_sha256")})
                add("content_sha256 各轮一致", len(digs) == 1,
                    f"n_digest={len(digs)}" + (f" {digs[0][:16]}…" if len(digs) == 1 else ""))
                ff = inum(r.get("files"))
                add("files==requested 且 dirs==ceil(files/100) 且 file_bytes=1024",
                    ff == f and inum(r.get("dirs")) == ((ff + 99) // 100 if ff else None)
                    and inum(r.get("file_bytes")) == 1024,
                    f"files={r.get('files')} dirs={r.get('dirs')} file_bytes={r.get('file_bytes')}")
                add("verify_files == files", inum(r.get("verify_files")) == ff,
                    f"verify_files={r.get('verify_files')} files={r.get('files')}")
                bc = sorted({str(x.get("block_clone")) for x in rows})
                add("block_clone 全 True", bc == ["True"], f"block_clone={bc}")
                fs = sorted({x.get("fs", "") for x in rows})
                add("fs 各轮一致", len(fs) == 1 and fs[0] != "", f"fs={fs}")
                med_t = [fnum(x.get("total_ms")) for x in rows]
                med_w = [fnum(x.get("wall_ms")) for x in rows]
                mt, mw = fnum(r.get("median_total_ms")), fnum(r.get("median_wall_ms"))
                calc_t, calc_w = st.median(med_t) if med_t else None, st.median(med_w) if med_w else None
                tol = 0.002
                ok_med = (mt is not None and calc_t is not None and abs(mt - calc_t) <= tol
                          and mw is not None and calc_w is not None and abs(mw - calc_w) <= tol)
                add("日志 median 行与三轮计算中位一致（total/wall，±0.002）", ok_med,
                    f"logged total={r.get('median_total_ms')} wall={r.get('median_wall_ms')}; "
                    f"calc total={calc_t:.3f} wall={calc_w:.3f}" if calc_t is not None and calc_w is not None else "calc missing")
                return ms, all(x[1] == "PASS" for x in ms)

            checks_by_files = {}
            for f in cols:
                ms, ok = run_checks(f)
                checks_by_files[f] = (ms, ok)
            # combined check table
            names = []
            for f in cols:
                for row in checks_by_files[f][0]:
                    if row[0] not in names:
                        names.append(row[0])
            comb = []
            for name in names:
                line = [name]
                for f in cols:
                    hit = next((x for x in checks_by_files[f][0] if x[0] == name), None)
                    line.append(hit[1] if hit else "—")
                comb.append(line)
            comb.append(["总体"] + ["PASS" if checks_by_files[f][1] else "FAIL" for f in cols])
            A(table(["检查项"] + [f"files={f}" for f in cols], comb))
            A("")
            # details for failures
            fail_details = []
            for f in cols:
                for row in checks_by_files[f][0]:
                    if row[1] != "PASS":
                        fail_details.append(f"- files={f}: {row[0]} — {row[2]}")
            if fail_details:
                A("StoreScale 未通过检查：")
                A("\n".join(fail_details))
                A("")
            expected_ok = all(f in formal_by_files and checks_by_files.get(f, (None, False))[1] for f in STORESCALE_EXPECTED)
            A(f"- StoreScale 覆盖判定：**{'PASS' if expected_ok else 'INCOMPLETE'}**"
              f"（期望 3 个任务 {STORESCALE_EXPECTED} 全部 formal 且检查通过；失败日志保留在 attempts.csv）。")
            A("")

    # ------------------------------------------------------------------ §3 attempts
    A("## 3 · 失败与未完整记录（attempts.csv，原样保留，不进入统计）")
    A("")
    if att:
        rows_a = []
        for a in att:
            rows_a.append([a.get("attempt_id"), a.get("source"), a.get("task"), a.get("scenario"),
                           a.get("variant"), a.get("round"), a.get("status"), a.get("rc"),
                           truncdetail(a.get("detail"), 260), a.get("error_type"), truncdetail(a.get("error_message"), 160)])
        A(table(["attempt_id", "source", "task", "scenario", "variant", "round", "status", "rc", "detail",
                 "error_type", "error_message"], rows_a))
        A("")
        raws = [a for a in att if a.get("error_raw")]
        if raws:
            A("原始错误片段（本地路径/身份已替换为 `<path>`/`<work>`/`<id>`）：")
            A("")
            for a in raws:
                A(f"- **{a.get('attempt_id')}** ({a.get('source')} {a.get('task') or a.get('scenario')}): "
                  f"`{truncdetail(a.get('error_raw'), 700)}`")
            A("")
    else:
        A("（无失败/未完整记录）")
        A("")

    # ------------------------------------------------------------------ §4 method & limits
    A("## 4 · 口径、脱敏、复算与限制")
    A("")
    A("**公开 CSV**")
    A("- `matrix_runs.csv`：每个已验证 PerformanceMatrix arm 一行（tier=formal/diagnostic）；"
      "含 compare.py 固定配置、`verified`、`input`（内容摘要）、进程 `fixture_ms/initialize_ms/cleanup_ms/wall_ms/cpu_ms/peak_bytes/allocated_bytes`、"
      "以及各场景操作耗时/计数（`*_ms`、`cloned_bytes` 等）。")
    A("- `matrix_batches.csv`：每次 compare.py 运行目录一行（valid/invalid/missing/complete/tier/detail）。")
    A("- `storescale_runs.csv` / `storescale_rounds.csv`：StoreScale 日志级/逐轮指标（files、dirs、各阶段 ms、计数、flags、"
      "`content_sha256` 摘要；不含日志 root、changed_path、本地路径）。")
    A("- `attempts.csv`：失败/未完整记录（matrix 解析失败/验证失败/缺失 JSON；storescale 失败/缺行/无 log）。")
    A("- 在本目录运行 `python -B summarize.py`，程序读取上述 CSV，输出 Markdown。")
    A("")
    A("**统计与比较**")
    A("- n<3 只列原值；否则 median [min–max]；HV=(max−min)>median 或 (min>0 且 max≥2×min)；n≥20 才列最近秩 P95（ceil(.95n) 位）。")
    A("- old/starry 按同一轮次配对：ratio = starry / old；取三轮 ratio 中位 [min–max]；跨场景等权几何平均仅在可用场景上计算并标 k/5。")
    A("- `wall_ms` 是完整进程墙钟（含 fixture/初始化/验证/清理）；`cpu_ms` 为进程累计 CPU；`peak_bytes`/`allocated_bytes` 为整进程值；"
      "各操作分段不可简单相加当作总耗时；StoreScale 的 `*_ms` 为日志 F3 精度。")
    A("- 每轮每场景交替新旧顺序。StoreScale 取 10,000、100,000 和 300,000 个文件，均三轮。")
    A("")
    A("**脱敏**")
    A("- 不导出：本地路径（盘符/UNC/主目录）、PID、卷/FILE_ID、租约/代/请求 ID、用户名、OS 构建串、绝对时间戳、StoreScale 日志的 root 路径、"
      "changed_path 相对路径；错误自由文本已消毒（路径→`<path>`、GUID→`<id>`、工作目录→`<work>`）。")
    A("- 保留：公开 Git 提交 SHA（old/starry 版本标识）、内容摘要（`input`/`content_sha256`/`source_root`）、文件系统类型（`fs`）与夹具规模字段。")
    A("")
    A("**限制**")
    A("- PerformanceMatrix 每臂 n=3（每轮独立进程、每进程 1 次重复）；无 P95（n<20）、无显著性/因果结论；HV 仅提示高方差；"
      "系统缓存未清空；不同场景与操作的计时边界不同，不能跨指标相加或互抵。")
    A("- old/starry 运行顺序按 `compare.py` 的 `(轮+场景)` 交替位决定：15 对中 old-first 8 对、starry-first 7 对（非每场景严格 ABBA/1:1）；同轮成对以减轻漂移。")
    A("- StoreScale 仅新版本单组任务（无旧版对照）；日志若未完成/失败只进 attempts，不补零；任务期望 10k/100k/300k。")
    A("- matrix 原始 JSON 由 compare.py 写盘；其失败中止时的部分 `summary.csv`/原始文件不完整，本导出按批次缺失/无效记录保留。")
    A("")
    return "\n".join(out) + "\n"


def truncdetail(s, n):
    return trunc(s, n) if s else ""


def geometric_mean_of_scenarios(vals, metric):
    meds = []
    for sc in SCENARIOS:
        rr = ratio_list(vals.get((sc, "old", metric), {}), vals.get((sc, "starry", metric), {}))
        if rr:
            m = st.median(rr)
            if m <= 0:
                return None
            meds.append(m)
    if len(meds) < 2:
        return None
    return math.exp(sum(math.log(x) for x in meds) / len(meds))


def main(argv=None):
    ap = argparse.ArgumentParser(description="Recompute matrix + StoreScale tables from public CSVs (stdout Markdown).")
    ap.add_argument("--dir", default=str(SCRIPT_DIR), help="directory containing the public CSV files (default: script directory)")
    args = ap.parse_args(argv)
    text = build(Path(args.dir).resolve())
    sys.stdout.write(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
