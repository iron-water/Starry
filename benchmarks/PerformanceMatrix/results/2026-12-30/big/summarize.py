#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""summarize.py — 大文件 公开证据汇总（仅依赖公开 CSV，stdlib）。

输入（仅 public CSV，默认读 ./data/）：
  data/runs.csv, data/samples.csv, data/space.csv, data/lcns.csv, data/cleanup_events.csv
输出（默认写 ./）：
  summary_cells.csv, summary_pairs.csv, summary_space.csv, summary_lcns.csv,
  summary_cleanup.csv, failures.csv, checks.json, README.md

原则：
  - 只读公开 CSV，不读 raw runs、不读任何路径/本地身份/机器标识；
  - main tier（2 sizes × E1–E5 × 2 ABBA × 4 = 80 期望）用于主统计；smoke tier 单列不混入；
  - 失败、空段、清理（root_absent/root_empty/cleanup 事件）原样保留，不剔除样本；
  - 统计：每 cell（size_mib, case, arm）n 个样本，报中位 [min–max]；n<20 不给 P95；
    高方差 = (max-min)/median>1 或 max/min>=2 的 cell 单列（保留在主统计）；
  - 计时口径：total_ms = ws（活编辑+Checkpoint）或 cs（BeginChanges+ReplaceRange+Commit）；
    init/fork/verify/space/cleanup 不计入 total_ms；
  - 物理口径：LCN 4 KiB 簇并集×4096（payload，不含元数据）；卷可用空间仅旁证（TRIM/延迟有抖动）。

用法：
  python summarize.py
  python summarize.py --data-dir <dir> --out-dir <dir>
"""
from __future__ import annotations

import argparse
import csv
import hashlib
import json
import statistics
import sys
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_DATA_DIR = SCRIPT_DIR / "data"
DEFAULT_OUT_DIR = SCRIPT_DIR

EXPECTED_SIZES_MIB = ("100", "512")
EXPECTED_CASES = ("E1", "E2", "E3", "E4", "E5")
EXPECTED_ROUNDS = (1, 2)
EXPECTED_ARMS = ("ws", "cs")
EXPECTED_SAMPLE_ROWS = 2 * 5 * 2 * 4  # 80

CELL_METRICS = [
    "total_ms", "op_cpu_ms", "init_ms", "fork_ms", "edit_ms", "checkpoint_ms", "replace_ms", "commit_ms",
    "source_write_ms", "verify_ms", "worker_wall_ms", "cleanup_ms",
    "op_hashed_bytes_sum", "op_cloned_bytes_sum", "op_copied_bytes_sum",
    "rss_before", "rss_after", "peak_rss", "private_bytes",
    "new_owner_shared_vs_base", "new_owner_same_index_vs_base", "new_owner_prefix_same_vs_base",
    "new_owner_suffix_any_vs_base", "new_owner_suffix_same_vs_base", "new_owner_shifted_suffix_shared",
    "workspace_after_shared_vs_before", "workspace_after_same_index_vs_before",
    "workspace_after_shared_vs_base", "new_owner_shared_vs_workspace", "base_shared_vs_source",
    "lcn_source_clusters", "lcn_base_clusters", "lcn_new_clusters",
    "shared_base_new_clusters", "old_unique_clusters", "new_unique_clusters",
    "vol_free_before_root", "vol_free_after_source", "vol_free_after_init", "vol_free_after_fork",
    "vol_free_after_op", "vol_free_after_delete_source_ws", "vol_free_after_delete_old",
    "vol_free_after_delete_new", "vol_free_after_root_cleanup",
    "gc1_removed", "gc1_deleted", "gc1_reclaimed_logical_bytes", "gc1_remaining_bytes",
    "gc1_expired", "gc1_closed_bindings",
    "gc2_removed", "gc2_deleted", "gc2_reclaimed_logical_bytes", "gc2_remaining_bytes",
    "gc2_expired", "gc2_closed_bindings", "store_generations_after_gc2",
]

VERIFY_FLAGS = [
    "ok", "verified", "space_ok", "root_absent", "root_empty",
    "source_matches", "source_bytes_equal", "manifest_matches", "manifest_merkle_matches",
    "manifest_flat_matches", "reopen_manifest_equal", "base_manifest_matches",
    "oldgen_matches", "oldgen_bytes_equal", "payload_matches", "payload_bytes_equal",
    "base_owner_unchanged_lcn", "base_owner_unchanged_file", "integrity_healthy",
    "old_owner_absent_after_gc", "new_owner_after_gc_same", "new_owner_absent_after_gc",
    "post_gc_newgen_matches", "post_gc_integrity_healthy", "gc1_complete", "gc2_complete",
]
WS_ONLY_FLAGS = ["workspace_matches", "workspace_bytes_equal"]


def num(value):
    if value is None:
        return None
    s = str(value).strip()
    if s == "":
        return None
    try:
        return float(s)
    except ValueError:
        return None


def fmt(value, nd=2):
    if value is None:
        return "N/A"
    if isinstance(value, int):
        return str(value)
    return f"{value:.{nd}f}"


def fmt_bytes(value):
    if value is None:
        return "N/A"
    return str(int(round(value)))


def stats(values):
    vals = sorted(v for v in values if v is not None)
    if not vals:
        return None
    return {"n": len(vals), "median": statistics.median(vals), "min": vals[0], "max": vals[-1],
            "mean": sum(vals) / len(vals)}


def med(values):
    st = stats(values)
    return None if st is None else st["median"]


def med_minmax(values):
    st = stats(values)
    if st is None:
        return "N/A"
    return f"{st['median']:.2f} [{st['min']:.2f}–{st['max']:.2f}]"


def read_csv(path: Path):
    if not path.is_file():
        return []
    rows = []
    try:
        with path.open("r", encoding="utf-8-sig", newline="") as fh:
            for row in csv.DictReader(fh):
                rows.append({k: ("" if v is None else v) for k, v in row.items() if k is not None})
    except OSError:
        return []
    return rows


def write_csv(path: Path, fieldnames, rows):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=fieldnames, lineterminator="\n", extrasaction="ignore")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: row.get(k, "") for k in fieldnames})


def sha256_file(path: Path):
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def cell_key(row):
    return (str(row.get("size_mib", "")), str(row.get("case", "")), str(row.get("arm", "")))


def round_key(row):
    value = str(row.get("round", "")).strip()
    try:
        return int(value)
    except ValueError:
        return None


def build_cells(main_rows):
    groups = {}
    for row in main_rows:
        groups.setdefault(cell_key(row), []).append(row)
    header = ["size", "size_mib", "case", "arm", "n_total", "n_ok", "n_verified", "n_space_ok",
              "n_fail", "n_timeout", "n_root_absent", "n_root_empty"]
    for metric in CELL_METRICS:
        header += [metric + "_median", metric + "_min", metric + "_max", metric + "_mean"]
    out = []
    for (size_mib, case, arm), group in sorted(groups.items(), key=lambda kv: (int(kv[0][0] or 0), kv[0][1], kv[0][2])):
        rec = {
            "size": group[0].get("size", ""),
            "size_mib": size_mib, "case": case, "arm": arm,
            "n_total": len(group),
            "n_ok": sum(1 for r in group if r.get("ok") == "1"),
            "n_verified": sum(1 for r in group if r.get("verified") == "1"),
            "n_space_ok": sum(1 for r in group if r.get("space_ok") == "1"),
            "n_fail": sum(1 for r in group if r.get("status") == "fail"),
            "n_timeout": sum(1 for r in group if r.get("status") == "timeout"),
            "n_root_absent": sum(1 for r in group if r.get("root_absent") == "1"),
            "n_root_empty": sum(1 for r in group if r.get("root_empty") == "1"),
        }
        good = [r for r in group if r.get("ok") == "1" and r.get("verified") == "1"]
        for metric in CELL_METRICS:
            st = stats([num(r.get(metric)) for r in good])
            if st is None:
                continue
            rec[metric + "_median"] = fmt(st["median"], 2)
            rec[metric + "_min"] = fmt(st["min"], 2)
            rec[metric + "_max"] = fmt(st["max"], 2)
            rec[metric + "_mean"] = fmt(st["mean"], 2)
        out.append(rec)
    return header, out


def build_pairs(main_rows):
    header = [
        "size", "size_mib", "case", "ws_n", "cs_n",
        "ws_total_ms_median", "ws_total_ms_min", "ws_total_ms_max",
        "cs_total_ms_median", "cs_total_ms_min", "cs_total_ms_max",
        "ratio_cs_over_ws_median_ratio", "ratio_cs_over_ws_r1", "ratio_cs_over_ws_r2",
        "ws_edit_plus_checkpoint_median", "ws_fork_ms_median", "ws_init_ms_median",
        "ws_verify_ms_median", "ws_worker_wall_ms_median",
        "cs_replace_plus_commit_median", "cs_init_ms_median", "cs_verify_ms_median",
        "cs_worker_wall_ms_median",
        "op_hashed_bytes_ws_median", "op_hashed_bytes_cs_median",
        "op_cloned_bytes_ws_median", "op_cloned_bytes_cs_median",
        "op_copied_bytes_ws_median", "op_copied_bytes_cs_median",
        "ws_op_cpu_ms_median", "cs_op_cpu_ms_median",
        "ws_peak_rss_median", "cs_peak_rss_median",
    ]
    out = []
    for size_mib in sorted({str(r.get("size_mib", "")) for r in main_rows}, key=lambda x: int(x or 0)):
        for case in EXPECTED_CASES:
            ws = [r for r in main_rows if r.get("size_mib") == size_mib and r.get("case") == case and r.get("arm") == "ws"]
            cs = [r for r in main_rows if r.get("size_mib") == size_mib and r.get("case") == case and r.get("arm") == "cs"]
            if not ws or not cs:
                continue
            ws_vals = [num(r.get("total_ms")) for r in ws if num(r.get("total_ms")) is not None]
            cs_vals = [num(r.get("total_ms")) for r in cs if num(r.get("total_ms")) is not None]
            if not ws_vals or not cs_vals:
                continue
            ws_med, cs_med = statistics.median(ws_vals), statistics.median(cs_vals)
            round_ratios = []
            for round_idx in EXPECTED_ROUNDS:
                w = [num(r.get("total_ms")) for r in ws if round_key(r) == round_idx and num(r.get("total_ms")) is not None]
                c = [num(r.get("total_ms")) for r in cs if round_key(r) == round_idx and num(r.get("total_ms")) is not None]
                round_ratios.append(statistics.median(c) / statistics.median(w) if w and c and statistics.median(w) > 0 else None)
            ws_sum = [num(r.get("edit_ms")) + num(r.get("checkpoint_ms")) for r in ws
                      if num(r.get("edit_ms")) is not None and num(r.get("checkpoint_ms")) is not None]
            cs_sum = [num(r.get("replace_ms")) + num(r.get("commit_ms")) for r in cs
                      if num(r.get("replace_ms")) is not None and num(r.get("commit_ms")) is not None]
            rec = {
                "size": ws[0].get("size", ""), "size_mib": size_mib, "case": case,
                "ws_n": len(ws), "cs_n": len(cs),
                "ws_total_ms_median": fmt(ws_med, 2), "ws_total_ms_min": fmt(min(ws_vals), 2),
                "ws_total_ms_max": fmt(max(ws_vals), 2),
                "cs_total_ms_median": fmt(cs_med, 2), "cs_total_ms_min": fmt(min(cs_vals), 2),
                "cs_total_ms_max": fmt(max(cs_vals), 2),
                "ratio_cs_over_ws_median_ratio": fmt(cs_med / ws_med, 4) if ws_med else "N/A",
                "ratio_cs_over_ws_r1": fmt(round_ratios[0], 4) if len(round_ratios) > 0 else "N/A",
                "ratio_cs_over_ws_r2": fmt(round_ratios[1], 4) if len(round_ratios) > 1 else "N/A",
                "ws_edit_plus_checkpoint_median": fmt(med(ws_sum), 2),
                "ws_fork_ms_median": fmt(med([num(r.get("fork_ms")) for r in ws]), 2),
                "ws_init_ms_median": fmt(med([num(r.get("init_ms")) for r in ws]), 2),
                "ws_verify_ms_median": fmt(med([num(r.get("verify_ms")) for r in ws]), 2),
                "ws_worker_wall_ms_median": fmt(med([num(r.get("worker_wall_ms")) for r in ws]), 2),
                "cs_replace_plus_commit_median": fmt(med(cs_sum), 2),
                "cs_init_ms_median": fmt(med([num(r.get("init_ms")) for r in cs]), 2),
                "cs_verify_ms_median": fmt(med([num(r.get("verify_ms")) for r in cs]), 2),
                "cs_worker_wall_ms_median": fmt(med([num(r.get("worker_wall_ms")) for r in cs]), 2),
                "op_hashed_bytes_ws_median": fmt_bytes(med([num(r.get("op_hashed_bytes_sum")) for r in ws])),
                "op_hashed_bytes_cs_median": fmt_bytes(med([num(r.get("op_hashed_bytes_sum")) for r in cs])),
                "op_cloned_bytes_ws_median": fmt_bytes(med([num(r.get("op_cloned_bytes_sum")) for r in ws])),
                "op_cloned_bytes_cs_median": fmt_bytes(med([num(r.get("op_cloned_bytes_sum")) for r in cs])),
                "op_copied_bytes_ws_median": fmt_bytes(med([num(r.get("op_copied_bytes_sum")) for r in ws])),
                "op_copied_bytes_cs_median": fmt_bytes(med([num(r.get("op_copied_bytes_sum")) for r in cs])),
                "ws_op_cpu_ms_median": fmt(med([num(r.get("op_cpu_ms")) for r in ws]), 2),
                "cs_op_cpu_ms_median": fmt(med([num(r.get("op_cpu_ms")) for r in cs]), 2),
                "ws_peak_rss_median": fmt_bytes(med([num(r.get("peak_rss")) for r in ws])),
                "cs_peak_rss_median": fmt_bytes(med([num(r.get("peak_rss")) for r in cs])),
            }
            out.append(rec)
    return header, out


def build_space(main_rows, space_rows):
    header = [
        "size", "size_mib", "case", "arm", "n",
        "lcn_source_clusters", "lcn_base_clusters", "lcn_new_clusters",
        "base_shared_vs_source", "new_owner_shared_vs_base", "new_owner_same_index_vs_base",
        "new_owner_prefix_same_vs_base", "new_owner_suffix_any_vs_base",
        "new_owner_suffix_same_vs_base", "new_owner_shifted_suffix_shared",
        "workspace_before_shared_vs_base", "workspace_after_shared_vs_before",
        "workspace_after_shared_vs_base", "new_owner_shared_vs_workspace",
        "shared_base_new_clusters", "old_unique_clusters", "new_unique_clusters",
        "before_clone_unique_clusters", "after_clone_unique_clusters",
        "before_clone_bytes", "after_clone_bytes", "after_minus_before_bytes",
        "logical_bytes", "dedup_ratio_payload", "store_logical_bytes", "store_dedup_ratio_payload",
        "old_reclaimable_bytes", "new_reclaimable_bytes",
        "gc1_deleted", "gc1_expired", "gc1_reclaimed_logical_bytes", "gc1_remaining_bytes",
        "gc2_deleted", "gc2_expired", "gc2_reclaimed_logical_bytes", "gc2_remaining_bytes",
        "delta_source_write_bytes", "delta_init_bytes", "delta_op_bytes",
        "delta_delete_source_ws_bytes", "delta_delete_old_bytes", "delta_delete_new_bytes",
        "delta_root_cleanup_bytes",
    ]
    out = []
    groups = {}
    for row in main_rows:
        groups.setdefault(cell_key(row), []).append(row)
    for (size_mib, case, arm), group in sorted(groups.items(), key=lambda kv: (int(kv[0][0] or 0), kv[0][1], kv[0][2])):
        good = [r for r in group if r.get("ok") == "1" and r.get("verified") == "1"]
        if not good:
            continue
        ids = {r.get("sample_id", "") for r in good}

        def im(key):
            v = med([num(r.get(key)) for r in good])
            return None if v is None else int(round(v))

        def phase_med(phase, key_col, field):
            vals = [num(s.get(field)) for s in space_rows
                    if s.get("sample_id", "") in ids and s.get("phase") == phase]
            v = med(vals)
            return None if v is None else int(round(v))

        def delta(field_a, field_b):
            vals = []
            for r in good:
                a, b = num(r.get(field_a)), num(r.get(field_b))
                if a is not None and b is not None:
                    vals.append(b - a)
            v = med(vals)
            return None if v is None else int(round(v))

        size_bytes = num(group[0].get("size")) or (int(size_mib) * 1024 * 1024 if size_mib else 0)
        rec = {
            "size": group[0].get("size", ""), "size_mib": size_mib, "case": case, "arm": arm, "n": len(good),
        }
        for key in ("lcn_source_clusters", "lcn_base_clusters", "lcn_new_clusters",
                    "base_shared_vs_source", "new_owner_shared_vs_base", "new_owner_same_index_vs_base",
                    "new_owner_prefix_same_vs_base", "new_owner_suffix_any_vs_base",
                    "new_owner_suffix_same_vs_base", "new_owner_shifted_suffix_shared",
                    "workspace_after_shared_vs_before", "workspace_after_shared_vs_base",
                    "new_owner_shared_vs_workspace", "shared_base_new_clusters",
                    "old_unique_clusters", "new_unique_clusters",
                    "gc1_deleted", "gc1_expired", "gc1_reclaimed_logical_bytes", "gc1_remaining_bytes",
                    "gc2_deleted", "gc2_expired", "gc2_reclaimed_logical_bytes", "gc2_remaining_bytes"):
            rec[key] = im(key)
        rec["workspace_before_shared_vs_base"] = phase_med("after_fork", "shared_clusters", "shared_clusters")
        before_u = phase_med("before_clone", "unique_clusters", "unique_clusters")
        after_u = phase_med("after_clone", "unique_clusters", "unique_clusters")
        rec["before_clone_unique_clusters"] = before_u
        rec["after_clone_unique_clusters"] = after_u
        rec["before_clone_bytes"] = None if before_u is None else before_u * 4096
        rec["after_clone_bytes"] = None if after_u is None else after_u * 4096
        rec["after_minus_before_bytes"] = (None if before_u is None or after_u is None else (after_u - before_u) * 4096)
        new_clusters = rec.get("lcn_new_clusters")
        new_len = None if new_clusters is None else new_clusters * 4096
        if new_len is None:
            rec["logical_bytes"] = None
            rec["dedup_ratio_payload"] = None
            rec["store_logical_bytes"] = None
            rec["store_dedup_ratio_payload"] = None
        else:
            logical = size_bytes + size_bytes + new_len + (new_len if arm == "ws" else 0)
            store_logical = size_bytes + new_len
            rec["logical_bytes"] = logical
            rec["store_logical_bytes"] = store_logical
            rec["dedup_ratio_payload"] = (logical / rec["after_clone_bytes"]) if rec["after_clone_bytes"] else None
            rec["store_dedup_ratio_payload"] = (store_logical / rec["after_clone_bytes"]) if rec["after_clone_bytes"] else None
        rec["old_reclaimable_bytes"] = None if rec.get("old_unique_clusters") is None else rec["old_unique_clusters"] * 4096
        rec["new_reclaimable_bytes"] = new_len
        rec["delta_source_write_bytes"] = delta("vol_free_before_root", "vol_free_after_source")
        rec["delta_init_bytes"] = delta("vol_free_after_source", "vol_free_after_init")
        rec["delta_op_bytes"] = delta("vol_free_after_init", "vol_free_after_op")
        rec["delta_delete_source_ws_bytes"] = delta("vol_free_after_op", "vol_free_after_delete_source_ws")
        rec["delta_delete_old_bytes"] = delta("vol_free_after_delete_source_ws", "vol_free_after_delete_old")
        rec["delta_delete_new_bytes"] = delta("vol_free_after_delete_old", "vol_free_after_delete_new")
        rec["delta_root_cleanup_bytes"] = delta("vol_free_after_delete_new", "vol_free_after_root_cleanup")
        out.append(rec)
    return header, out


def build_lcns(main_rows, lcn_rows):
    header = [
        "size_mib", "case", "role", "ref_role", "n", "length_median", "clusters_median", "runs_median",
        "distinct_lcn_sha256", "shared_any_median", "same_index_median", "prefix_same_median",
        "suffix_same_index_median", "suffix_any_median", "shifted_suffix_shared_median",
    ]
    ids_by_cell = {}
    for row in main_rows:
        if row.get("ok") == "1" and row.get("verified") == "1":
            ids_by_cell.setdefault((str(row.get("size_mib", "")), str(row.get("case", ""))), set()).add(row.get("sample_id", ""))
    groups = {}
    for row in lcn_rows:
        key = (str(row.get("size_mib", "")), str(row.get("case", "")), str(row.get("role", "")), str(row.get("ref_role", "")))
        if not key[2]:
            continue
        if row.get("sample_id", "") not in ids_by_cell.get((key[0], key[1]), set()):
            continue
        groups.setdefault(key, []).append(row)
    out = []
    for (size_mib, case, role, ref_role), group in sorted(groups.items(),
                                                           key=lambda kv: (int(kv[0][0] or 0), kv[0][1], kv[0][2], kv[0][3])):
        rec = {
            "size_mib": size_mib, "case": case, "role": role, "ref_role": ref_role, "n": len(group),
            "length_median": fmt(med([num(r.get("length")) for r in group]), 0),
            "clusters_median": fmt(med([num(r.get("clusters")) for r in group]), 0),
            "runs_median": fmt(med([num(r.get("runs")) for r in group]), 0),
            "distinct_lcn_sha256": len({r.get("lcn_sha256", "") for r in group if r.get("lcn_sha256", "")}),
            "shared_any_median": fmt(med([num(r.get("shared_any")) for r in group]), 0),
            "same_index_median": fmt(med([num(r.get("same_index")) for r in group]), 0),
            "prefix_same_median": fmt(med([num(r.get("prefix_same")) for r in group]), 0),
            "suffix_same_index_median": fmt(med([num(r.get("suffix_same_index")) for r in group]), 0),
            "suffix_any_median": fmt(med([num(r.get("suffix_any")) for r in group]), 0),
            "shifted_suffix_shared_median": fmt(med([num(r.get("shifted_suffix_shared")) for r in group]), 0),
        }
        out.append(rec)
    return header, out


def build_cleanup(run_rows, main_rows, smoke_rows, cleanup_rows):
    header = ["scope", "key", "by", "lines", "unique_samples", "unique_runs"]
    out = []
    by_event = {}
    for row in cleanup_rows:
        key = (row.get("event", ""), row.get("by", ""))
        rec = by_event.setdefault(key, {"lines": 0, "samples": set(), "runs": set()})
        try:
            rec["lines"] += int(float(row.get("lines", "0") or 0))
        except ValueError:
            pass
        if row.get("sample_id"):
            rec["samples"].add(row["sample_id"])
        if row.get("run_id"):
            rec["runs"].add(row["run_id"])
    for (event, by), rec in sorted(by_event.items()):
        out.append({"scope": "event", "key": event, "by": by, "lines": rec["lines"],
                    "unique_samples": len(rec["samples"]), "unique_runs": len(rec["runs"])})
    for tier, rows in (("main", main_rows), ("smoke", smoke_rows)):
        if not rows:
            continue
        samples = {r.get("sample_id", "") for r in rows}
        runs = {r.get("run_id", "") for r in rows}
        for metric, field in (("rows", None), ("ok", "ok"), ("verified", "verified"), ("space_ok", "space_ok"),
                              ("fail", "status_fail"), ("timeout", "status_timeout"),
                              ("root_absent", "root_absent"), ("root_empty", "root_empty")):
            if field is None:
                count = len(rows)
            elif field == "status_fail":
                count = sum(1 for r in rows if r.get("status") == "fail")
            elif field == "status_timeout":
                count = sum(1 for r in rows if r.get("status") == "timeout")
            else:
                count = sum(1 for r in rows if r.get(field) == "1")
            out.append({"scope": "tier", "key": f"{tier}:{metric}", "by": "samples", "lines": count,
                        "unique_samples": len(samples), "unique_runs": len(runs)})
    return header, out


def build_failures(run_rows, sample_rows):
    header = ["level", "tier", "run_id", "sample_id", "size_mib", "case", "arm", "round", "sample_idx",
              "status", "ok", "verified", "space_ok", "root_absent", "root_empty",
              "error_type", "error", "detail"]
    out = []
    for run in run_rows:
        if run.get("status") != "ok":
            out.append({
                "level": "run", "tier": run.get("tier", ""), "run_id": run.get("run_id", ""),
                "status": run.get("status", ""), "detail": run.get("note", ""),
            })
    for row in sample_rows:
        failed = (row.get("status") != "ok" or row.get("ok") != "1" or
                  row.get("error", "") != "" or row.get("space_ok") == "0" or
                  row.get("root_absent") != "1" or row.get("root_empty") != "1")
        if not failed:
            continue
        out.append({
            "level": "sample", "tier": row.get("tier", ""), "run_id": row.get("run_id", ""),
            "sample_id": row.get("sample_id", ""), "size_mib": row.get("size_mib", ""),
            "case": row.get("case", ""), "arm": row.get("arm", ""), "round": row.get("round", ""),
            "sample_idx": row.get("sample_idx", ""), "status": row.get("status", ""),
            "ok": row.get("ok", ""), "verified": row.get("verified", ""),
            "space_ok": row.get("space_ok", ""), "root_absent": row.get("root_absent", ""),
            "root_empty": row.get("root_empty", ""), "error_type": row.get("error_type", ""),
            "error": row.get("error", ""), "detail": row.get("space_error", ""),
        })
    return header, out


def compute_checks(run_rows, sample_rows, cleanup_rows):
    main = [r for r in sample_rows if r.get("tier") == "main"]
    smoke = [r for r in sample_rows if r.get("tier") == "smoke"]
    main_runs = [r for r in run_rows if r.get("tier") == "main"]

    checks = {
        "n_runs_main": len(main_runs),
        "n_runs_smoke": sum(1 for r in run_rows if r.get("tier") == "smoke"),
        "n_main_rows": len(main),
        "n_smoke_rows": len(smoke),
        "expected_main_rows": EXPECTED_SAMPLE_ROWS,
        "n_ok": sum(1 for r in main if r.get("ok") == "1"),
        "n_verified": sum(1 for r in main if r.get("verified") == "1"),
        "n_space_ok": sum(1 for r in main if r.get("space_ok") == "1"),
        "n_fail": sum(1 for r in main if r.get("status") == "fail"),
        "n_timeout": sum(1 for r in main if r.get("status") == "timeout"),
        "n_root_absent": sum(1 for r in main if r.get("root_absent") == "1"),
        "n_root_empty": sum(1 for r in main if r.get("root_empty") == "1"),
        "verification_scope_full": sum(1 for r in main if r.get("verification_scope") == "full"),
    }
    checks["unique_sample_ids"] = len({r.get("sample_id", "") for r in main}) == len(main) and len(main) > 0
    # ABBA plan: each (size, case, round) in main has exactly 4 rows with arms ws,cs,cs,ws in sample_idx order
    cells = {}
    for r in main:
        key = (str(r.get("size_mib", "")), str(r.get("case", "")), str(r.get("round", "")))
        cells.setdefault(key, []).append(r)
    abba_ok = len(cells) > 0
    for key, group in cells.items():
        group = sorted(group, key=lambda r: int(float(r.get("sample_idx", "0") or 0)))
        if len(group) != 4 or [r.get("arm") for r in group] != ["ws", "cs", "cs", "ws"]:
            abba_ok = False
    expected_cells = {(s, c, str(rnd)) for s in EXPECTED_SIZES_MIB for c in EXPECTED_CASES for rnd in EXPECTED_ROUNDS}
    present_cells = set(cells.keys())
    checks["abba_plan_ok"] = abba_ok
    checks["cells_expected"] = len(expected_cells)
    checks["cells_present"] = len(present_cells)
    checks["cells_missing"] = sorted([f"{s}-{c}-r{rnd}" for (s, c, rnd) in (expected_cells - present_cells)])
    checks["cells_extra"] = sorted([f"{s}-{c}-r{rnd}" for (s, c, rnd) in (present_cells - expected_cells)])
    checks["matrix_complete"] = (len(present_cells) == len(expected_cells) and abba_ok and len(main) == EXPECTED_SAMPLE_ROWS)

    flags = {}
    for flag in VERIFY_FLAGS + WS_ONLY_FLAGS:
        target = [r for r in main if r.get("arm") == "ws"] if flag in WS_ONLY_FLAGS else main
        flags[flag] = {"true": sum(1 for r in target if r.get(flag) == "1"),
                       "false": sum(1 for r in target if r.get(flag) == "0"),
                       "empty": sum(1 for r in target if r.get(flag, "") == "")}
    checks["flags"] = flags
    ws = [r for r in main if r.get("arm") == "ws"]
    checks["digest_checks"] = {
        "payload_flat_eq_expected": sum(1 for r in main if r.get("payload_flat_sha256") and r.get("payload_flat_sha256") == r.get("expected_flat_sha256")),
        "payload_merkle_eq_expected": sum(1 for r in main if r.get("payload_v3_merkle") and r.get("payload_v3_merkle") == r.get("expected_v3_merkle")),
        "payload_tree_eq_expected": sum(1 for r in main if r.get("payload_tree_digest") and r.get("payload_tree_digest") == r.get("expected_tree_digest")),
        "source_flat_eq_expected_orig": sum(1 for r in main if r.get("source_flat_sha256") and r.get("source_flat_sha256") == r.get("expected_orig_flat_sha256")),
        "source_merkle_eq_expected_orig": sum(1 for r in main if r.get("source_v3_merkle") and r.get("source_v3_merkle") == r.get("expected_orig_v3_merkle")),
        "oldgen_flat_eq_expected_orig": sum(1 for r in main if r.get("oldgen_flat_sha256") and r.get("oldgen_flat_sha256") == r.get("expected_orig_flat_sha256")),
        "oldgen_merkle_eq_expected_orig": sum(1 for r in main if r.get("oldgen_v3_merkle") and r.get("oldgen_v3_merkle") == r.get("expected_orig_v3_merkle")),
        "oldgen_tree_eq_expected_orig": sum(1 for r in main if r.get("oldgen_tree_digest") and r.get("oldgen_tree_digest") == r.get("expected_orig_tree_digest")),
        "manifest_sha_eq_expected_merkle": sum(1 for r in main if r.get("manifest_sha256") and r.get("manifest_sha256") == r.get("expected_v3_merkle")),
        "manifest_sha_neq_expected_flat": sum(1 for r in main if r.get("manifest_sha256") and r.get("manifest_sha256") != r.get("expected_flat_sha256")),
        "workspace_flat_eq_expected": sum(1 for r in ws if r.get("workspace_flat_sha256") and r.get("workspace_flat_sha256") == r.get("expected_flat_sha256")),
        "workspace_merkle_eq_expected": sum(1 for r in ws if r.get("workspace_v3_merkle") and r.get("workspace_v3_merkle") == r.get("expected_v3_merkle")),
        "workspace_tree_eq_expected": sum(1 for r in ws if r.get("workspace_tree_digest") and r.get("workspace_tree_digest") == r.get("expected_tree_digest")),
    }

    # high variance on total_ms per cell (kept in main stats)
    high_var = []
    for (size_mib, case, arm), group in sorted({cell_key(r): [x for x in main if cell_key(x) == cell_key(r)] for r in main}.items(),
                                                 key=lambda kv: (int(kv[0][0] or 0), kv[0][1], kv[0][2])):
        vals = [num(r.get("total_ms")) for r in group if num(r.get("total_ms")) is not None]
        if not vals:
            continue
        m = statistics.median(vals)
        lo, hi = min(vals), max(vals)
        flag = ((hi - lo) / m > 1.0) if m > 0 else False
        flag = flag or (lo > 0 and hi / lo >= 2.0)
        if flag:
            high_var.append({"size_mib": size_mib, "case": case, "arm": arm, "values_ms": vals,
                             "median_ms": m, "max_over_min": (hi / lo) if lo > 0 else None,
                             "rel_range": (hi - lo) / m if m > 0 else None})
    checks["high_variance_total_ms"] = high_var

    # runs consistency
    for key in ("store_dll_sha256", "core_dll_sha256", "expected_sha256"):
        vals = {r.get(key, "") for r in main_runs if r.get(key, "")}
        checks["consistent_" + key] = len(vals) <= 1
        checks["value_" + key] = next(iter(vals), "")
    git_heads = {r.get("git_head", "") for r in main_runs if r.get("git_head", "")}
    checks["git_head"] = next(iter(git_heads), "") if len(git_heads) <= 1 else "(mixed)"
    checks["dotnet"] = next(iter({r.get("dotnet", "") for r in main_runs if r.get("dotnet", "")}), "")
    checks["os_family"] = next(iter({r.get("os_family", "") for r in main_runs if r.get("os_family", "")}), "")
    checks["runs"] = [{"tier": r.get("tier", ""), "run_id": r.get("run_id", ""), "status": r.get("status", ""),
                       "n_rows": r.get("n_rows", ""), "n_ok": r.get("n_ok", ""), "n_verified": r.get("n_verified", ""),
                       "n_space_ok": r.get("n_space_ok", ""), "n_fail": r.get("n_fail", ""),
                       "n_timeout": r.get("n_timeout", ""), "n_root_empty": r.get("n_root_empty", ""),
                       "note": r.get("note", "")} for r in run_rows]

    events = {}
    for row in cleanup_rows:
        key = row.get("event", "")
        rec = events.setdefault(key, {"lines": 0, "samples": set()})
        try:
            rec["lines"] += int(float(row.get("lines", "0") or 0))
        except ValueError:
            pass
        if row.get("sample_id"):
            rec["samples"].add(row["sample_id"])
    checks["cleanup_events"] = {k: {"lines": v["lines"], "unique_samples": len(v["samples"])}
                                for k, v in sorted(events.items())}
    return checks


def data_source_table(data_dir: Path):
    lines = ["| file | rows | bytes | sha256 |", "|---|---:|---:|---|"]
    total = 0
    for name in ("runs.csv", "samples.csv", "space.csv", "lcns.csv", "cleanup_events.csv"):
        path = data_dir / name
        if not path.is_file():
            lines.append(f"| {name} | 0 | 0 | (missing) |")
            continue
        rows = max(0, len(read_csv(path)))
        lines.append(f"| {name} | {rows} | {path.stat().st_size} | `{sha256_file(path)}` |")
        total += 1
    if total == 0:
        lines.append("")
        lines.append("（data/ 下尚无公开 CSV；实跑后先运行 `export.py` 再运行 `summarize.py`。）")
    return lines


def build_readme(out_dir, data_dir, run_rows, main_rows, smoke_rows, cells_rows, pair_rows, space_rows,
                 lcn_rows, cleanup_rows, failure_rows, checks):
    L = []
    L.append("# Starry 0.3.0 · 科目4 大文件（Windows ReFS，A=Workspace / B=ChangeSet）· 公开证据汇总（自动生成）")
    L.append("")
    L.append("> 本 README 由 `summarize.py` **仅根据公开 CSV**（`data/*.csv`）自动生成；不含绝对路径、本地身份或机器标识；")
    L.append("> 失败/空段/清理记录原样保留（不剔除样本）；`main` 为主统计，`smoke` 单列不混入。")
    L.append("")
    L.append("## 公开数据来源（脱敏 CSV）")
    L.append("")
    L.extend(data_source_table(data_dir))
    L.append("")
    L.append("## 总览（main tier）")
    L.append("")
    if main_rows:
        n = len(main_rows)
        L.append(f"- runs={checks['n_runs_main']}；rows={n}（期望 {EXPECTED_SAMPLE_ROWS}）；"
                 f"ok={checks['n_ok']}；verified={checks['n_verified']}；space_ok={checks['n_space_ok']}；"
                 f"fail={checks['n_fail']}；timeout={checks['n_timeout']}；root_absent={checks['n_root_absent']}；"
                 f"root_empty={checks['n_root_empty']}。")
        L.append(f"- 矩阵：cells={checks['cells_present']}/{checks['cells_expected']}；"
                 f"ABBA 顺序={'OK' if checks['abba_plan_ok'] else 'FAIL'}；"
                 f"完整={'YES' if checks['matrix_complete'] else 'NO'}"
                 + (f"；缺失={','.join(checks['cells_missing'])}" if checks["cells_missing"] else "") + "。")
        L.append(f"- 版本/环境：git_head=`{checks.get('git_head','')}`；dotnet=`{checks.get('dotnet','')}`；"
                 f"os_family=`{checks.get('os_family','')}`；"
                 f"store_dll_sha256=`{checks.get('value_store_dll_sha256','')}`；"
                 f"expected_sha256=`{checks.get('value_expected_sha256','')}`。")
    else:
        L.append("（尚无 `main` 公开样本数据；等待实跑完成后刷新 `export.py` → `summarize.py`。）")
    L.append("")
    if main_rows:
        L.append("## 全量验证（main，计数/分母 = 样本数）")
        L.append("")
        L.append("（`manifest_flat_matches` 预期为 0：`manifest.Sha256` 是 Store v3 Merkle 根，不是外部 flat SHA-256；"
                 "`manifest_merkle_matches` 预期满计数；`workspace_*` 仅 ws 臂 40 行分母。）")
        L.append("")
        L.append("| check | count |")
        L.append("|---|---:|")
        L.append(f"| ok / verified / space_ok | {checks['n_ok']}/{checks['n_verified']}/{checks['n_space_ok']} of {len(main_rows)} |")
        L.append(f"| verification_scope=full | {checks['verification_scope_full']} |")
        for flag in VERIFY_FLAGS + WS_ONLY_FLAGS:
            info = checks["flags"].get(flag)
            if not info:
                continue
            denom = sum(1 for r in main_rows if r.get("arm") == "ws") if flag in WS_ONLY_FLAGS else len(main_rows)
            L.append(f"| {flag}=1 | {info['true']} of {denom} (false={info['false']}, empty={info['empty']}) |")
        L.append("")
        L.append("| digest equality | count |")
        L.append("|---|---:|")
        for key, value in checks["digest_checks"].items():
            L.append(f"| {key} | {value} |")
        L.append("")
        L.append("## 计时（ms，中位 [min–max]，每臂每 cell n 见下表；`P95 N/A（n<20）`）")
        L.append("")
        L.append("`total_ms`：ws = 活文件编辑 + `Workspace.Checkpoint()`；cs = `BeginChanges` + `ReplaceRange` + `Commit()`；"
                 "`Initialize`、`Fork`、重开验证、`CheckIntegrity`、删代空间阶段与清理均不计入。"
                 "`B÷A` = ChangeSet ÷ Workspace（同轮同夹具，`<1` 表示 ChangeSet 更短）。")
        L.append("")
        for size_mib in EXPECTED_SIZES_MIB:
            rows = [r for r in pair_rows if r.get("size_mib") == size_mib]
            if not rows:
                continue
            L.append(f"### {size_mib} MiB")
            L.append("")
            L.append("| case | n ws/cs | Workspace total_ms 中位 [min–max] | ChangeSet total_ms 中位 [min–max] | B÷A 中位比 | B÷A R1 / R2 | ws edit+ckpt | cs repl+commit | ws fork | init(ws/cs) | verify(ws/cs) |")
            L.append("|---|---:|---|---|---:|---|---:|---:|---:|---:|---:|")
            for r in rows:
                L.append(f"| {r['case']} | {r['ws_n']}/{r['cs_n']} | "
                         f"{r['ws_total_ms_median']} [{r['ws_total_ms_min']}–{r['ws_total_ms_max']}] | "
                         f"{r['cs_total_ms_median']} [{r['cs_total_ms_min']}–{r['cs_total_ms_max']}] | "
                         f"{r['ratio_cs_over_ws_median_ratio']} | {r['ratio_cs_over_ws_r1']} / {r['ratio_cs_over_ws_r2']} | "
                         f"{r['ws_edit_plus_checkpoint_median']} | {r['cs_replace_plus_commit_median']} | "
                         f"{r['ws_fork_ms_median']} | {r['ws_init_ms_median']}/{r['cs_init_ms_median']} | "
                         f"{r['ws_verify_ms_median']}/{r['cs_verify_ms_median']} |")
            L.append("")
        L.append("Store 阶段计数（中位）：")
        L.append("")
        L.append("| size | case | op_hashed_bytes ws/cs | op_cloned_bytes ws/cs | op_copied_bytes ws/cs | op_cpu_ms ws/cs | peak_rss ws/cs |")
        L.append("|---|---|---|---|---|---|---|")
        for r in pair_rows:
            L.append(f"| {r['size_mib']} MiB | {r['case']} | {r['op_hashed_bytes_ws_median']} / {r['op_hashed_bytes_cs_median']} | "
                     f"{r['op_cloned_bytes_ws_median']} / {r['op_cloned_bytes_cs_median']} | "
                     f"{r['op_copied_bytes_ws_median']} / {r['op_copied_bytes_cs_median']} | "
                     f"{r['ws_op_cpu_ms_median']} / {r['cs_op_cpu_ms_median']} | "
                     f"{r['ws_peak_rss_median']} / {r['cs_peak_rss_median']} |")
        L.append("")
        L.append("## 高方差（保留在主统计，单列）")
        L.append("")
        if checks["high_variance_total_ms"]:
            L.append("| size | case | arm | 原始值 ms | 中位 ms | max/min |")
            L.append("|---|---|---|---|---:|---:|")
            for item in checks["high_variance_total_ms"]:
                vals = ", ".join(f"{v:.2f}" for v in item["values_ms"])
                L.append(f"| {item['size_mib']} MiB | {item['case']} | {item['arm']} | {vals} | "
                         f"{item['median_ms']:.2f} | {fmt(item['max_over_min'], 2)} |")
        else:
            L.append("（无高方差 cell：`(max−min)/median>1` 或 `max/min≥2` 均未触发。）")
        L.append("")
        L.append("## 共享簇与去重物理 / 删代（ReFS 4 KiB 簇，payload，不含元数据）")
        L.append("")
        L.append("`before_clone` = Initialize 后（source+base_owner）；`after_clone` = op 后（+new_owner，ws 另 +workspace_after）；"
                 "并集×4096 为去重物理；`logical_bytes` = source+base+new(+ws) 逻辑长度和；`dedup_ratio_payload` = logical ÷ after；"
                 "`old_reclaimable` = `|base_owner \\ new_owner|×4096`；`new_reclaimable` = new owner 全部簇×4096。"
                 "`delta_*` 为卷可用空间变化（每样本先差再取中位；受 TRIM/延迟影响，仅旁证，不作物理口径）。")
        L.append("")
        L.append("| size | case | arm | before B | after B | Δ B | logical B | ratio | base∩new (same) | shifted | old_unique | new_unique | old_recl B | new_recl B | gc1 del/exp | gc2 del/exp | Δdelete_old B | Δdelete_new B |")
        L.append("|---|---|---|---:|---:|---:|---:|---:|---|---:|---:|---:|---:|---:|---|---|---:|---:|")
        for r in space_rows:
            L.append(f"| {r['size_mib']} MiB | {r['case']} | {r['arm']} | {fmt_bytes(r.get('before_clone_bytes'))} | "
                     f"{fmt_bytes(r.get('after_clone_bytes'))} | {fmt_bytes(r.get('after_minus_before_bytes'))} | "
                     f"{fmt_bytes(r.get('logical_bytes'))} | {fmt(r.get('dedup_ratio_payload'), 3)} | "
                     f"{r.get('new_owner_shared_vs_base','')} ({r.get('new_owner_same_index_vs_base','')}) | "
                     f"{r.get('new_owner_shifted_suffix_shared','')} | {r.get('old_unique_clusters','')} | "
                     f"{r.get('new_unique_clusters','')} | {fmt_bytes(r.get('old_reclaimable_bytes'))} | "
                     f"{fmt_bytes(r.get('new_reclaimable_bytes'))} | "
                     f"{r.get('gc1_deleted','')}/{r.get('gc1_expired','')} | {r.get('gc2_deleted','')}/{r.get('gc2_expired','')} | "
                     f"{fmt_bytes(r.get('delta_delete_old_bytes'))} | {fmt_bytes(r.get('delta_delete_new_bytes'))} |")
        L.append("")
        L.append("## 清理与失败（保留）")
        L.append("")
        L.append("### 清理事件汇总（`data/cleanup_events.csv` 聚合）")
        L.append("")
        L.append("| scope | key | by | lines | unique_samples | unique_runs |")
        L.append("|---|---|---|---:|---:|---:|")
        for r in cleanup_rows:
            L.append(f"| {r['scope']} | {r['key']} | {r['by']} | {r['lines']} | {r['unique_samples']} | {r['unique_runs']} |")
        L.append("")
        L.append("### 运行段（含空段/失败尝试/冒烟）")
        L.append("")
        L.append("| tier | run_id | status | sizes | edits | abba | rows | ok | verified | space_ok | fail | timeout | root_empty | build | driver_exit | note |")
        L.append("|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|---|---|")
        for r in run_rows:
            L.append(f"| {r.get('tier','')} | {r.get('run_id','')} | {r.get('status','')} | {r.get('sizes','')} | "
                     f"{r.get('edits','')} | {r.get('abba_groups','')} | {r.get('n_rows','')} | {r.get('n_ok','')} | "
                     f"{r.get('n_verified','')} | {r.get('n_space_ok','')} | {r.get('n_fail','')} | {r.get('n_timeout','')} | "
                     f"{r.get('n_root_empty','')} | {r.get('build_exit','')} | {r.get('driver_exit','')} | {r.get('note','')} |")
        L.append("")
        L.append("### 失败记录（`failures.csv`）")
        L.append("")
        if failure_rows:
            L.append("| level | tier | run_id | sample_id | size | case | arm | status | ok | space_ok | root_empty | error_type | error/detail |")
            L.append("|---|---|---|---|---|---|---|---|---|---|---|---|---|")
            for r in failure_rows:
                text = r.get("error", "") or r.get("detail", "")
                if len(text) > 160:
                    text = text[:157] + "..."
                text = text.replace("|", "\\|")
                L.append(f"| {r.get('level','')} | {r.get('tier','')} | {r.get('run_id','')} | {r.get('sample_id','')} | "
                         f"{r.get('size_mib','')} | {r.get('case','')} | {r.get('arm','')} | {r.get('status','')} | "
                         f"{r.get('ok','')} | {r.get('space_ok','')} | {r.get('root_empty','')} | "
                         f"{r.get('error_type','')} | {text} |")
        else:
            L.append("（无失败记录：所有运行段 status=ok 且所有样本 ok=1/verified=1/space_ok=1/root_absent=1/root_empty=1。）")
        L.append("")
        if smoke_rows or any(r.get("tier") == "smoke" for r in run_rows):
            L.append("## smoke（缩量冒烟，不计入 main）")
            L.append("")
            L.append("| tier | run_id | rows | ok | verified | space_ok | fail | timeout | root_empty |")
            L.append("|---|---|---:|---:|---:|---:|---:|---:|---:|")
            for r in run_rows:
                if r.get("tier") == "smoke":
                    L.append(f"| smoke | {r.get('run_id','')} | {r.get('n_rows','')} | {r.get('n_ok','')} | "
                             f"{r.get('n_verified','')} | {r.get('n_space_ok','')} | {r.get('n_fail','')} | "
                             f"{r.get('n_timeout','')} | {r.get('n_root_empty','')} |")
            L.append("")
    L.append("## 口径与限制")
    L.append("")
    L.append("- **夹具**：`big-v1`（单文件 `target.bin`，SHAKE256 分块流；100/512 MiB × E1–E5；域标签与上一轮一致，"
             "`expected.json` 摘要相同）。")
    L.append("- **顺序/样本**：每 (尺寸, 编辑) 两组 ABBA = `[ws,cs,cs,ws]×2`（8 样本）；每样本独立 worker 进程与独立子目录；"
             "`ws`=Workspace（Fork 计时单列不计入 total），`cs`=ChangeSet；无 warmup。")
    L.append("- **统计**：每 (size_mib, case, arm) n 个样本，报中位 `[min–max]`；`n<20` 不报 P95；"
             "高方差 cell（`(max−min)/median>1` 或 `max/min≥2`）保留在主统计并单列；`B÷A` 比值方向为 ChangeSet ÷ Workspace。")
    L.append("- **验证**：`verified=1` 需源/结果/旧代/ws 活文件全字节流比较 + 外部平坦 SHA-256 + `tree_digest` + 独立 v3 Merkle + "
             "manifest（重开前后）+ `OpenRead(gen0)` 旧代 + `OpenRead(newHead)` 新代 + `CheckIntegrity(HashPayloads=true)` + "
             "旧代 owner LCN/文件元数据不变；`manifest.Sha256` 为 v3 Merkle（与 flat 分列，二者不混写）。")
    L.append("- **空间**：去重物理 = 角色集合 LCN 并集×4096（4 KiB 簇、payload、不含元数据；元数据 `N/A（未单独测量）`）；"
             "卷可用空间含元数据且受 ReFS TRIM/延迟影响会抖动，仅作旁证；逻辑大小/分配求和不当作去重后物理。")
    L.append("- **删代**：每样本校验后（不计入 total）删 source/ws → 设根到 newHead → `CollectGarbage(KeepLast=1, "
             "KeepClosedWorkspaces=false, MinimumAge=0, RetentionWindow=0)` 删旧代 → 复核新代 → `DeleteBranch` + GC 删新代；"
             "`space_ok=0` 只记 `space_error`，不改写计时样本 `ok`。")
    L.append("- **清理/根**：根由 `run-refs.py` 创建并最终删除；驱动只建每样本子目录 `<root>\\sNNNN`，按身份"
             "（卷序列号+文件索引）删除子目录并返回空根；`root_absent`=子目录不存在、`root_empty`=根为空且身份未变；"
             "`cleanup_failed` 事件保留。公开 CSV 不含路径/根/子目录/卷号/文件索引/随机 generation ID/pid/host/命令行。")
    L.append("- **未测/限制**：单机串行、无并发；未做 drop-cache（样本源文件写后读回处于页缓存热态）；"
             "元数据字节 N/A；每 cell n=4（`P95 N/A（n<20）`）；本表只报观测差，不把差异拆成因果比例。")
    L.append("")
    L.append("## 用法")
    L.append("")
    L.append("```")
    L.append("python -B summarize.py")
    L.append("```")
    L.append("")
    return "\n".join(L)


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="大文件 公开证据汇总（仅读公开 CSV → summary/README.md）")
    ap.add_argument("--data-dir", type=Path, default=DEFAULT_DATA_DIR)
    ap.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR)
    args = ap.parse_args(argv)
    data_dir = args.data_dir.resolve()
    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    run_rows = read_csv(data_dir / "runs.csv")
    sample_rows = read_csv(data_dir / "samples.csv")
    space_rows_all = read_csv(data_dir / "space.csv")
    lcn_rows_all = read_csv(data_dir / "lcns.csv")
    cleanup_all = read_csv(data_dir / "cleanup_events.csv")

    main_rows = [r for r in sample_rows if r.get("tier") == "main"]
    smoke_rows = [r for r in sample_rows if r.get("tier") == "smoke"]
    main_ids = {r.get("sample_id", "") for r in main_rows}
    main_space = [r for r in space_rows_all if r.get("sample_id", "") in main_ids]
    main_lcns = [r for r in lcn_rows_all if r.get("sample_id", "") in main_ids]

    cells_header, cells_out = build_cells(main_rows)
    pairs_header, pairs_out = build_pairs(main_rows)
    space_header, space_out = build_space(main_rows, main_space)
    lcns_header, lcns_out = build_lcns(main_rows, main_lcns)
    cleanup_header, cleanup_out = build_cleanup(run_rows, main_rows, smoke_rows, cleanup_all)
    fail_header, fail_out = build_failures(run_rows, sample_rows)
    checks = compute_checks(run_rows, sample_rows, cleanup_all)
    checks["data_dir_files"] = {}
    for name in ("runs.csv", "samples.csv", "space.csv", "lcns.csv", "cleanup_events.csv"):
        path = data_dir / name
        if path.is_file():
            checks["data_dir_files"][name] = {"rows": max(0, len(read_csv(path))),
                                              "bytes": path.stat().st_size, "sha256": sha256_file(path)}

    write_csv(out_dir / "summary_cells.csv", cells_header, cells_out)
    write_csv(out_dir / "summary_pairs.csv", pairs_header, pairs_out)
    write_csv(out_dir / "summary_space.csv", space_header, space_out)
    write_csv(out_dir / "summary_lcns.csv", lcns_header, lcns_out)
    write_csv(out_dir / "summary_cleanup.csv", cleanup_header, cleanup_out)
    write_csv(out_dir / "failures.csv", fail_header, fail_out)
    (out_dir / "checks.json").write_text(json.dumps(checks, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    readme = build_readme(out_dir, data_dir, run_rows, main_rows, smoke_rows, cells_out, pairs_out,
                          space_out, lcns_out, cleanup_out, fail_out, checks)
    (out_dir / "README.md").write_text(readme + "\n", encoding="utf-8")

    print(f"main rows={len(main_rows)} cells={checks['cells_present']}/{checks['cells_expected']} "
          f"matrix_complete={checks['matrix_complete']} failures={len(fail_out)}")
    print(f"wrote {out_dir} (summary_cells.csv, summary_pairs.csv, summary_space.csv, summary_lcns.csv, "
          f"summary_cleanup.csv, failures.csv, checks.json, README.md)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
