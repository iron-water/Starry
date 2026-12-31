# Starry

**Real, versioned project workspaces for `.NET 11` — cross-platform copy-on-write directory cloning and Store v4 snapshots, without virtual drives, FUSE/NFS/ProjFS layers, or a required background service.**

Starry 0.4.0 introduces Store v4. Agents and build runners can edit independent project states in one store and borrow real directories from a bounded pool for compilers and tests. The core library uses native copy-on-write cloning where supported and falls back to ordinary copies elsewhere.

**Upgrading from Store v3?** Keep your old store and export the files you need with the previous version. Initialize a new store in an empty directory. Store v4 rejects older stores and has no in-place conversion.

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
| **`Starry.Store`** | Store v4 branches, checkpoints, three-way merges, logical workspaces, compact drafts, history/blame, execution slots, local backups. | Cross-platform (`.NET 11`), depends only on `Starry` |
| **`Starry.Client` + `Starry.Daemon`** (optional) | Sharing an open store across short-lived Windows clients using a named pipe, workspace leases and deferred cleanup. | Windows only; the libraries work without it |

All four production projects target `net11.0` and set `<IsAotCompatible>true</IsAotCompatible>`.

---

## Quick Start

Use the [.NET 11 SDK](https://dotnet.microsoft.com/) and target `net11.0` or later. Install **`StarryLive.Store`** for snapshots and workspaces. It also installs the core **`StarryLive`** package. For cloning and sync alone, install only `StarryLive`.

```sh
dotnet package add StarryLive.Store --version 0.4.0 --project MyApp/MyApp.csproj
```

The assembly names and C# namespaces remain `Starry` and `Starry.Store`. If you used the original v0.4.0 packages from GitHub, replace their package references with the new IDs. The `Starry` package on nuget.org belongs to another project.

For an offline install, download `StarryLive.0.4.0.nupkg` and `StarryLive.Store.0.4.0.nupkg` from the [v0.4.0 release](https://github.com/iron-water/Starry/releases/tag/v0.4.0) to `./feed` and append `--source ./feed` to the command above.

To reference the projects directly, clone the repository.

```sh
git clone https://github.com/iron-water/Starry.git

# Core cloning, sync, batch reads and offline audit:
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry/Starry.csproj

# Store v4 branches, snapshots, logical editing and merges:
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

## Store v4 snapshots and content identity

`SnapshotStore.Open` expects `Starry.Store/4/{Windows|Unix}`. It rejects older and unknown stores before recovery and leaves their contents intact. Initialize a new empty store from a clean working tree. Each generation has one authenticated binary `manifest.bin` with an `FFPG\x04` root header, `FFPL\x04` leaf pages and `FFPD\x04` directory hashes. A fork can share untouched leaf pages through an `FFPI\x04` identity overlay.

`GetStateId` reads the generation's content digest. It includes paths, entry kinds, file digests, symlink targets and executable bits. Generated output marked `EntryPolicy.Derived` stays local. A timestamp-only edit keeps the same generation. Restoring an existing workspace leaves unchanged files alone and gives changed files a fresh, monotonically increasing write time.

- **Digest rule**: `TreeEntry.Sha256` is flat SHA-256 for files below 1 MiB. Files of 1 MiB or more use a length-bound SHA-256 Merkle root over fixed 1 MiB leaf blocks. `SnapshotStore.ContentDigest(data)` and `ContentDigest(fileStream)` compute the same value for a complete payload.
- **External flat SHA-256**: receipts describing external bytes keep whole-file SHA-256: `UnifiedPatchFileChange.OldSha256` / `NewSha256`, `MergeSessionResolution.Sha256` for explicit-content resolutions, `BackupFile.Sha256` from `PlanBackup()`, and `ChunkReceipt.Sha256` used by `LocalBackup`.
- `TryUpdateRef` atomically checks the expected generation before moving a reference. A null expectation requires an absent name. A null target deletes the reference. A competing update returns `false`.

```csharp
var store = SnapshotStore.Open(@"R:\history-v4");
var first = store.Initialize("main", @"R:\baseline");
var state = store.GetStateId(first);
var created = store.TryUpdateRef(new RefName("scope/test"), null, first);
```

---

## Execution slots

Mark compiler output paths as `EntryPolicy.Derived`. With the `dotnet-msbuild` toolchain key, even `DerivedPolicy.Trust` clears affected project outputs after deletions, renames and project definition changes. Shared `.props` or `.targets` edits clear derived outputs across the slot. Ordinary edits to existing source files keep incremental output. After a command changes tracked inputs, default and MSBuild leases discard outputs of uncertain origin on the next handoff.

Each live lease has a 64-port range from `PortStart` to `PortEnd`. Pools sharing the OS named-object namespace coordinate those assignments across projects and processes. Applications must still handle bind errors from unrelated programs. Call `BorrowAsync` with `requireClean: true` when verification requires a fresh directory.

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
dotnet run --project src/Starry.Daemon -c Release -- --store R:\history-v4 --pipe starry-main --branch main
```

The daemon prints `READY` after opening an initialized Store v4 on a local fixed drive. Specify `--store` and `--pipe`. The default branch is `main`. The `--capacity` option limits active leases to 1–16 and defaults to 16. Pending cleanup defaults to 16 items (`--max-pending`) and 8589934592 bytes (`--max-bytes`). A lock in `locks/daemon.lock` permits one daemon per store.

```csharp
using Starry.Client;

using var client = new DaemonClient("starry-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v4", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // destroy this workspace and close the lease
Console.WriteLine(client.Status());
client.Shutdown();            // graceful stop; refuses while leases are active
```

The local pipe rejects remote clients. The current logon SID controls access, and both peers verify the process token. The daemon pins its Store and `<store>.daemon` directories, rejects reparse points and creates leased workspaces in `<store>.daemon/work/<guid>`.

If the initial connection fails, a client that supplied `fallbackStore` can run in-process. After sending a request, it stays on the same transport and never retries a mutation automatically. Call `client.Shutdown()` after releasing all leases or press `Ctrl+C` in the daemon console.

- **Publication**: `Checkpoint(id)` is private. Check `Capabilities().SupportsCheckpointAndPublish`, stop writers and call `CheckpointAndPublish(id, expectedHead, requestId)` for a compare-and-swap on the bound branch. Conflicts keep the candidate private. For a lost reply use `QueryPublication` with the original client, lease, expected head and ID before releasing the lease. Reconcile an unknown outcome instead of blindly resubmitting.
- The daemon schedules work serially by default. Use `--scheduler parallel --cold-slots 1` for parallel dispatch. `Return` destroys the leased directory immediately. `Destroy` requests deferred removal and keeps the lease active if admission fails. Applications that need reusable execution directories can use `Starry.Store.SlotPool` directly.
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

- **Starry 0.3.0** breaks source and disk identity compatibility with FuFuReFS 0.2.0. Keep old data intact and initialize a new store from an exported tree. Store v4 retains fixed-size Merkle leaves.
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

[MIT License](LICENSE)