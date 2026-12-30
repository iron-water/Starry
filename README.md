# Starry

**Real, versioned project workspaces for `.NET 11` — cross-platform copy-on-write directory cloning and Store v3 snapshots, without virtual drives, FUSE/NFS/ProjFS layers, or a required background service.**

Starry 0.3.0 is the renamed continuation of FuFuReFS 0.2.0. It gives AI coding agents, parallel test runners and build pipelines isolated, ordinary folders on disk, then adds local branches, snapshots, merges and safe recycling through **Starry.Store**. Cloning uses each filesystem's native copy-on-write path when available and falls back to safe copying otherwise; ReFS is one Windows backend, not the product boundary.

**English** · [简体中文](README.zh-CN.md) · [English Wiki](https://github.com/iron-water/Starry/wiki/English) · [中文 Wiki](https://github.com/iron-water/Starry/wiki) · [License](LICENSE)

---

## Why Starry?

- **Real folders when tools expect real folders**: A workspace is an ordinary writable directory. Compilers, IDEs, shells and test runners use normal OS file handles; Starry never sits on the read/write path.
- **Copy-on-write with a safe fallback**: Unchanged files share blocks on ReFS, btrfs/XFS (reflink), bcachefs/OCFS2 and APFS; other filesystems or cross-volume copies use multi-threaded byte copying so the same code works everywhere.
- **Edit without creating a directory**: `LogicalWorkspace` and `ChangeSet` read, search, patch and merge directly inside a Store branch; materialize a real folder only when an external tool needs one.
- **Small, dependency-free core**: Pure `.NET 11`, no third-party NuGet packages, and no service required. The optional Windows daemon is a plain executable you start and stop yourself.

---

## Assemblies and layers

```text
Your app / build runner / AI agent
   ├── Starry         -> Trees: clone, sync, delete, cold batch reads, offline audit, ContentStore
   ├── Starry.Store   -> branches, snapshots, logical editing, merges, history, GC, backups
   └── Starry.Client / Starry.Daemon (optional, Windows) -> keep-alive named-pipe service
```

| Assembly | Use it for | Platforms |
| --- | --- | --- |
| **`Starry`** | Cloning and syncing directory trees, explicit cold batch reads, offline Windows ACL/ADS audit, fast tree deletion, `ContentStore`. | Windows (ReFS CoW; NTFS fallback), Linux (btrfs/XFS reflink; ext4 fallback), macOS (APFS) |
| **`Starry.Store`** | Store v3 branches, checkpoints, three-way merges, logical workspaces, compact drafts, history/blame, reuse pools, local backups. | Cross-platform (`.NET 11`), depends only on `Starry` |
| **`Starry.Client` + `Starry.Daemon`** (optional) | Keeping one store hot across short-lived Windows processes over a local named pipe, with warm leases, background reclaim drain and signed restart reuse. | Windows only; the libraries work without it |

All four production projects target `net11.0` and set `<IsAotCompatible>true</IsAotCompatible>`.

---

## Quick Start

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/) and `net11.0+`:

```sh
git clone https://github.com/iron-water/Starry.git

# Core cloning, sync, batch reads and offline audit:
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry/Starry.csproj

# Store v3 branches, snapshots, logical editing and merges:
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry.Store/Starry.Store.csproj

# Optional Windows daemon client:
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry.Client/Starry.Client.csproj
```

The core static class is `Starry.Trees`; after `using Starry;` call `Trees.CloneDirectory(...)`.

### 1. Clone, sync and clean up a folder

```csharp
using Starry;

var cloned = Trees.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Files: {cloned.Files}, cloned bytes: {cloned.ClonedBytes}");

var synced = Trees.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Updated: {synced.Files}, deleted: {synced.DeletedFiles}");

Trees.DeleteDirectory(@"R:\work-01");
```

### 2. Branch, edit in a real folder, checkpoint and merge

```csharp
using Starry.Store;

var store = SnapshotStore.Open(@"R:\history");
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");

using var work = store.Fork("main", @"R:\agent-work");
var startHead = work.Base;
File.WriteAllText(Path.Combine(work.Root, "notes.txt"), "done\n");

var checkpoint = work.Checkpoint();
var published = store.Publish(work, "main", startHead, MergeRules.AutoText);
Console.WriteLine(published.Published
    ? $"Merged into main at {published.Head}"
    : $"Needs conflict review against {published.Head}");
```

### 3. Edit a branch without creating a folder

```csharp
using Starry.Store;

var store = SnapshotStore.Open(@"R:\history");
var seed = store.Head("main");

using var session = store.CreateLogicalWorkspace("task-42", seed);
using var changes = session.BeginChanges();
changes.CreateDirectory("notes");
changes.Write("notes/status.txt", "state=ready\n"u8);
changes.EditText("notes/status.txt", "ready", "verified");

var commit = changes.Commit();
foreach (var hit in session.FindText("verified", "notes/*.txt"))
    Console.WriteLine($"{hit.Path} line {hit.Line}");

// Materialize an ordinary writable folder only when an external tool needs one.
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## Store v3: one binary manifest, clear digest rules

`Starry.Store` writes the v3 format (`Starry.Store/3/{Windows|Unix}`). Each generation has one authenticated binary `manifest.bin` with an `FFPG\x03` root header, `FFPL\x03` leaf pages, `FFPD\x03` directory hashes and the authenticated root; a forked generation may add an `FFPI\x03` identity overlay while sharing unchanged leaf pages. There is no JSON+Brotli generation manifest or sidecar page-index file, and the storage ancestor chain is re-verified on load.

- **Digest rule**: `TreeEntry.Sha256` is flat SHA-256 for files below 1 MiB. Files of 1 MiB or more use a length-bound SHA-256 Merkle root over fixed 1 MiB leaf blocks. `SnapshotStore.ContentDigest(data)` and `ContentDigest(fileStream)` compute the same value for a complete payload.
- **External flat SHA-256**: receipts describing external bytes keep whole-file SHA-256: `UnifiedPatchFileChange.OldSha256` / `NewSha256`, `MergeSessionResolution.Sha256` for explicit-content resolutions, `BackupFile.Sha256` from `PlanBackup()`, and `ChunkReceipt.Sha256` used by `LocalBackup`.
- **Breaking identifier change**: FuFuReFS 0.2.0 stores used `FuFuReFS.Store/3/...`; Starry 0.3.0 uses `Starry.Store/3/...` (companion formats also use `Starry.*`, for example `Starry.Compact/1`, `Starry.Chunks/1`, `Starry.Extents/1`, `Starry.SmallPack/1` and `Starry.LocalBackup/1`; `ContentStore` uses `Starry/1/SHA256`). There is no compatibility layer: `SnapshotStore.Open` throws `InvalidDataException` for a FuFuReFS, old or unknown store and leaves the directory untouched. To migrate, create a new empty Starry store directory, import a clean working tree with `Initialize`, verify, then switch over and retire the old directory. Same-volume ReFS block cloning still shares unchanged files during import.

```csharp
var store = SnapshotStore.Open(@"R:\history-v3"); // empty directory -> Starry.Store/3/...
store.Initialize("main", @"R:\baseline");         // fresh import; old FuFuReFS store is untouched
```

---

## Explicit cold batch reads

Single-file hot paths stay synchronous. For bulk scans of freshly cloned or cold-identity files, opt into the explicit batch APIs:

```csharp
using Starry;
using Starry.Store;

string[] paths = Directory.GetFiles(@"R:\work-01");

// Low-level cold batch read (Windows: overlapped IOCP; other platforms: sequential).
Trees.ReadFilesBatch(paths, (index, bytes) =>
{
    Console.WriteLine($"{paths[index]}: {bytes.Length} bytes");
}, new BatchReadOptions { QueueDepth = 64, MaxBufferBytes = 1 << 20 });

// Authenticated batch visit over an immutable Store snapshot.
var store = SnapshotStore.Open(@"R:\history");
store.VisitFilesBatch(store.Head("main"), (entry, bytes) =>
{
    Console.WriteLine($"{entry.RelativePath}: {bytes.Length} bytes");
}, include: e => e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
```

Batch reads reject directories and links. `VisitFilesBatch` pins the generation and verifies length and `ContentDigest` by default. Callback order may differ from input order when the queue depth is greater than one; the callback index always matches the input index. Non-Windows platforms use sequential reads with the same semantics; on Windows, `QueueDepth = 1` without `NoBuffering` also stays sequential.

---

## Optional local service (Windows)

The libraries never require a service. When short-lived processes share one store, `Starry.Daemon` keeps it open behind a local keep-alive named pipe and `Starry.Client.DaemonClient` talks to it.

Start from the repository root (the solution builds all four production projects):

```powershell
dotnet run --project src/Starry.Daemon -c Release -- --store R:\history-v3 --pipe starry-main --branch main
```

The daemon pre-allocates its keep-alive pipe instances and prints `READY` once the store is open. `--store` and `--pipe` are required; `--branch` defaults to `main`, `--capacity` to `1` (1–16 idle pool entries), `--max-pending` to `16` and `--max-bytes` to `8589934592`. It runs only on Windows, requires a local fixed-drive v3 store, and allows one daemon per store (`locks/daemon.lock`).

```csharp
using Starry.Client;

using var client = new DaemonClient("starry-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v3", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // return the workspace to the warm pool
Console.WriteLine(client.Status());
client.Shutdown();            // graceful stop; refuses while leases are active
```

- **Permissions**: all pipe instances use `PIPE_REJECT_REMOTE_CLIENTS`; the first uses `FILE_FLAG_FIRST_PIPE_INSTANCE`, and the DACL grants access only to the current logon SID. Both sides verify the peer process token (user, logon SID, integrity level, session, elevation type and filtered-token state; AppContainer and restricted tokens are refused). The daemon pins its store and private `<store>.daemon` directories, rejects reparse points and foreign-format stores, and keeps managed workspaces under `<store>.daemon/work/<guid>` and pools under `<store>.daemon/pools/`.
- **Fallback**: if the first connection fails and `fallbackStore` was supplied, `DaemonClient` runs the same operations in-process against the store; once a request is sent it never switches transports or retries a mutation. If a restart proof cannot be verified, unproven pool entries are reclaimed and the daemon serves cold forks instead. `StoreOptions.UseJournalNames` is on by default and caches an unprivileged fallback on access denied.
- **Signing**: a graceful stop seals idle pool entries into a restart record signed with HMAC-SHA256 using a fresh one-use 32-byte key. The key and state-file identity live only in a DPAPI-protected per-user profile (`%LOCALAPPDATA%\Starry\Daemon\pools`), and the ticket is consumed before any pool directory is touched. A crash or forced kill does not seal; mismatched or unproven entries are reclaimed on the next start.
- **Stopping**: call `client.Shutdown()` with no active leases, or press `Ctrl+C` in the daemon console. `client.Shutdown()` refuses while leases are active; return, destroy or release them first.

- **Publication**: `Checkpoint(id)` is private. Check `Capabilities().SupportsCheckpointAndPublish`, stop writers and call `CheckpointAndPublish(id, expectedHead, requestId)` for a compare-and-swap on the bound branch. Conflicts keep the candidate private. For a lost reply use `QueryPublication` with the original client, lease, expected head and ID before releasing the lease. Reconcile an unknown outcome instead of blindly resubmitting.
- **Scheduling**: serial by default, with background refill off. Try `--scheduler parallel --cold-slots 1 --pool-slots 2` separately from `--refill true`. `--capacity` limits idle entries; it cannot guarantee availability. `Return` may retire an unsafe or unadmitted tree; `Destroy` never parks it. Use `--diagnostics <new-file>` in a separate diagnostic run.
- **Batch reads**: `Trees.ReadFilesBatchAdaptive` uses manifest sizes and bounds outstanding bytes and handles. The existing `ReadFilesBatch` keeps its explicit settings. External tools still access their files directly.

---

## Explicit offline security audit (Windows)

`Trees.AuditSecurity(path, options, cancellationToken)` is an explicit, read-only, offline audit of Windows owner/group/DACL and named data streams (ADS). It is never called by clone, sync, fork, checkpoint or any other hot path; it opens metadata with read-only `OBJ_DONT_REPARSE` handles, reads no file data and never follows reparse points.

```csharp
using Starry;

var report = Trees.AuditSecurity(@"R:\work-01");
Console.WriteLine($"complete={report.Complete} clean={report.Clean} " +
    $"files={report.Files} dirs={report.Directories} links={report.Links} " +
    $"named streams={report.NamedStreams}");
foreach (var entry in report.Entries)
    Console.WriteLine($"{entry.RelativePath}: ACL {entry.AclStatus}, streams {entry.StreamsStatus}");
```

Each `SecurityAuditEntry` records `Owner`, `Group`, `DaclPresent`, `DaclProtected`, `DaclAceCount`, `DaclSha256`, `NamedStreams` and explicit `AclFailure` / `StreamsFailure` / `EnumerationFailure` details. `SecurityAuditReport.Complete` is true only when every entry was inspected without error, denial, link skip or truncation; `Clean` also requires owner/group, a present non-empty DACL and no named streams. Missing paths, access denials, oversized descriptors/stream buffers and truncation are recorded rather than swallowed; cancellation throws `OperationCanceledException`. `SecurityAuditOptions` bounds the scan (`MaxEntries` 1,000,000; `MaxDepth` 128; descriptor/stream buffers 64 KiB). Non-Windows platforms throw `PlatformNotSupportedException`.

---

## Platforms, CI and backend boundaries

| Platform | Current copy-on-write path | Fallback / status |
| --- | --- | --- |
| Windows | ReFS block cloning; ReFS USN journal for incremental sync/checkpoint | NTFS or unsupported volumes use physical copy; USN-dependent paths fall back to full scans. CI: `windows-latest`; self-hosted ReFS workflow. |
| Linux | Whole-file `FICLONE` on supported volumes. Opt in to btrfs subvolume snapshots with `StoreOptions.UseTreeSnapshots`. | Plain directories and nested subvolumes retain a per-file path. ext4 uses physical copy. The `btrfs.yml` job exercises a private loopback image. |
| macOS | Per-file APFS `clonefile` | Physical copy elsewhere. Code and tests exist, but no macOS CI job or benchmark yet; directory cloning is planned. |

- **No virtual filesystem**: Starry does not use FUSE, NFS, ProjFS, WinFsp or kernel drivers, and does not mount anything. A delivered workspace is an ordinary directory; external tools read and write it directly.
- **Capabilities**: `Trees.Probe(path).Features` distinguishes file and range clones, snapshots, journals, change stamps and batch I/O. A btrfs stamp or privileged tree search supplies hints only: Starry verifies every file on the read-only candidate before publishing it.
- **Scoped execution**: `logical.GetExecutionRoot(destination, ["src", "build/output"])` materializes declared inputs, outputs and necessary parents. Declare both sides of renames. `PublishExecution()` does not delete omitted paths. Use a full fork if dependencies are unknown. This is not a process sandbox.
- **Unrelated imports**: `StoreOptions.CrossLineageStore` accepts a disjoint `ContentStore`. It trades additional verification and cache maintenance for shared extents across independently imported trees. Sub-cluster files cannot share whole ReFS clusters.

CI lives in `.github/workflows/test.yml` (portable build, tests and `dotnet pack` on `windows-latest` and `ubuntu-latest`) and `.github/workflows/refs.yml` (native ReFS tests on a `self-hosted, windows, refs` runner when repository variable `STARRY_REFS_ROOT` or dispatch input `refs_root` is configured; never triggered by pull requests). `scripts/ci/Resolve-RefsRoot.ps1` validates the configured ReFS root before tests run.

---

## Status, roadmap and historical data

- **Starry 0.3.0** breaks source and disk identity compatibility with FuFuReFS 0.2.0. Keep old data intact and initialize a new store from an exported tree. Store v3 retains fixed-size Merkle leaves.
- **Historical benchmark data is sealed**: benchmark records produced before the rename belong to FuFuReFS 0.2.0 (for example the 2026-12-29 paired runs). They are the baseline for the rename, not Starry 0.3.0 measurements, and must not be presented as new Starry performance.
- [0.3.0 measurements and limitations](benchmarks/PerformanceMatrix/results/2026-12-30/): at 16 clients, parallel dispatch cut the mixed-workload 1 KiB first-read P95 from 7,056 ms to 4.76 ms, but per-wave median throughput fell from 1.67 to 1.39 clients/s with one cold slot. Serial scheduling stays the default. These are local results, not service guarantees. APFS directory cloning awaits validation on real macOS hardware.
- In the 10k-file W2 loop, the median of three per-round medians for commits 2 through 20 was 25.03 ms (CLR) and 25.16 ms (NativeAOT). First commits took 170.88 and 163.52 ms respectively. Adaptive reading missed its synchronous baseline at 300k × 1 KiB and remains opt-in. [Recompute the results](benchmarks/PerformanceMatrix/results/2026-12-30/README.md).

---

## Learn more (GitHub Wiki)

Detailed guides, option tables, platform limits and architecture notes live in the bilingual GitHub Wiki:

- **[English Documentation Hub](https://github.com/iron-water/Starry/wiki/English)**
  - [Core Cloning & Sync](https://github.com/iron-water/Starry/wiki/EN-Core-Clone-and-Sync) · [Store & Generations](https://github.com/iron-water/Starry/wiki/EN-Store-and-Generations) · [Logical Workspaces & Compact](https://github.com/iron-water/Starry/wiki/EN-Logical-Workspaces-and-Compact)
  - [Merging, History & Backups](https://github.com/iron-water/Starry/wiki/EN-Merge-History-and-Backup) · [Reuse, Batches & Tuning](https://github.com/iron-water/Starry/wiki/EN-Reuse-Batches-and-Tuning) · [Daemon & NativeAOT](https://github.com/iron-water/Starry/wiki/EN-Daemon-and-NativeAOT)
  - [Platform Limits & Benchmarks](https://github.com/iron-water/Starry/wiki/EN-Platform-Limits-and-Benchmarks) · [Build & Test](https://github.com/iron-water/Starry/wiki/EN-Build-and-Test)
- **[中文文档总入口](https://github.com/iron-water/Starry/wiki)**（完整中文百科指南）

---

## Versioning

The four product projects share `build/Version.props`. Run `pwsh -NoProfile -File eng/git/install-hooks.ps1` once per clone. On stable versions the repository hooks increment the patch for commits touching `src/`, `tests/`, `build/` or root build inputs. Documentation, benchmarks, explicit version edits and prereleases keep their version. Set `STARRY_SKIP_VERSION_BUMP=1` to skip an increment.

| Change | Example | How it works |
|---|---|---|
| Daily | `0.3.0 → 0.3.1` | Automatic patch increment, ordinary CI only |
| Minor | `0.3.1 → 0.4.0` | `pwsh -File eng/version.ps1 -Bump minor`, Windows release candidate |
| Major | `0.4.2 → 1.0.0` | `pwsh -File eng/version.ps1 -Bump major`, Windows and Linux release candidate |

Run `pwsh -File eng/version.ps1` to see the version. Add `-DryRun` to preview a bump. `eng/ci/detect-release.ps1` compares the candidate with existing `vX.Y.Z` tags. Explicit tags and manual dispatches run candidate checks. These checks leave tagging and publication to the maintainer. Regular CI still tests both platforms.

## Build, test and CI

```sh
dotnet build Starry.sln -c Release -warnaserror
dotnet run --project tests/Starry.Tests --no-build -c Release
dotnet run --project tests/Starry.Store.Tests --no-build -c Release
```

For native ReFS checks on Windows, pass an existing directory on a real ReFS volume (add `--quota` to the core suite for reference-limit recovery):

```powershell
dotnet run --project tests/Starry.Tests --no-build -c Release -- --refs R:\ --quota
dotnet run --project tests/Starry.Store.Tests --no-build -c Release -- --refs R:\
```

`Starry.sln` contains the four production projects and both test console projects. The CI workflows are described under “Platforms, CI and backend boundaries”.

## License

Licensed under [APACHE2.0NC-1.0](LICENSE) (`SPDX-License-Identifier: LicenseRef-APACHE2.0NC-1.0`) — Apache 2.0 terms with an Anthropic exclusion.