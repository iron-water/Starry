# BtrfsScale

Measure a single writable btrfs snapshot ioctl separately from delivery of a verified Starry workspace. The fixed matrix is **10,000 / 100,000 / 300,000 files × 1 KiB × three rounds**. Each round measures the raw ioctl, `SnapshotStore.Fork` with `UseTreeSnapshots=true`, and `SnapshotStore.Fork` with it off and `RequireBlockClone` (FICLONE). A requested path is not evidence that it ran.

## Run

From the repository root, build the benchmark explicitly. It is not necessary to build the solution. The runner loads the prebuilt `bin/Release/net11.0/BtrfsScale.dll` by directory name.

```bash
dotnet build benchmarks/BtrfsScale/BtrfsScale.csproj -c Release -warnaserror
bash scripts/ci/Run-BtrfsTests.sh --size-mb 8192 --timeout 7200 \
  --projects benchmarks/BtrfsScale
```

For a smoke test, use `STARRY_SCALE_QUICK=1 bash scripts/ci/Run-BtrfsTests.sh --projects benchmarks/BtrfsScale`. It checks all three paths over 1,000 files in one round, writes `quick: true` in the environment and final records, and emits three samples and **no medians**. It is not a scale result. Leave `STARRY_SCALE_QUICK` unset for the full matrix.

To measure nonempty subvolume deletion separately, use a **fresh invocation** with `--mount-options noatime,user_subvol_rm_allowed`. The default `noatime` run exercises cleanup without this privilege. Do not combine the two environments into one distribution. The runner checks the sparse-image space budget; allow extra space for metadata and deleted roots pending kernel cleanup. Its 1 GiB default is not a sizing recommendation for this matrix.

The only accepted benchmark arguments are `--btrfs <account-home>/ff-grand-<32 lowercase hex digits>/mnt`, supplied by the runner. The benchmark independently resolves the current effective UID's canonical home with `getpwuid_r` and `realpath`; it does not trust `$HOME` to establish that boundary. Run as the non-root owner, not via `sudo dotnet`. The benchmark checks the runner's marker, private working directory, redirected `HOME`, mount ID, loop source, top-level btrfs tree, owner and capabilities. It exclusively creates one random child of the mount and never formats, mounts or configures devices. A changed identity or unexpected nested mount stops the run. In that case the runner owns cleanup of the disposable image; the benchmark does not blindly delete an unverified tree.

The executable writes JSON Lines to standard output. On success the runner forwards `logs/BtrfsScale.log` to stdout before cleanup. Save the runner output, including its exit status and `CLEAN` result. Select lines beginning with `{` to extract the benchmark records. Do not interpret the runner's `PASS` banner as a timing report.

## Method

- Each size gets a new database, one plain source, and one read-only generation shared by all nine samples. `baseline` reports writing the fixture, `Initialize`, and independently verifying the sealed generation. Every file is uniquely seeded from its path index, 1,000 files per directory. No workload preparation is charged to `forkMs`.
- Each sample uses a new destination. Order rotates `ioctl → snapshot → ficlone`, `snapshot → ficlone → ioctl`, `ficlone → ioctl → snapshot`. Store samples use a fresh instance with the read-index cache disabled and manual draining; only `UseTreeSnapshots` differs. No pool, cache flush, artificial JIT warmup or forced GC. The first round includes first-use costs. A fresh directory does **not** imply a cold page cache. Loopback and WSL2 numbers are reference data, not native disk results.
- `ioctlMs` times only `BTRFS_IOC_SNAP_CREATE_V2` including the interop call. No timing for source traversal, descriptor setup, identity proof or deletion is attributed to this value. The writable child must have a new UUID and the correct parent UUID and parent directory. This is not a Store `Fork`.
- `forkMs` is wall time from `store.Fork(generation, destination)` to return. Includes manifest loading, actual materialization, Store verification and binding. Snapshot use requires the expected writable subvolume lineage and zero per-file transfer. FICLONE requires an ordinary directory and `Apply.ClonedBytes == fileCount × 1024` with zero copied bytes. A sub-cluster byte-copy threshold can otherwise mask a miss even under strict clone mode. `actual` reports `physical` or `mixed` instead of crediting such a sample to FICLONE. Every miss suppresses that group's median and causes a nonzero exit. Cloned bytes count the logical bytes covered by successful ioctls, **not** physically shared bytes or space saved. In particular btrfs can store small contents inline. The control path goes from Store `Apply` through `ManifestCopyWorker.Copy`, `CopyFilePortable`, `LinuxReflink.CopyFile` and `CopyFileLinux` to `Native.TryCloneFileLinux`; strict mode with `SmallFileBytes=0` requests FICLONE even for 1 KiB.
- `firstReadMs` is the first consumer open, complete 1 KiB read, EOF check and close after delivery. The index is one quarter, one half or three quarters through the corpus by round. It is not a claim about uncached storage latency. `identityProbeMs` is a separate post-delivery root probe, not an estimate subtracted from `forkMs`.
- `verifyMs` is an external full topology, exact name/count, length, EOF and byte-for-byte check against the same independent deterministic oracle on **all three paths**. No sample is emitted until this check and reclamation succeed. The generation is reverified at the end of the size.
- `destroyMs` ends when the name is released by `Destroy` or the raw snapshot is removed. `drainMs` measures explicit `DrainReclaimsAsync` plus queue checks (zero on the raw path). `reclaimMs` spans both, including identifying deferred work. The raw path attempts verified subvolume deletion, then synchronous clear and `rmdir`; Store retirement is labelled by observed queue state. Completion means directory removal and an empty Store queue, **not** kernel extent reclamation or `btrfs subvolume sync`. `cleanup` separately covers generation GC, draining and ordinary-directory cleanup.

## Profiles and acceptance

The `environment` row includes the PID, runtime, CPU/worker counts, allocation unit, mount identity and removal permissions. Each Store `sample` includes process CPU time, approximate process-wide managed allocation delta, and `SnapshotStore.TakeTimings()` for precisely one fork. Inspect `LoadIndex`, `Apply`, `Scan`, `Preflight`, `CopyFiles` and `WriteBinding` before assigning scaling costs to the snapshot operation. Some phases nest: for example snapshot `Scan` can be inside `Apply`; worker/copy/hash times are cumulative across workers. Do not sum these columns or subtract an independent ioctl sample from a fork to claim exact overhead.

For profiler correlation the `Starry-BtrfsScale` EventSource emits `StageStart` / `StageStop` with operation, file count, round and requested path. The `sample` span contains separate `fork`, `verify` and `reclaim` spans for Store runs. `RawSnapshot.Create`, `Suite.MeasureFork`, `SnapshotStore.Apply` and `Corpus.Verify` are distinct sampling entry points. Keep instrumented captures separate from reference runs.

A complete run has 27 `sample` rows, nine `median` rows, and an `end` row with `missed: 0`, `cleaned: true` and `passed: true`. Keep all three rounds. Reject missing data, any recorded miss, any failed verification, a nonzero process or runner exit, or a failed runner cleanup. Missing metrics are `null`, not zero-time wins.
