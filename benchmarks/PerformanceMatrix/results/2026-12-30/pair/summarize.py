#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""summarize.py — 只用公开 CSV 的汇总/门槛判定 + README.md。

硬性约束：本脚本**只读取 export.py 生成的公开 CSV**（不读任何 raw JSON/JSONL、不读原始目录、不跑负载/
编译/WSL/R:），输出汇总 CSV 与 README.md。输入/输出均无路径、本机身份、唯一 ID。

覆盖：
  * pair（3 轮交错 LF --host vs Windows Cold）：27+3 分开（27 计划项=26 完整工作区含 W2 + FR1；3 导入组另算）；
    26 对齐等权几何平均（total / lifecycle=open+commit+close / with_prep=prep+total；每轮 + 三轮合并
    = 逐项三轮比值中位后再几何平均）；逐项 27 行（三段比值、中位比、方向、分段中位、缺失/失败保留）；
    导入 3 组；W2 首轮（cycle 1）与 2–20 中位（commit / exec+commit）；未过/缺失/未验证全保留，不补零。
  * publication W2（CLR / NativeAOT 分别判定；3 rounds × 3 modes × 20 cycles）：每格首轮与 2–20 中位；
    rpc 每轮 2–20 commit 中位 → 三轮中位 < 40 ms（两客户端分别、三轮齐全且格有效才算 pass=1）；
    private/legacy 仅参照；分段（private/legacy/rpc、cycle1/subsequent、各 phase）与失败全保留。
  * smoke（publication_smoke）只作为适配检查，单列且明确标注非正式，不进入正式统计/门槛。

用法（1 行）：
  python -B summarize.py [--data-dir DIR] [--out-dir DIR] [--target-ms 40]
"""
from __future__ import annotations

import argparse
import csv
import math
import statistics
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
MODES = ("private", "legacy", "rpc")
SIDES = ("lf_host", "cold")
TARGET_DEFAULT = 40.0

# ---------------------------------------------------------------------------
# Output schemas
# ---------------------------------------------------------------------------
SUMMARY_PAIR_ROUNDS_FIELDS = [
    "dataset", "official", "round", "label", "order", "manifest_present", "complete", "status",
    "lf_stage_rc", "verify_linux_rc", "verify_linux_ok", "cold_stage_rc", "finalize_rc",
    "lf_rows_ok", "cold_rows_ok", "lf_rows_verified", "cold_rows_verified",
    "lf_rows_missing", "cold_rows_missing", "lf_rows_failed", "cold_rows_failed",
    "lf_rows_not_verified", "cold_rows_not_verified", "init_groups_ok",
    "w2_cycles_lf_present", "w2_cycles_cold_present", "failures_count", "error_summary",
    "round_total_geomean", "round_lifecycle_geomean", "round_with_prep_geomean",
    "round_import_geomean", "round_fr1_ratio", "round_w2_med2_20_ratio",
]

SUMMARY_PAIR_GEO_FIELDS = [
    "metric", "scope", "n_expected", "n_r1", "n_r2", "n_r3", "r1_geomean", "r2_geomean",
    "r3_geomean", "n_cases_used_combined", "n_cases_complete_3_rounds", "combined_geomean",
    "complete", "excluded_cases", "status", "note",
]

SUMMARY_PAIR_CASE_FIELDS = [
    "case", "size", "kind", "row_index", "n_valid_rounds", "complete_3_rounds",
    "r1_ratio", "r2_ratio", "r3_ratio", "ratio_median", "ratio_min", "ratio_max", "direction",
    "r1_status", "r2_status", "r3_status", "lf_r1_total_ms", "cold_r1_total_ms",
    "lf_r2_total_ms", "cold_r2_total_ms", "lf_r3_total_ms", "cold_r3_total_ms",
    "lf_median_total_ms", "cold_median_total_ms", "lf_median_prep_ms", "cold_median_prep_ms",
    "lf_median_open_ms", "cold_median_open_ms", "lf_median_exec_ms", "cold_median_exec_ms",
    "lf_median_commit_ms", "cold_median_commit_ms", "lf_median_close_ms", "cold_median_close_ms",
    "lf_median_lifecycle_ms", "cold_median_lifecycle_ms", "lf_median_prep_total_ms",
    "cold_median_prep_total_ms", "fr1_file_equal", "failures_count",
]

SUMMARY_PAIR_IMPORTS_FIELDS = [
    "group", "expected_files", "expected_bytes", "n_valid_rounds", "complete_3_rounds",
    "r1_lf_operation_ms", "r1_cold_operation_ms", "r1_ratio",
    "r2_lf_operation_ms", "r2_cold_operation_ms", "r2_ratio",
    "r3_lf_operation_ms", "r3_cold_operation_ms", "r3_ratio",
    "ratio_median", "direction", "lf_median_operation_ms", "cold_median_operation_ms",
    "complete_status", "r1_status", "r2_status", "r3_status", "failures_count",
]

SUMMARY_PAIR_W2_FIELDS = [
    "scope", "round", "n_valid_rounds", "complete",
    "lf_first_commit_ms", "cold_first_commit_ms", "ratio_first",
    "lf_med2_20_commit_ms", "cold_med2_20_commit_ms", "ratio_med2_20",
    "lf_med2_20_exec_commit_ms", "cold_med2_20_exec_commit_ms", "ratio_med2_20_exec_commit",
    "lf_n_later", "cold_n_later", "lf_cycles_present", "cold_cycles_present",
    "lf_valid_rounds", "cold_valid_rounds", "status",
]

SUMMARY_PUB_CELL_FIELDS = [
    "dataset", "pub_tag", "client", "mode", "round", "present", "ok", "verified", "status", "reason",
    "cycles_requested", "cycles_present", "n_cycles_valid", "n_later", "cell_valid", "problems",
    "first_commit_ms", "med2_20_commit_ms", "min2_20_commit_ms", "max2_20_commit_ms",
    "med2_20_exec_ms", "med2_20_checkpoint_ms", "med2_20_publish_ms", "med2_20_rpc_ms",
    "med2_20_verify_ms", "prep_ms", "open_ms", "close_ms", "cell_wall_ms", "cell_wall_no_prep_ms",
]

SUMMARY_PUB_ACCEPT_FIELDS = [
    "dataset", "pub_tag", "client", "mode", "rounds_expected", "n_rounds_valid", "n_rounds_all",
    "round_medians_commit_ms", "round_medians_all_commit_ms", "median_commit_ms", "n_later_total",
    "median_first_cycle_ms", "median_exec_ms", "median_cell_wall_no_prep_ms",
    "target_ms", "target_pass", "pass_reason", "all_cells_valid", "status",
]

SUMMARY_PUB_COMPARE_FIELDS = ["dataset", "pub_tag", "scope", "metric", "numerator_ms", "denominator_ms", "ratio"]
SUMMARY_FAILURES_FIELDS = ["dataset", "area", "kind", "count", "sample_message"]


# ---------------------------------------------------------------------------
# CSV / numeric helpers
# ---------------------------------------------------------------------------
def read_csv(path: Path):
    if not path.is_file():
        return []
    with path.open("r", encoding="utf-8-sig", newline="") as fh:
        return [dict(r) for r in csv.DictReader(fh)]


def fnum(value):
    if value is None:
        return None
    text = str(value).strip()
    if not text:
        return None
    try:
        v = float(text)
    except ValueError:
        return None
    return v if math.isfinite(v) else None


def fint(value):
    v = fnum(value)
    return int(v) if v is not None else None


def fflag(value):
    low = str(value or "").strip().lower()
    if low in ("1", "true", "yes"):
        return 1
    if low in ("0", "false", "no"):
        return 0
    return None


def fmt(value) -> str:
    if value is None:
        return ""
    if isinstance(value, float):
        if not math.isfinite(value):
            return ""
        return format(value, ".15g")
    return str(value)


def write_csv(path: Path, fields, rows) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.DictWriter(fh, fields, lineterminator="\n", restval="", extrasaction="ignore")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: fmt(row.get(k)) if not isinstance(row.get(k), str) else row.get(k) for k in fields})


def median(values):
    vals = [v for v in values if v is not None and isinstance(v, (int, float)) and math.isfinite(v)]
    return float(statistics.median(vals)) if vals else None


def geomean(values):
    vals = [v for v in values if v is not None and isinstance(v, (int, float)) and math.isfinite(v) and v > 0]
    if not vals or len(vals) != len([v for v in values if v is not None]):
        return None
    return float(math.exp(math.fsum(math.log(v) for v in vals) / len(vals)))


def ratio(cold, lf):
    if cold is None or lf is None:
        return None
    if not (math.isfinite(cold) and math.isfinite(lf)) or lf <= 0 or cold <= 0:
        return None
    return cold / lf


def direction_of(ratios):
    vals = [r for r in ratios if r is not None]
    if not vals:
        return "missing"
    if all(abs(r - 1.0) <= 1e-12 for r in vals):
        return "tie"
    if all(r >= 1.0 for r in vals) and any(r > 1.0 for r in vals):
        return "lf_host_faster"
    if all(r <= 1.0 for r in vals) and any(r < 1.0 for r in vals):
        return "cold_faster"
    return "mixed"


def md_escape(value) -> str:
    return str(value if value is not None else "").replace("|", "\\|").replace("\n", " ")


def md_table(headers, rows) -> list[str]:
    out = ["| " + " | ".join(md_escape(h) for h in headers) + " |",
           "| " + " | ".join("---" for _ in headers) + " |"]
    for row in rows:
        out.append("| " + " | ".join(md_escape(v) for v in row) + " |")
    out.append("")
    return out


# ---------------------------------------------------------------------------
# Pair summaries
# ---------------------------------------------------------------------------
def pair_case_key(row):
    return f"{row.get('case', '')}/{row.get('size', '')}"


def summarize_pair(data_dir: Path, failures):
    rounds_rows = [r for r in read_csv(data_dir / "pair_rounds.csv") if r.get("dataset") == "pair_formal"]
    cases_rows = [r for r in read_csv(data_dir / "pair_cases.csv") if r.get("dataset") == "pair_formal"]
    init_rows = [r for r in read_csv(data_dir / "pair_init.csv") if r.get("dataset") == "pair_formal"]
    w2_rows = [r for r in read_csv(data_dir / "pair_w2_cycles.csv") if r.get("dataset") == "pair_formal"]

    official_rounds = sorted({fint(r.get("round")) for r in rounds_rows
                              if fflag(r.get("official")) == 1 and fint(r.get("round")) is not None})
    off_cases = [r for r in cases_rows if fflag(r.get("official")) == 1 and fint(r.get("round")) in official_rounds]
    off_init = [r for r in init_rows if fflag(r.get("official")) == 1 and fint(r.get("round")) in official_rounds]
    off_w2 = [r for r in w2_rows if fflag(r.get("official")) == 1 and fint(r.get("round")) in official_rounds]

    # case order from plan row_index
    order_map = {}
    for r in off_cases:
        key = pair_case_key(r)
        idx = fint(r.get("row_index"))
        if idx is not None and key not in order_map:
            kind = "fr1" if str(r.get("case")) == "FR1" else "workspace26"
            order_map[key] = (idx, kind, r.get("input", ""))
    case_order = sorted(order_map.items(), key=lambda kv: kv[1][0])
    if not case_order:
        keys = sorted({pair_case_key(r) for r in off_cases})
        case_order = [(k, (i + 1, "fr1" if k.startswith("FR1/") else "workspace26", ""))
                      for i, k in enumerate(keys)]
    case_by_round = {}
    for r in off_cases:
        key = (fint(r.get("round")), r.get("side"), pair_case_key(r))
        case_by_round.setdefault(key, r)

    def get_case(rnd, side, key):
        return case_by_round.get((rnd, side, key))

    def side_valid(row):
        return (row is not None and fflag(row.get("present")) == 1
                and row.get("status") == "ok" and fflag(row.get("verified")) == 1)

    def case_round_status(rnd, key):
        lf = get_case(rnd, "lf_host", key)
        cold = get_case(rnd, "cold", key)
        ls = lf.get("status", "missing") if lf else "missing"
        cs = cold.get("status", "missing") if cold else "missing"
        if ls == "ok" and cs == "ok":
            return "ok", lf, cold
        return f"lf={ls};cold={cs}", lf, cold

    # per-case round ratios / values
    per_case = {}
    for key, (idx, kind, inp) in case_order:
        entry = {"key": key, "case": key.split("/", 1)[0], "size": key.split("/", 1)[1] if "/" in key else "",
                 "kind": kind, "index": idx, "rounds": {}}
        for rnd in official_rounds:
            status, lf, cold = case_round_status(rnd, key)
            lf_ok = side_valid(lf)
            cold_ok = side_valid(cold)
            total_key = "call_ms" if kind == "fr1" else "total_ms"
            lf_total = fnum(lf.get(total_key)) if lf else None
            cold_total = fnum(cold.get(total_key)) if cold else None
            if kind == "fr1" and lf_total is None and lf is not None:
                lf_total = fnum(lf.get("total_ms"))
            if kind == "fr1" and cold_total is None and cold is not None:
                cold_total = fnum(cold.get("total_ms"))
            valid = lf_ok and cold_ok and lf_total is not None and cold_total is not None and lf_total > 0 and cold_total > 0
            entry["rounds"][rnd] = {
                "status": status, "lf_valid": lf_ok, "cold_valid": cold_ok, "valid": valid,
                "ratio": ratio(cold_total, lf_total) if valid else None,
                "lf_total": lf_total, "cold_total": cold_total,
                "lf_lifecycle": fnum(lf.get("lifecycle_ms")) if lf else None,
                "cold_lifecycle": fnum(cold.get("lifecycle_ms")) if cold else None,
                "lf_prep_total": fnum(lf.get("prep_total_ms")) if lf else None,
                "cold_prep_total": fnum(cold.get("prep_total_ms")) if cold else None,
                "lf_prep": fnum(lf.get("prep_ms")) if lf else None,
                "cold_prep": fnum(cold.get("prep_ms")) if cold else None,
                "lf_open": fnum(lf.get("open_ms")) if lf else None,
                "cold_open": fnum(cold.get("open_ms")) if cold else None,
                "lf_exec": fnum(lf.get("exec_ms")) if lf else None,
                "cold_exec": fnum(cold.get("exec_ms")) if cold else None,
                "lf_commit": fnum(lf.get("commit_ms")) if lf else None,
                "cold_commit": fnum(cold.get("commit_ms")) if cold else None,
                "lf_close": fnum(lf.get("close_ms")) if lf else None,
                "cold_close": fnum(cold.get("close_ms")) if cold else None,
            }
        per_case[key] = entry

    fail_counts = {}
    for f in failures:
        if f.get("dataset") == "pair_formal" and f.get("area") == "pair_case":
            key = f"{f.get('case', '')}/{f.get('size', '')}"
            fail_counts[key] = fail_counts.get(key, 0) + 1

    # summary_pair_cases.csv
    summary_cases = []
    for key, (idx, kind, inp) in case_order:
        pc = per_case[key]
        ratios = [pc["rounds"].get(rnd, {}).get("ratio") for rnd in official_rounds]
        vals = [r for r in ratios if r is not None]
        med_ratio = median(vals) if vals else None
        row = {
            "case": pc["case"], "size": pc["size"], "kind": kind, "row_index": idx,
            "n_valid_rounds": len(vals), "complete_3_rounds": "1" if len(vals) == 3 else "0",
            "ratio_median": med_ratio,
            "ratio_min": min(vals) if vals else None, "ratio_max": max(vals) if vals else None,
            "direction": direction_of(vals),
            "fr1_file_equal": (get_case(1, "lf_host", key) or {}).get("fr1_file_equal", "") if kind == "fr1" else "",
            "failures_count": fail_counts.get(key, 0),
        }
        for i, rnd in enumerate(official_rounds[:3], 1):
            rd = pc["rounds"].get(rnd, {})
            row[f"r{i}_ratio"] = rd.get("ratio")
            row[f"r{i}_status"] = rd.get("status", "missing")
            row[f"lf_r{i}_total_ms"] = rd.get("lf_total")
            row[f"cold_r{i}_total_ms"] = rd.get("cold_total")
        round_dicts = [pc["rounds"].get(rnd, {}) for rnd in official_rounds]
        def med_field(name):
            return median([d.get(name) for d in round_dicts if d.get("valid")])
        row.update({
            "lf_median_total_ms": med_field("lf_total"), "cold_median_total_ms": med_field("cold_total"),
            "lf_median_prep_ms": med_field("lf_prep"), "cold_median_prep_ms": med_field("cold_prep"),
            "lf_median_open_ms": med_field("lf_open"), "cold_median_open_ms": med_field("cold_open"),
            "lf_median_exec_ms": med_field("lf_exec"), "cold_median_exec_ms": med_field("cold_exec"),
            "lf_median_commit_ms": med_field("lf_commit"), "cold_median_commit_ms": med_field("cold_commit"),
            "lf_median_close_ms": med_field("lf_close"), "cold_median_close_ms": med_field("cold_close"),
            "lf_median_lifecycle_ms": med_field("lf_lifecycle"), "cold_median_lifecycle_ms": med_field("cold_lifecycle"),
            "lf_median_prep_total_ms": med_field("lf_prep_total"), "cold_median_prep_total_ms": med_field("cold_prep_total"),
        })
        summary_cases.append(row)

    # geometric summaries over 26 aligned workspaces (exclude FR1)
    workspace_keys = [k for k, (i, kind, inp) in case_order if kind == "workspace26"]
    def geo_metric(metric_field_lf, metric_field_cold, keys, expected_n, scope, metric_name, note=""):
        per_round = {}
        for rnd in official_rounds:
            ratios, missing = [], []
            for key in keys:
                rd = per_case.get(key, {}).get("rounds", {}).get(rnd)
                if rd and rd.get("valid"):
                    r = ratio(rd.get(metric_field_cold), rd.get(metric_field_lf))
                else:
                    r = None
                if r is None:
                    missing.append(key)
                else:
                    ratios.append(r)
            per_round[rnd] = {"n": len(ratios), "geo": geomean(ratios) if ratios else None, "missing": missing}
        combined_ratios, complete3, used = {}, 0, []
        excluded = []
        for key in keys:
            rr = []
            for rnd in official_rounds[:3]:
                rd = per_case.get(key, {}).get("rounds", {}).get(rnd)
                r = ratio(rd.get(metric_field_cold), rd.get(metric_field_lf)) if rd and rd.get("valid") else None
                if r is not None:
                    rr.append(r)
            if rr:
                combined_ratios[key] = median(rr)
                used.append(key)
                if len(rr) == 3:
                    complete3 += 1
                else:
                    excluded.append(key)
            else:
                excluded.append(key)
        combined_geo = geomean(list(combined_ratios.values())) if combined_ratios else None
        complete = (len(used) == expected_n and complete3 == expected_n)
        return {
            "metric": metric_name, "scope": scope, "n_expected": expected_n,
            "n_r1": per_round.get(official_rounds[0], {}).get("n", 0) if len(official_rounds) >= 1 else 0,
            "n_r2": per_round.get(official_rounds[1], {}).get("n", 0) if len(official_rounds) >= 2 else 0,
            "n_r3": per_round.get(official_rounds[2], {}).get("n", 0) if len(official_rounds) >= 3 else 0,
            "r1_geomean": per_round.get(official_rounds[0], {}).get("geo") if len(official_rounds) >= 1 else None,
            "r2_geomean": per_round.get(official_rounds[1], {}).get("geo") if len(official_rounds) >= 2 else None,
            "r3_geomean": per_round.get(official_rounds[2], {}).get("geo") if len(official_rounds) >= 3 else None,
            "n_cases_used_combined": len(used), "n_cases_complete_3_rounds": complete3,
            "combined_geomean": combined_geo,
            "complete": "1" if complete else "0",
            "excluded_cases": ";".join(excluded),
            "status": "ok" if complete else ("partial" if used else "missing"),
            "note": note,
        }

    geo_rows = []
    if len(official_rounds) >= 1:
        geo_rows.append(geo_metric("lf_total", "cold_total", workspace_keys, 26,
                                   "26 aligned full workspaces (equal weight, excludes FR1)",
                                   "total_geomean", "total = open+exec+commit+close"))
        geo_rows.append(geo_metric("lf_lifecycle", "cold_lifecycle", workspace_keys, 26,
                                   "26 aligned full workspaces (equal weight, excludes FR1)",
                                   "lifecycle_geomean", "lifecycle = open+commit+close (total - exec)"))
        geo_rows.append(geo_metric("lf_prep_total", "cold_prep_total", workspace_keys, 26,
                                   "26 aligned full workspaces (equal weight, excludes FR1)",
                                   "with_prep_geomean", "with_prep = prep + total"))
    else:
        for metric_name, note in (("total_geomean", "total = open+exec+commit+close"),
                                  ("lifecycle_geomean", "lifecycle = open+commit+close (total - exec)"),
                                  ("with_prep_geomean", "with_prep = prep + total")):
            geo_rows.append({"metric": metric_name, "scope": "26 aligned full workspaces (equal weight, excludes FR1)",
                             "n_expected": 26, "complete": "0", "status": "missing",
                             "excluded_cases": ";".join(workspace_keys), "note": note})

    # FR1 special row
    fr1_keys = [k for k, (i, kind, inp) in case_order if kind == "fr1"]
    fr1_row = {"metric": "fr1_direct_read_ratio", "scope": "FR1 single case (not in geomean)",
               "n_expected": 1, "complete": "0", "status": "missing", "excluded_cases": "",
               "note": "direct read call_ms; cold/lf_host"}
    if fr1_keys and official_rounds:
        fr1_key = fr1_keys[0]
        rvals = []
        for i, rnd in enumerate(official_rounds[:3], 1):
            rd = per_case[fr1_key]["rounds"].get(rnd)
            r = rd.get("ratio") if rd and rd.get("valid") else None
            fr1_row[f"n_r{i}"] = 1 if r is not None else 0
            fr1_row[f"r{i}_geomean"] = r
            if r is not None:
                rvals.append(r)
        fr1_row["n_cases_used_combined"] = len(rvals)
        fr1_row["n_cases_complete_3_rounds"] = 1 if len(rvals) == 3 else 0
        fr1_row["combined_geomean"] = median(rvals) if rvals else None
        fr1_row["complete"] = "1" if len(rvals) == 3 else "0"
        fr1_row["status"] = "ok" if len(rvals) == 3 else ("partial" if rvals else "missing")
    geo_rows.append(fr1_row)

    # imports (3 groups)
    groups_order = []
    for r in off_init:
        g = r.get("group")
        if g and g not in groups_order:
            groups_order.append(g)
    import_summary_rows = []
    import_ratio_by_round = {rnd: {} for rnd in official_rounds}
    for group in groups_order:
        row = {"group": group, "expected_files": None, "expected_bytes": None}
        rvals = []
        lf_ops, cold_ops = [], []
        statuses = []
        for i, rnd in enumerate(official_rounds[:3], 1):
            item = next((r for r in off_init if fint(r.get("round")) == rnd and r.get("group") == group), None)
            if item is None:
                statuses.append("missing")
                row[f"r{i}_status"] = "missing"
                continue
            if row["expected_files"] is None:
                row["expected_files"] = fint(item.get("files"))
                row["expected_bytes"] = fint(item.get("bytes"))
            lf_op = fnum(item.get("lf_operation_ms"))
            cold_op = fnum(item.get("cold_operation_ms"))
            ok = (fflag(item.get("lf_verified")) == 1 and fflag(item.get("cold_verified")) == 1
                  and item.get("status") == "ok" and lf_op is not None and cold_op is not None
                  and lf_op > 0 and cold_op > 0)
            rr = ratio(cold_op, lf_op) if ok else None
            row[f"r{i}_lf_operation_ms"] = lf_op
            row[f"r{i}_cold_operation_ms"] = cold_op
            row[f"r{i}_ratio"] = rr
            row[f"r{i}_status"] = item.get("status", "missing")
            statuses.append(item.get("status", "missing"))
            if rr is not None:
                rvals.append(rr)
                import_ratio_by_round[rnd][group] = rr
            if ok:
                lf_ops.append(lf_op)
                cold_ops.append(cold_op)
        row.update({
            "n_valid_rounds": len(rvals), "complete_3_rounds": "1" if len(rvals) == 3 else "0",
            "ratio_median": median(rvals) if rvals else None, "direction": direction_of(rvals),
            "lf_median_operation_ms": median(lf_ops), "cold_median_operation_ms": median(cold_ops),
            "complete_status": "ok" if len(rvals) == 3 else ("partial" if rvals else "missing"),
        })
        import_summary_rows.append(row)
    # import geomean row
    imp_geo = {"metric": "import_operation_geomean", "scope": "3 import groups (equal weight)",
               "n_expected": 3, "complete": "0", "status": "missing", "excluded_cases": "",
               "note": "operation_ms; cold/lf_host"}
    for i, rnd in enumerate(official_rounds[:3], 1):
        vals = list(import_ratio_by_round.get(rnd, {}).values())
        imp_geo[f"n_r{i}"] = len(vals)
        imp_geo[f"r{i}_geomean"] = geomean(vals) if vals else None
    combined_imp, imp_complete = [], 0
    for group in groups_order:
        rr = []
        for rnd in official_rounds[:3]:
            r = import_ratio_by_round.get(rnd, {}).get(group)
            if r is not None:
                rr.append(r)
        if rr:
            combined_imp.append(median(rr))
            if len(rr) == 3:
                imp_complete += 1
    imp_geo["n_cases_used_combined"] = len(combined_imp)
    imp_geo["n_cases_complete_3_rounds"] = imp_complete
    imp_geo["combined_geomean"] = geomean(combined_imp) if combined_imp else None
    imp_geo["complete"] = "1" if (len(combined_imp) == 3 and imp_complete == 3) else "0"
    imp_geo["status"] = "ok" if imp_geo["complete"] == "1" else ("partial" if combined_imp else "missing")
    imp_geo["excluded_cases"] = ";".join(g for g in groups_order if g not in
                                         [g for g in groups_order for rnd in official_rounds[:3]
                                          if g in import_ratio_by_round.get(rnd, {})])
    geo_rows.append(imp_geo)

    # W2 cycles -> per-round/combined stats
    w2_by_cycle = {}
    for r in off_w2:
        rnd = fint(r.get("round"))
        cyc = fint(r.get("cycle"))
        if rnd is not None and cyc is not None:
            w2_by_cycle[(rnd, r.get("side"), cyc)] = r
    w2_stats = {}
    for rnd in official_rounds:
        for side in SIDES:
            cycles = [w2_by_cycle.get((rnd, side, i)) for i in range(1, 21)]
            present = [c for c in cycles if c is not None and fflag(c.get("cycle_present")) == 1]
            first = None
            if cycles[0] is not None and fflag(cycles[0].get("cycle_present")) == 1:
                first = fnum(cycles[0].get("commit_ms"))
            later = []
            later_ec = []
            for c in present:
                cyc_no = fint(c.get("cycle"))
                if cyc_no is None or cyc_no < 2:
                    continue
                cm = fnum(c.get("commit_ms"))
                if cm is not None:
                    later.append(cm)
                    ex = fnum(c.get("exec_ms"))
                    if ex is not None:
                        later_ec.append(ex + cm)
            case_row = get_case(rnd, side, "W2/20 cycles")
            case_ok = side_valid(case_row)
            valid = case_ok and len(present) == 20 and first is not None and len(later) == 19
            w2_stats[(rnd, side)] = {
                "first": first, "med": median(later) if later else None,
                "med_ec": median(later_ec) if later_ec else None,
                "n_later": len(later), "cycles_present": len(present), "valid": valid,
            }
    w2_summary = []
    for rnd in official_rounds:
        lf = w2_stats.get((rnd, "lf_host"), {})
        cold = w2_stats.get((rnd, "cold"), {})
        both_valid = bool(lf.get("valid") and cold.get("valid"))
        w2_summary.append({
            "scope": f"round{rnd}", "round": rnd, "n_valid_rounds": 1 if both_valid else 0,
            "complete": "1" if both_valid else "0",
            "lf_first_commit_ms": lf.get("first"), "cold_first_commit_ms": cold.get("first"),
            "ratio_first": ratio(cold.get("first"), lf.get("first")) if both_valid else None,
            "lf_med2_20_commit_ms": lf.get("med"), "cold_med2_20_commit_ms": cold.get("med"),
            "ratio_med2_20": ratio(cold.get("med"), lf.get("med")) if both_valid else None,
            "lf_med2_20_exec_commit_ms": lf.get("med_ec"), "cold_med2_20_exec_commit_ms": cold.get("med_ec"),
            "ratio_med2_20_exec_commit": ratio(cold.get("med_ec"), lf.get("med_ec")) if both_valid else None,
            "lf_n_later": lf.get("n_later", 0), "cold_n_later": cold.get("n_later", 0),
            "lf_cycles_present": lf.get("cycles_present", 0), "cold_cycles_present": cold.get("cycles_present", 0),
            "lf_valid_rounds": 1 if lf.get("valid") else 0, "cold_valid_rounds": 1 if cold.get("valid") else 0,
            "status": "ok" if both_valid else "incomplete",
        })
    if official_rounds:
        lf_valid_rounds = [r for r in official_rounds if w2_stats.get((r, "lf_host"), {}).get("valid")]
        cold_valid_rounds = [r for r in official_rounds if w2_stats.get((r, "cold"), {}).get("valid")]
        both_valid_rounds = [r for r in official_rounds if r in lf_valid_rounds and r in cold_valid_rounds]
        def med_for(stat_key, rounds_list, side):
            return median([w2_stats.get((r, side), {}).get(stat_key) for r in rounds_list]) if rounds_list else None
        lf_first = med_for("first", lf_valid_rounds, "lf_host")
        cold_first = med_for("first", cold_valid_rounds, "cold")
        lf_med = med_for("med", lf_valid_rounds, "lf_host")
        cold_med = med_for("med", cold_valid_rounds, "cold")
        lf_ec = med_for("med_ec", lf_valid_rounds, "lf_host")
        cold_ec = med_for("med_ec", cold_valid_rounds, "cold")
        complete = len(lf_valid_rounds) == 3 and len(cold_valid_rounds) == 3
        w2_summary.append({
            "scope": "combined", "round": "", "n_valid_rounds": len(both_valid_rounds),
            "complete": "1" if complete else "0",
            "lf_first_commit_ms": lf_first, "cold_first_commit_ms": cold_first,
            "ratio_first": ratio(cold_first, lf_first) if complete else None,
            "lf_med2_20_commit_ms": lf_med, "cold_med2_20_commit_ms": cold_med,
            "ratio_med2_20": ratio(cold_med, lf_med) if complete else None,
            "lf_med2_20_exec_commit_ms": lf_ec, "cold_med2_20_exec_commit_ms": cold_ec,
            "ratio_med2_20_exec_commit": ratio(cold_ec, lf_ec) if complete else None,
            "lf_n_later": sum(w2_stats.get((r, "lf_host"), {}).get("n_later", 0) for r in lf_valid_rounds),
            "cold_n_later": sum(w2_stats.get((r, "cold"), {}).get("n_later", 0) for r in cold_valid_rounds),
            "lf_cycles_present": sum(w2_stats.get((r, "lf_host"), {}).get("cycles_present", 0) for r in lf_valid_rounds),
            "cold_cycles_present": sum(w2_stats.get((r, "cold"), {}).get("cycles_present", 0) for r in cold_valid_rounds),
            "lf_valid_rounds": len(lf_valid_rounds), "cold_valid_rounds": len(cold_valid_rounds),
            "status": "ok" if complete else "incomplete",
        })
    # W2 cycles summary table (public cycles rows preserved)
    w2_cycles_summary = []
    for r in off_w2:
        w2_cycles_summary.append({
            "round": r.get("round"), "side": r.get("side"), "cycle": r.get("cycle"),
            "stage": r.get("stage"), "cycle_present": r.get("cycle_present"),
            "exec_ms": r.get("exec_ms"), "commit_ms": r.get("commit_ms"),
            "checkpoint_ms": r.get("checkpoint_ms"), "publish_ms": r.get("publish_ms"),
            "incremental": r.get("incremental"), "changed_paths": r.get("changed_paths"),
            "hashed_files": r.get("hashed_files"), "reused_hashes": r.get("reused_hashes"),
            "scanned_directories": r.get("scanned_directories"),
            "fallback_reason": r.get("fallback_reason"),
        })

    # rounds summary (official + retry attempts retained)
    geo_by_round = {}
    for rnd in official_rounds:
        geo_by_round[rnd] = {}
    def round_geo(metric_name, rnd):
        if metric_name == "total_geomean":
            vals = [per_case[k]["rounds"][rnd]["ratio"] for k in workspace_keys
                    if k in per_case and per_case[k]["rounds"].get(rnd, {}).get("ratio") is not None]
        elif metric_name == "lifecycle_geomean":
            vals = [ratio(per_case[k]["rounds"][rnd].get("cold_lifecycle"), per_case[k]["rounds"][rnd].get("lf_lifecycle"))
                    for k in workspace_keys if per_case.get(k, {}).get("rounds", {}).get(rnd, {}).get("valid")]
            vals = [v for v in vals if v is not None]
        elif metric_name == "with_prep_geomean":
            vals = [ratio(per_case[k]["rounds"][rnd].get("cold_prep_total"), per_case[k]["rounds"][rnd].get("lf_prep_total"))
                    for k in workspace_keys if per_case.get(k, {}).get("rounds", {}).get(rnd, {}).get("valid")]
            vals = [v for v in vals if v is not None]
        elif metric_name == "import_geomean":
            vals = list(import_ratio_by_round.get(rnd, {}).values())
        elif metric_name == "fr1_ratio":
            vals = [per_case[k]["rounds"][rnd].get("ratio") for k in fr1_keys
                    if k in per_case and per_case[k]["rounds"].get(rnd, {}).get("ratio") is not None]
        else:
            vals = []
        return geomean(vals) if vals else None
    summary_rounds = []
    for r in rounds_rows:
        rnd = fint(r.get("round"))
        official = fflag(r.get("official")) == 1
        out = {k: r.get(k, "") for k in SUMMARY_PAIR_ROUNDS_FIELDS}
        if official and rnd in official_rounds:
            out["round_total_geomean"] = round_geo("total_geomean", rnd)
            out["round_lifecycle_geomean"] = round_geo("lifecycle_geomean", rnd)
            out["round_with_prep_geomean"] = round_geo("with_prep_geomean", rnd)
            out["round_import_geomean"] = round_geo("import_geomean", rnd)
            out["round_fr1_ratio"] = round_geo("fr1_ratio", rnd)
            w2r = next((x for x in w2_summary if x.get("scope") == f"round{rnd}"), None)
            out["round_w2_med2_20_ratio"] = w2r.get("ratio_med2_20") if w2r else None
        summary_rounds.append(out)

    return {
        "rounds": summary_rounds,
        "geo": geo_rows,
        "cases": summary_cases,
        "imports": import_summary_rows,
        "w2": w2_summary,
        "w2_cycles": w2_cycles_summary,
        "official_rounds": official_rounds,
        "has_data": bool(off_cases),
        "case_order": [(k, v[1]) for k, v in case_order],
    }


# ---------------------------------------------------------------------------
# Publication summaries
# ---------------------------------------------------------------------------
def summarize_publication(data_dir: Path, dataset: str, target_ms: float):
    runs = [r for r in read_csv(data_dir / "publication_runs.csv") if r.get("dataset") == dataset]
    cells_raw = [r for r in read_csv(data_dir / "publication_cells.csv") if r.get("dataset") == dataset]
    cycles_raw = [r for r in read_csv(data_dir / "publication_cycles.csv") if r.get("dataset") == dataset]
    if not cells_raw and not runs:
        return {"cells": [], "acceptance": [], "compare": [], "has_data": False, "runs": []}

    cyc_map = {}
    for c in cycles_raw:
        key = (c.get("pub_tag"), c.get("client"), c.get("mode"), fint(c.get("round")), fint(c.get("cycle")))
        if key[3] is not None and key[4] is not None:
            cyc_map[key] = c

    cell_summaries = []
    for cell in cells_raw:
        tag, client, mode = cell.get("pub_tag"), cell.get("client"), cell.get("mode")
        rnd = fint(cell.get("round"))
        req = fint(cell.get("cycles_requested"))
        present = fflag(cell.get("present")) == 1
        status = cell.get("status", "missing")
        ok = fflag(cell.get("ok"))
        ver = fflag(cell.get("verified"))
        cycles = [cyc_map.get((tag, client, mode, rnd, i)) for i in range(1, 21)]
        present_cycles = [c for c in cycles if c is not None and fflag(c.get("cycle_present")) == 1]
        problems = []
        if not present:
            problems.append("cell_missing")
        if status != "ok":
            problems.append(f"status={status}")
        if ok != 1 or ver != 1:
            problems.append("ok/verified not true")
        if req != 20:
            problems.append(f"cycles_requested={cell.get('cycles_requested')}")
        if fint(cell.get("cycles_present")) != 20:
            problems.append(f"cycles_present={cell.get('cycles_present')}")
        if len(present_cycles) != 20:
            problems.append(f"cycles_rows_present={len(present_cycles)}")
        cyc_valid = 0
        for i in range(1, 21):
            c = cycles[i - 1]
            if c is None or fflag(c.get("cycle_present")) != 1:
                problems.append(f"cycle{i}_missing")
                continue
            bad = []
            for k in ("exec_ok", "head_ok", "content_ok", "stat_ok", "gen_ok", "meta_ok", "verified"):
                if fflag(c.get(k)) != 1:
                    bad.append(k)
            if mode == "rpc" and i == 1 and fflag(c.get("replay_ok")) != 1:
                bad.append("replay_ok")
            cm = fnum(c.get("commit_ms"))
            if cm is None or cm < 0:
                bad.append("commit_ms")
            if mode == "rpc":
                if fnum(c.get("rpc_ms")) is None or cm is None or abs((fnum(c.get("rpc_ms")) or -1) - cm) > 1e-6:
                    bad.append("rpc_ms!=commit_ms")
            if mode == "private":
                pub_ms = fnum(c.get("publish_ms"))
                if pub_ms is not None and pub_ms != 0:
                    bad.append("private_publish_ms!=0")
            expected_outcome = "private" if mode == "private" else "published"
            if str(c.get("outcome", "")) != expected_outcome:
                bad.append("outcome")
            if bad:
                problems.append(f"cycle{i}:" + ",".join(bad[:4]))
            else:
                cyc_valid += 1
        first = None
        if cycles[0] is not None and fflag(cycles[0].get("cycle_present")) == 1:
            first = fnum(cycles[0].get("commit_ms"))
        later = []
        for c in present_cycles:
            no = fint(c.get("cycle"))
            if no is None or no < 2:
                continue
            cm = fnum(c.get("commit_ms"))
            if cm is not None:
                later.append(c)
        later_commit = [fnum(c.get("commit_ms")) for c in later]
        later_commit = [v for v in later_commit if v is not None]
        def med_of(field, rows=later):
            return median([fnum(c.get(field)) for c in rows if fnum(c.get(field)) is not None])
        cell_valid = (present and status == "ok" and ok == 1 and ver == 1 and req == 20
                      and len(present_cycles) == 20 and cyc_valid == 20 and not problems)
        cell_summaries.append({
            "dataset": dataset, "pub_tag": tag, "client": client, "mode": mode, "round": rnd,
            "present": cell.get("present"), "ok": cell.get("ok"), "verified": cell.get("verified"),
            "status": status, "reason": cell.get("reason", ""),
            "cycles_requested": cell.get("cycles_requested"), "cycles_present": cell.get("cycles_present"),
            "n_cycles_valid": cyc_valid, "n_later": len(later_commit),
            "cell_valid": "1" if cell_valid else "0",
            "problems": ";".join(problems[:6]),
            "first_commit_ms": first,
            "med2_20_commit_ms": median(later_commit), "min2_20_commit_ms": min(later_commit) if later_commit else None,
            "max2_20_commit_ms": max(later_commit) if later_commit else None,
            "med2_20_exec_ms": med_of("exec_ms"), "med2_20_checkpoint_ms": med_of("checkpoint_ms"),
            "med2_20_publish_ms": med_of("publish_ms"), "med2_20_rpc_ms": med_of("rpc_ms"),
            "med2_20_verify_ms": med_of("verify_ms"),
            "prep_ms": cell.get("prep_ms"), "open_ms": cell.get("open_ms"), "close_ms": cell.get("close_ms"),
            "cell_wall_ms": cell.get("cell_wall_ms"), "cell_wall_no_prep_ms": cell.get("cell_wall_no_prep_ms"),
        })
    mode_order = {m: i for i, m in enumerate(MODES)}
    cell_summaries.sort(key=lambda c: (str(c["pub_tag"]), str(c["client"]), mode_order.get(c["mode"], 9),
                                       c["round"] if c["round"] is not None else 0))

    # expected rounds per pub_tag/client from runs
    rounds_by_run = {}
    for r in runs:
        rds = [int(x) for x in str(r.get("rounds", "")).replace(";", ",").split(",") if x.strip().isdigit()]
        rounds_by_run[(r.get("pub_tag"), r.get("client"))] = rds or [1, 2, 3]
    pub_tags = sorted({str(c["pub_tag"]) for c in cell_summaries})
    clients = sorted({str(c["client"]) for c in cell_summaries})
    acceptance = []
    for tag in pub_tags:
        for client in clients:
            tag_cells = [c for c in cell_summaries if c["pub_tag"] == tag and c["client"] == client]
            if not tag_cells:
                continue
            expected_rounds = rounds_by_run.get((tag, client)) or sorted({c["round"] for c in tag_cells})
            for mode in MODES:
                m_cells = [c for c in tag_cells if c["mode"] == mode]
                if not m_cells:
                    continue
                valid_cells = [c for c in m_cells if c["cell_valid"] == "1" and c["round"] in expected_rounds]
                valid_cells.sort(key=lambda c: c["round"])
                round_medians = []
                for c in valid_cells:
                    if c["med2_20_commit_ms"] is not None:
                        round_medians.append(c["med2_20_commit_ms"])
                all_cells = sorted(m_cells, key=lambda c: c["round"] if c["round"] is not None else 0)
                all_medians = [c["med2_20_commit_ms"] for c in all_cells if c["med2_20_commit_ms"] is not None]
                med_commit = median(round_medians) if round_medians else None
                firsts = [c["first_commit_ms"] for c in valid_cells if c["first_commit_ms"] is not None]
                execs = [c["med2_20_exec_ms"] for c in valid_cells if c["med2_20_exec_ms"] is not None]
                walls = [fnum(c.get("cell_wall_no_prep_ms")) for c in valid_cells if fnum(c.get("cell_wall_no_prep_ms")) is not None]
                all_valid_rounds = (len(valid_cells) == len([c for c in m_cells if c["round"] in expected_rounds])
                                    and len(valid_cells) == len(expected_rounds))
                n_valid = len(valid_cells)
                if mode == "rpc":
                    target = target_ms
                    complete3 = (n_valid >= 3 and all_valid_rounds)
                    passed = bool(complete3 and med_commit is not None and med_commit < target_ms)
                    if passed:
                        reason = "pass"
                    elif n_valid < 3:
                        reason = f"n_valid_rounds={n_valid}<3"
                    elif not all_valid_rounds:
                        reason = "cell_invalid_or_missing_round"
                    elif med_commit is None:
                        reason = "no_median"
                    else:
                        reason = f"median>={target_ms}"
                    target_pass = "1" if passed else "0"
                else:
                    target = None
                    reason = "reference"
                    target_pass = ""
                acceptance.append({
                    "dataset": dataset, "pub_tag": tag, "client": client, "mode": mode,
                    "rounds_expected": ";".join(str(r) for r in expected_rounds),
                    "n_rounds_valid": n_valid, "n_rounds_all": len(all_cells),
                    "round_medians_commit_ms": ";".join(fmt(x) for x in round_medians),
                    "round_medians_all_commit_ms": ";".join(fmt(x) for x in all_medians),
                    "median_commit_ms": med_commit,
                    "n_later_total": sum(c["n_later"] for c in valid_cells),
                    "median_first_cycle_ms": median(firsts),
                    "median_exec_ms": median(execs),
                    "median_cell_wall_no_prep_ms": median(walls),
                    "target_ms": target, "target_pass": target_pass, "pass_reason": reason,
                    "all_cells_valid": "1" if all_valid_rounds else "0",
                    "status": ("ok" if (mode != "rpc" and all_valid_rounds) or (mode == "rpc" and target_pass == "1")
                               else ("reference_ok" if mode != "rpc" else "not_passed")),
                })

    # compare (ratio of medians, only finite)
    compare = []
    by = {(a["pub_tag"], a["client"], a["mode"]): a for a in acceptance}
    for tag in pub_tags:
        for client in clients:
            vals = {m: fnum((by.get((tag, client, m)) or {}).get("median_commit_ms")) for m in MODES}
            for metric, num_mode, den_mode in (("rpc/legacy", "rpc", "legacy"),
                                               ("rpc/private", "rpc", "private"),
                                               ("legacy/private", "legacy", "private")):
                r = ratio(vals.get(num_mode), vals.get(den_mode))
                if r is not None:
                    compare.append({"dataset": dataset, "pub_tag": tag, "scope": f"{tag}/{client}",
                                    "metric": metric, "numerator_ms": vals.get(num_mode),
                                    "denominator_ms": vals.get(den_mode), "ratio": r})
        for mode in MODES:
            aot = fnum((by.get((tag, "aot", mode)) or {}).get("median_commit_ms"))
            clr = fnum((by.get((tag, "clr", mode)) or {}).get("median_commit_ms"))
            r = ratio(aot, clr)
            if r is not None:
                compare.append({"dataset": dataset, "pub_tag": tag, "scope": f"{tag}/aot-clr",
                                "metric": mode, "numerator_ms": aot, "denominator_ms": clr, "ratio": r})
    return {"cells": cell_summaries, "acceptance": acceptance, "compare": compare,
            "has_data": bool(cells_raw), "runs": runs}


# ---------------------------------------------------------------------------
# README rendering
# ---------------------------------------------------------------------------
def render_readme(out_dir: Path, data_dir: Path, pair_sum, pub_formal, pub_smoke, fail_rows, target_ms):
    lines = []
    formal_pair = pair_sum.get("has_data", False)
    formal_pub = pub_formal.get("has_data", False)
    smoke_pub = pub_smoke.get("has_data", False)
    if formal_pair or formal_pub:
        status = "正式数据汇总（仅公开 CSV；由 summarize.py 生成）"
    else:
        status = "PREP/适配检查状态：正式数据尚未导出（缺少正式数据）"
    lines.append("# Starry 0.3.0 pair evidence · LF --host vs Windows Cold + publication W2（公开 CSV 汇总）")
    lines.append("")
    lines.append(f"**状态：{status}**")
    lines.append("")
    if smoke_pub:
        lines.append("> **smoke 说明**：`publication_smoke` 行来自 小型自测 小样，`selftest=1`、仅 1 轮，"
                     "**只用于 export/summarize 适配检查，绝不当正式**，不进入正式统计与门槛。")
        lines.append("")
    lines.append("## 1. 离线复算")
    lines.append("")
    lines.append("在本目录运行 `python -B summarize.py`。脚本读取 data 下的 CSV，重建本页与汇总表。")
    lines.append("")
    lines.append("## 2. 数据范围与恢复记录")
    lines.append("")
    lines.append("27 个工作区与直接读取用例、3 个导入规模和 W2 发布是不同的计时界面。原始结果已去除本机路径、进程和租约身份。")
    lines.append("")
    lines.append("CLR 的 180 次调用和清理都成功，第一次汇总时 meta.json 尚未写入，外层统计命令退出 1。原状态在 `data/pair_full_status.csv` 的 cleanup_outcome。待元数据写入后复算原始数据通过。NativeAOT 在重新核验同一份归档的独立目录运行。两个客户端共用同一版 CLR Daemon。`data/failures.csv` 只收样本失败。")
    lines.append("")
    table_rows = []
    for name in ("pair_rounds.csv", "pair_cases.csv", "pair_init.csv", "pair_w2_cycles.csv", "pair_full_status.csv",
                 "publication_runs.csv", "publication_cells.csv", "publication_cycles.csv", "failures.csv"):
        table_rows.append([name, str(len(read_csv(data_dir / name)))])
    lines.extend(md_table(["公开 CSV（data/）", "行数"], table_rows))
    lines.append("结果 CSV（由 summarize.py 从上述公开 CSV 生成）：`summary_pair_rounds.csv`、`summary_pair_geo.csv`、"
                 "`summary_pair_cases.csv`、`summary_pair_imports.csv`、`summary_pair_w2.csv`、`summary_pair_w2_cycles.csv`、"
                 "`summary_publication_cells.csv`、`summary_publication_acceptance.csv`、`summary_publication_compare.csv`、"
                 "`summary_failures.csv`；smoke 单列 `summary_smoke_publication_*.csv`。"
                 "所有表保留 `missing|failed|not_verified|ok` 与 `present=0/1`；不删除失败、不补零、不伪造。")
    lines.append("")
    lines.append("## 3. 口径")
    lines.append("")
    lines.append("- **pair 三轮**：3 轮交错（r1 LF→Cold、r2 Cold→LF、r3 LF→Cold），同一 unified plan；"
                 "只把 `official=1` 的轮用于主统计；重试/失败 attempt 保留在 `summary_pair_rounds.csv`（official=0）与 `failures.csv`。")
    lines.append("- **27+3 分开**：27 计划项 = 26 个完整工作区（含 W2）+ FR1（免挂载直读，单列，不进 26 几何）；"
                 "3 组 `benchmark_init` 导入（tiny1k/block1k/tiny10k）另表、另几何。")
    lines.append("- **比值方向**：`ratio = cold_ms / lf_host_ms`（>1 = Windows Cold 更慢 / LF --host 更快）。"
                 "`total = open+exec+commit+close`（FR1=`call_ms`）；`lifecycle = open+commit+close`（=total−exec）；"
                 "`with_prep = prep + total`；导入用 `operation_ms`。")
    lines.append("- **26 对齐等权几何**：对 26 个完整工作区的比值逐项取自然对数后等权平均再 exp（每轮各算一次）；"
                 "三轮合并 = 每个用例先取 3 轮比值的中位数，再对 26 项取几何平均。`expected_n=26`；任何缺失/失败/"
                 "未验证对不进入比值，`complete=0`、`n_*` 与 `excluded_cases` 原样列出，绝不以缺项冒充满 26。")
    lines.append("- **W2（LayerPair 20 cycles，pair 侧）**：首轮 `cycle 1` 单独列；后续取 cycles 2–20 的 `commit_ms` 中位"
                 "（以及 `exec_ms+commit_ms` 中位）；三轮合并 = 各轮统计量的中位；不完整轮不冒充完整。")
    lines.append("- **publication W2（CLR / NativeAOT）**：同一 CLR daemon，客户端分别为 `clr`（CLR）与 `aot`（NativeAOT），"
                 "每客户端 3 rounds × 3 modes（private/legacy/rpc）× 20 cycles。每格：cycle 1 单独列；"
                 "2–20 周期 `commit_ms` 中位；**40 ms 门槛**：对 rpc 模式，每轮取 2–20 中位 → 三轮中位必须 **< 40 ms**，"
                 "且三轮齐全、格门（ok/verified、20 周期齐全、逐周期 verified/exec/head/content/stat/gen/meta 标志、"
                 "rpc 周期 1 replay 等）全部通过；**两客户端分别判定**（不合并）。legacy/private 仅参照；"
                 "未过/缺轮/无效格保留并注明原因。")
    lines.append("- **首轮/分段/失败**：cycle 1 与 subsequent 分列（`stage`）；pair 分段 open/exec/commit/close/prep；"
                 "publication 分段 private/legacy/rpc 与逐周期字段；失败与未过行不删、不补零，`failures.csv` 汇总。")
    lines.append("")

    # ---------------- pair formal results ----------------
    lines.append("## 4. 正式结果 · pair（LF --host vs Windows Cold，3 轮交错）")
    lines.append("")
    if not formal_pair:
        lines.append("未发现正式 pair 公开数据（`pair_cases.csv` 无 `pair_formal` 行）。")
        lines.append("")
    else:
        lines.append("### 4.1 轮次概览（含 official=0 重试/失败 attempt）")
        lines.append("")
        rrows = []
        for r in pair_sum["rounds"]:
            rrows.append([r.get("round"), r.get("label"), r.get("official"), r.get("order"),
                          f"{r.get('lf_rows_ok')}/{r.get('cold_rows_ok')}",
                          f"{r.get('lf_rows_verified')}/{r.get('cold_rows_verified')}",
                          r.get("verify_linux_ok"), r.get("finalize_rc"), r.get("complete"),
                          r.get("failures_count"), r.get("error_summary", "")])
        lines.extend(md_table(["round", "label", "official", "order", "rows ok lf/cold", "verified lf/cold",
                               "verify_linux_ok", "finalize_rc", "complete", "failures", "error_summary"], rrows))
        lines.append("### 4.2 26 对齐等权几何（total / lifecycle / with_prep）与 FR1/导入")
        lines.append("")
        grows = []
        for g in pair_sum["geo"]:
            grows.append([g.get("metric"), g.get("n_expected"), f"{g.get('n_r1')}/{g.get('n_r2')}/{g.get('n_r3')}",
                          fmt(g.get("r1_geomean")), fmt(g.get("r2_geomean")), fmt(g.get("r3_geomean")),
                          fmt(g.get("combined_geomean")), g.get("n_cases_complete_3_rounds"),
                          g.get("complete"), g.get("status"), g.get("excluded_cases", "")])
        lines.extend(md_table(["metric", "n_expected", "n_r1/r2/r3", "r1", "r2", "r3", "combined",
                               "complete3", "complete", "status", "excluded_cases"], grows))
        lines.append("### 4.3 27 项逐项（含 FR1；三段比值与中位 3 轮分段）")
        lines.append("")
        crows = []
        for c in pair_sum["cases"]:
            crows.append([c.get("case"), c.get("size"), c.get("kind"), c.get("n_valid_rounds"),
                          fmt(c.get("r1_ratio")), fmt(c.get("r2_ratio")), fmt(c.get("r3_ratio")),
                          fmt(c.get("ratio_median")), c.get("direction"),
                          fmt(c.get("lf_median_total_ms")), fmt(c.get("cold_median_total_ms")),
                          fmt(c.get("lf_median_lifecycle_ms")), fmt(c.get("cold_median_lifecycle_ms")),
                          c.get("failures_count")])
        lines.extend(md_table(["case", "size", "kind", "valid_r", "r1", "r2", "r3", "median", "direction",
                               "lf_total_med", "cold_total_med", "lf_lifecycle_med", "cold_lifecycle_med", "fail"], crows))
        lines.append("### 4.4 导入 3 组（benchmark_init，单独）")
        lines.append("")
        irows = []
        for g in pair_sum["imports"]:
            irows.append([g.get("group"), g.get("expected_files"), g.get("expected_bytes"), g.get("n_valid_rounds"),
                          fmt(g.get("r1_ratio")), fmt(g.get("r2_ratio")), fmt(g.get("r3_ratio")),
                          fmt(g.get("ratio_median")), g.get("direction"),
                          fmt(g.get("lf_median_operation_ms")), fmt(g.get("cold_median_operation_ms")),
                          g.get("complete_status")])
        lines.extend(md_table(["group", "files", "bytes", "valid_r", "r1", "r2", "r3", "median ratio", "direction",
                               "lf_med op ms", "cold_med op ms", "status"], irows))
        lines.append("### 4.5 W2（LayerPair 20 cycles；首轮与 2–20 中位）")
        lines.append("")
        wrows = []
        for w in pair_sum["w2"]:
            wrows.append([w.get("scope"), w.get("complete"), fmt(w.get("lf_first_commit_ms")),
                          fmt(w.get("cold_first_commit_ms")), fmt(w.get("ratio_first")),
                          fmt(w.get("lf_med2_20_commit_ms")), fmt(w.get("cold_med2_20_commit_ms")),
                          fmt(w.get("ratio_med2_20")), fmt(w.get("lf_med2_20_exec_commit_ms")),
                          fmt(w.get("cold_med2_20_exec_commit_ms")), fmt(w.get("ratio_med2_20_exec_commit")),
                          f"{w.get('lf_cycles_present')}/{w.get('cold_cycles_present')}"])
        lines.extend(md_table(["scope", "complete", "lf first ms", "cold first ms", "ratio first",
                               "lf 2-20 commit med", "cold 2-20 commit med", "ratio 2-20",
                               "lf 2-20 exec+commit med", "cold 2-20 exec+commit med", "ratio exec+commit",
                               "cycles present lf/cold"], wrows))

    # ---------------- publication formal results ----------------
    lines.append("## 5. 正式结果 · publication W2（CLR vs NativeAOT，3 rounds × 3 modes × 20 cycles）")
    lines.append("")
    if not formal_pub:
        lines.append("未发现正式 publication 公开数据（`publication_cells.csv` 无 `publication_formal` 行）——待主 Agent RUN 后导出。")
        lines.append("")
    else:
        lines.append("### 5.1 验收门槛（rpc：每轮 2–20 中位 → 三轮中位 < 40 ms；两客户端分别判定）")
        lines.append("")
        arows = []
        for a in pub_formal["acceptance"]:
            arows.append([a.get("client"), a.get("mode"), a.get("rounds_expected"), a.get("n_rounds_valid"),
                          a.get("round_medians_commit_ms"), fmt(a.get("median_commit_ms")),
                          fmt(a.get("median_first_cycle_ms")), fmt(a.get("target_ms")),
                          a.get("target_pass"), a.get("pass_reason"), a.get("status")])
        lines.extend(md_table(["client", "mode", "rounds_expected", "n_valid", "round medians 2-20 commit ms",
                               "median commit ms", "median first-cycle ms", "target ms", "target_pass",
                               "pass_reason", "status"], arows))
        lines.append("### 5.2 逐格（每 20 次/轮：首轮、2–20 中位、门与失败保留）")
        lines.append("")
        pcrows = []
        for c in pub_formal["cells"]:
            pcrows.append([c.get("client"), c.get("mode"), c.get("round"), c.get("status"),
                           c.get("cycles_present"), c.get("n_later"), c.get("cell_valid"),
                           fmt(c.get("first_commit_ms")), fmt(c.get("med2_20_commit_ms")),
                           fmt(c.get("min2_20_commit_ms")), fmt(c.get("max2_20_commit_ms")),
                           fmt(c.get("med2_20_exec_ms")), fmt(c.get("med2_20_checkpoint_ms")),
                           fmt(c.get("med2_20_publish_ms")), fmt(c.get("cell_wall_no_prep_ms")),
                           c.get("problems", "")])
        lines.extend(md_table(["client", "mode", "round", "status", "cycles_present", "n_2-20", "cell_valid",
                               "first ms", "2-20 commit med ms", "2-20 min", "2-20 max", "2-20 exec med",
                               "2-20 checkpoint med", "2-20 publish med", "wall no prep ms", "problems"], pcrows))
        if pub_formal["compare"]:
            lines.append("### 5.3 比值参照（不在门槛内）")
            lines.append("")
            crs = [[c.get("scope"), c.get("metric"), fmt(c.get("numerator_ms")), fmt(c.get("denominator_ms")),
                    fmt(c.get("ratio"))] for c in pub_formal["compare"]]
            lines.extend(md_table(["scope", "metric", "numerator ms", "denominator ms", "ratio"], crs))

    # ---------------- failures ----------------
    lines.append("## 6. 失败 / 未过 / 缺失汇总（保留，不补零）")
    lines.append("")
    if fail_rows:
        lines.extend(md_table(["dataset", "area", "kind", "count", "sample_message"],
                              [[f.get("dataset"), f.get("area"), f.get("kind"), f.get("count"),
                                f.get("sample_message", "")] for f in fail_rows]))
        lines.append("明细见 `data/failures.csv`（已脱敏）；`summary_pair_rounds.csv` 的 `error_summary`、"
                     "`summary_publication_cells.csv` 的 `problems` 与各表 `status/present` 同步保留失败。")
        lines.append("")
    else:
        lines.append("当前公开 CSV 中无 failures.csv 记录（正式数据尚未产生时表示缺数据；正式 RUN 后若仍有未过/缺失会在此列出）。")
        lines.append("")

    # ---------------- smoke section ----------------
    if smoke_pub:
        lines.append("## 7. smoke 小样适配检查（publication_smoke，**非正式，绝不当正式**）")
        lines.append("")
        lines.append("来源 小型自测；`selftest=1`、仅 round 1 × 3 modes，只用于验证 export/summarize "
                     "的列名、首轮/2–20 中位与未过判定；**不进入任何正式统计或正式 40 ms 判定**。")
        lines.append("")
        srows = []
        for c in pub_smoke["cells"]:
            srows.append([c.get("client"), c.get("mode"), c.get("round"), c.get("status"),
                          c.get("cycles_present"), c.get("n_later"), c.get("cell_valid"),
                          fmt(c.get("first_commit_ms")), fmt(c.get("med2_20_commit_ms")),
                          fmt(c.get("med2_20_exec_ms")), fmt(c.get("med2_20_checkpoint_ms")),
                          fmt(c.get("med2_20_publish_ms")), c.get("problems", "")])
        lines.extend(md_table(["client", "mode", "round", "status", "cycles_present", "n_2-20", "cell_valid",
                               "first ms", "2-20 commit med ms", "2-20 exec med", "2-20 checkpoint med",
                               "2-20 publish med", "problems"], srows))
        arows = []
        for a in pub_smoke["acceptance"]:
            arows.append([a.get("client"), a.get("mode"), a.get("n_rounds_valid"),
                          a.get("round_medians_commit_ms"), fmt(a.get("median_commit_ms")),
                          a.get("target_pass"), a.get("pass_reason")])
        lines.extend(md_table(["client", "mode", "n_valid", "round medians 2-20 ms", "median ms",
                               "target_pass (smoke, non-formal)", "pass_reason"], arows))
        lines.append("smoke 只有 1 轮，rpc `target_pass=0`（`n_valid_rounds=1<3`）是预期的“未过/不足轮”保留示例；"
                     "不得当作正式验收结论。")
        lines.append("")

    lines.append("## 8. 限制")
    lines.append("")
    lines.append("- 汇总仅使用本目录的公开 CSV。"
                 "本脚本不重新计算原始数据、不补零、不把缺失当 0。")
    lines.append("- `full.py` 若中途失败：对应 raw 缺失/行不完整会以 `missing/failed/not_verified` + `failures.csv` 原样呈现；"
                 "`summary_pair_geo.csv` 的 `complete` 只在 26 项×3 轮全有效时为 1。")
    lines.append("- 跨平台/跨实现差异（WSL2 FUSE vs Windows ReFS、CLI 进程模型、公开 CSV 脱敏丢弃 ID 但保留计时/标志）"
                 "使比值只能作观测解释，不能断言因果；n=3 轮只表示三轮交错一致程度，不是统计显著性。")
    lines.append("- `publication_smoke` 为小样自测（selftest=1, 1 轮），任何情况下都不进入正式表或 40 ms 门槛。")
    lines.append("")
    (out_dir / "README.md").write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------
def summarize_failures(failures):
    groups = {}
    for f in failures:
        key = (f.get("dataset", ""), f.get("area", ""), f.get("kind", ""))
        g = groups.setdefault(key, {"dataset": key[0], "area": key[1], "kind": key[2], "count": 0,
                                    "sample_message": f.get("message", "")})
        g["count"] += 1
    return sorted(groups.values(), key=lambda x: (x["dataset"], x["area"], x["kind"]))


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="Starry 0.3.0 pair evidence 公开 CSV 汇总与门槛判定（只读公开 CSV）")
    ap.add_argument("--data-dir", type=Path, default=SCRIPT_DIR / "data")
    ap.add_argument("--out-dir", type=Path, default=SCRIPT_DIR)
    ap.add_argument("--target-ms", type=float, default=TARGET_DEFAULT)
    args = ap.parse_args(argv)
    data_dir = args.data_dir.resolve()
    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    failures_raw = read_csv(data_dir / "failures.csv")
    fail_summary = summarize_failures(failures_raw)
    pair_sum = summarize_pair(data_dir, failures_raw)
    pub_formal = summarize_publication(data_dir, "publication_formal", args.target_ms)
    pub_smoke = summarize_publication(data_dir, "publication_smoke", args.target_ms)

    write_csv(out_dir / "summary_pair_rounds.csv", SUMMARY_PAIR_ROUNDS_FIELDS, pair_sum["rounds"])
    write_csv(out_dir / "summary_pair_geo.csv", SUMMARY_PAIR_GEO_FIELDS, pair_sum["geo"])
    write_csv(out_dir / "summary_pair_cases.csv", SUMMARY_PAIR_CASE_FIELDS, pair_sum["cases"])
    write_csv(out_dir / "summary_pair_imports.csv", SUMMARY_PAIR_IMPORTS_FIELDS, pair_sum["imports"])
    write_csv(out_dir / "summary_pair_w2.csv", SUMMARY_PAIR_W2_FIELDS, pair_sum["w2"])
    write_csv(out_dir / "summary_pair_w2_cycles.csv",
              ["round", "side", "cycle", "stage", "cycle_present", "exec_ms", "commit_ms",
               "checkpoint_ms", "publish_ms", "incremental", "changed_paths", "hashed_files",
               "reused_hashes", "scanned_directories", "fallback_reason"], pair_sum["w2_cycles"])
    write_csv(out_dir / "summary_publication_cells.csv", SUMMARY_PUB_CELL_FIELDS, pub_formal["cells"])
    write_csv(out_dir / "summary_publication_acceptance.csv", SUMMARY_PUB_ACCEPT_FIELDS, pub_formal["acceptance"])
    write_csv(out_dir / "summary_publication_compare.csv", SUMMARY_PUB_COMPARE_FIELDS, pub_formal["compare"])
    write_csv(out_dir / "summary_smoke_publication_cells.csv", SUMMARY_PUB_CELL_FIELDS, pub_smoke["cells"])
    write_csv(out_dir / "summary_smoke_publication_acceptance.csv", SUMMARY_PUB_ACCEPT_FIELDS, pub_smoke["acceptance"])
    write_csv(out_dir / "summary_smoke_publication_compare.csv", SUMMARY_PUB_COMPARE_FIELDS, pub_smoke["compare"])
    write_csv(out_dir / "summary_failures.csv", SUMMARY_FAILURES_FIELDS, fail_summary)

    render_readme(out_dir, data_dir, pair_sum, pub_formal, pub_smoke, fail_summary, args.target_ms)
    print(f"summarized: pair_rounds={len(pair_sum['rounds'])} pair_cases={len(pair_sum['cases'])} "
          f"geo={len(pair_sum['geo'])} imports={len(pair_sum['imports'])} pair_w2={len(pair_sum['w2'])} "
          f"pub_cells={len(pub_formal['cells'])} pub_accept={len(pub_formal['acceptance'])} "
          f"smoke_cells={len(pub_smoke['cells'])} failures={len(failures_raw)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
