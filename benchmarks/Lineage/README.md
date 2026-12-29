# 5C — independent lineage space experiment (Windows ReFS)

This is a single-process, serial experiment, not a product command or a test of related forks.
Only the operator may supply a **fresh, private, already existing** `R:\ff-dev-<32hex>` directory.
Do not supply a drive root, existing dataset, junction, symlink, extra path components or a trailing slash.
The caller owns and eventually removes that parent. The process checks its spelling, resolved path,
volume capabilities and directory identity, never lists the parent or the drive root, and creates a
fresh `lineage-<guid>` child per sample. It holds a per-parent named mutex during a sample and
pins its directories against rename. In `finally` it checks the child identity before removing only
that child. An unprovable identity stops cleanup rather than deleting an unknown directory.
Keep other work off the test volume. Never override storage, protection or journal settings.

From the repository root (PowerShell; `$root` supplied by the operator, **not** created by this program):

```powershell
$out = Join-Path $PWD 'benchmarks/Lineage/obj/isolated'
dotnet build benchmarks/Lineage/Lineage.csproj -c Release --artifacts-path $out -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'build failed' }
dotnet (Join-Path $out 'bin/Lineage/release/Lineage.dll') $root 3 > lineage.csv
if ($LASTEXITCODE) { throw 'incomplete run; retain partial CSV and stderr' }
```

The optional second argument is 1–20 rounds (default 3). Each round covers 18 samples in 9
pairs. The order alternates baseline/cache, then cache/baseline. One round is raw observations
only. There is no warm-up discard. Record the commit, SDK, host and run order alongside the
CSV. Standard output is CSV only. A failure aborts with a nonzero exit and diagnostic on stderr;
there is no fabricated row for a failed sample. Each completed row is emitted after child cleanup.

## Inputs, timing and checks

| File bytes | Files per source | Purpose |
| ---: | ---: | --- |
| 1,023 | 256 | sub-4-KiB negative control; not a clone candidate on this volume |
| 65,553 | 64 | small, cloneable prefix and non-aligned tail |
| 2,097,169 | 16 | multiple Store payload leaves and non-aligned tail |

Each sample writes **two separate** sources with different names and newly written files, never
cloned or hard-linked. Within a source every SHA-256 is distinct. B reuses 0/50/100% of A's
content seeds by file (and by byte count). Each write is flushed; independent flat SHA-256
checks enforce the actual overlap. Input receipts hash sorted UTF-8 `name + NUL + uppercase
flat SHA-256 + LF` records. These receipts are not v3 Merkle roots. Both arms create a fresh
SnapshotStore. The only policy difference is the optional, initially empty ContentStore.
Each source is published via a separate `Initialize`, not a fork of the first generation.

- `a_initialize_ms`/`b_initialize_ms` include publication. The B measurement includes any cache
  lookup, verification, clone, tail copy, fallback and miss population. `*_save_phase_ms` is the
  Store Save phase sum, potentially overlapping other phases; do not add it to wall time.
  `*_save_cloned_b` includes ordinary cloning from input and is **not** a savings figure.
- `reservation_keys` counts actual keys in this fresh cache's rotation hints, not successful
  clones. `post_reserved_key_open_sha_ms` is a separate post-import, warm, known-key open and
  full flat-hash probe of these blobs. It is not the internal hit latency or a baseline time.
  Empty fields are not applicable. The sub-cluster and zero-overlap controls may have no hits.
- `pre_sha_ms` is full input verification. `post_inputs_and_heads_sha_integrity_ms` rechecks both
  entire inputs and both published namespaces and streams via `VisitFiles`, plus Store integrity.
  After removing the inputs, retire only A, synchronously sweep unreferenced Store data, verify B,
  collect the cache separately, and verify B again on a fresh Store instance **without** a cache.
  No pins, retained drafts, or workspace roots are present. GC completion checks the retired generation,
  pending work, the cache object directory and the exact count of healthy generations.
- `delete_a_head_ms` is only pointer removal. `store_gc_ms` and `cache_gc_ms` time their respective
  synchronous sweeps. The separate validation and inventory columns are **not** included in those times.
  `sample_including_verify_cleanup_ms` includes fixture generation, validation, observation and cleanup.

## Space accounting

`pair_*` is after both inputs have been deleted so they no longer pin clusters. `after_store_gc_*`
is after dropping A and collecting the Store but **before** cache collection. `final_*` includes B,
all surviving Store files and any cache metadata left after collecting the cache. These are snapshots
of all regular files under the database and cache, including manifests, tables, counters and lock files.
The baseline has no cache. `allocation_sum_b` sums FileStandardInfo allocations and may double-count
shared storage. `store_gc_logical_b` is the Store's own accounting, not physical reclamation.

`FSCTL_GET_RETRIEVAL_POINTERS` is paginated. Each positive or zero LCN is inserted into a set;
the **full cluster** counts once, also at EOF. `ab_overlap_lcn_b` intersects the two generation
payload sets irrespective of filename and VCN. `store_cache_overlap_lcn_b` intersects all Store
and cache data. `total_unique_lcn_b` is their exact visible union, not their sum. The `*_net_visible_b`
columns are signed differences between these visible union sizes, not drive-free-space changes.
`same_aligned_prefix_b` is an input opportunity only. Pair on round/size/ratio, check input receipts,
and compare **baseline minus cache** `pair_total_unique_lcn_b`, not just the payload intersection.

Only writable files are flushed before the first pass; verification does not change sealed files.
Two complete scans compare each set and its accounting; `*_stable=0` flags disagreement and the
second observation is retained. `*_unmapped_logical_b` includes logical bytes with no visible LCN
(e.g. inline or delayed data); negative LCNs are never counted as shared. Unsupported or malformed
retrieval responses fail the sample. Do not treat absent LCNs as zero physical storage, claim exact
total disk savings, or infer equality from shared locations. Filesystem internal metadata and delayed
allocator work are not observable here. Record these limits even when scans agree.
