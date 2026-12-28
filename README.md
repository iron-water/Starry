# FuFuReFS

**Instant, isolated project workspaces, Store v3 binary snapshots, and NativeAOT-ready copy-on-write cloning for `.NET 11` — without virtual drives, external dependencies, or a required background service.**

Need to spin up ten isolated copies of a large repository so AI coding agents, parallel test runners, or build pipelines can edit and execute code at the same time — without waiting minutes to duplicate gigabytes or filling up your SSD? **FuFuReFS** uses native copy-on-write cloning on Windows ReFS, macOS APFS, and Linux (`btrfs` / XFS), and adds **FuFuReFS.Store** (v3) when you want Git-like local branches, snapshots, merging, and in-memory editing without ever calling `git`.

**English** · [简体中文](README.zh-CN.md) · [English Wiki](https://github.com/iron-water/FuFuReFS/wiki/English) · [中文 Wiki](https://github.com/iron-water/FuFuReFS/wiki) · [License](LICENSE)

---

## Why Use FuFuReFS?

- **Real folders when tools expect real folders**: Unlike FUSE or virtual-filesystem placeholders, a checked-out workspace is an ordinary folder on disk. Compilers, shells, linters, and test runners work normally with zero custom driver setup.
- **No wasted disk writes on supported volumes**: Unchanged files share physical storage blocks until either side edits them. On NTFS, `ext4`, or across drives, it automatically falls back to safe byte-for-byte copying so the same code works everywhere.
- **Skip disk folders altogether for code edits**: With `LogicalWorkspace`, you can read, search, edit, patch, diff, and merge files straight inside the authenticated Store v3 paged manifest — and only materialize a real working folder when you actually need to launch an external tool.
- **Pure `.NET 11`, zero dependencies, NativeAOT-ready**: All four production assemblies (`FuFuReFS`, `FuFuReFS.Store`, `FuFuReFS.Client`, `FuFuReFS.Daemon`) set `<IsAotCompatible>true</IsAotCompatible>` and use `System.Text.Json` source generation (`PublishAot=true` builds with 0 warnings). Nothing shells out to `git.exe` or installs system services; the optional local daemon is a plain executable you start and stop yourself.

---

## Two Clean Layers (and an Optional Service)

```text
Your App / Build Runner / AI Agent (CLR or NativeAOT)
   ├── FuFuReFS         -> Fast tree cloning, incremental folder sync, IOCP cold batch reads, offline ACL/ADS audit, parallel delete, ContentStore
   ├── FuFuReFS.Store   -> Store v3 binary paged manifests + FFPI fork overlay, branches, checkpoints, 3-way merges, blame, GC, backups & batch visits
   └── FuFuReFS.Client / FuFuReFS.Daemon (optional) -> Keep-alive Windows named-pipe service for sub-2 ms reads, hot reuse & restart-safe pools
```

| Package | Pick this when you want to... | Platforms |
| --- | --- | --- |
| **`FuFuReFS`** | Clone directories with zero-copy block sharing, sync mirror folders incrementally, scan freshly cloned trees with async IOCP batch reads (`ReadFilesBatch`), run offline Windows ACL/ADS audits (`AuditSecurity`), or delete huge trees fast. | Windows (ReFS CoW + NTFS fallback), Linux (`btrfs` / XFS reflink / `ext4`), macOS (APFS); `IsAotCompatible` |
| **`FuFuReFS.Store`** | Keep immutable Store v3 snapshot history, create multiple writable branches or zero-folder logical sessions, merge parallel edits, recycle workspaces rapidly, visit snapshots in verified cold batches (`VisitFilesBatch`), or run local chunked backups. | Cross-platform (`.NET 11`), builds on `FuFuReFS`; `IsAotCompatible` |
| **`FuFuReFS.Client` + `FuFuReFS.Daemon`** (optional) | Keep a store hot across short-lived processes over a keep-alive local Windows named pipe: sub-2 ms verified reads (`Stat`/`List`/`ReadFile`), warm workspace leases (~112 ms CLR / ~105 ms AOT 10k cycles), background reclaim draining, transparent `fallbackStore`, and DPAPI + HMAC-SHA256 restart-safe pools. | Windows only (`IsAotCompatible`, NativeAOT-ready); the libraries above work without it |

---

## Quick Start

Add a project reference (requires the [.NET 11 SDK](https://dotnet.microsoft.com/) and `net11.0+`):

```sh
git clone https://github.com/iron-water/FuFuReFS.git

# Core cloning, sync, cold batch reads & offline audit only:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj

# Full Store v3 snapshots, branching, logical editing and merges:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Store/FuFuReFS.Store.csproj

# Optional Windows keep-alive daemon client (CLR or PublishAot=true):
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Client/FuFuReFS.Client.csproj
```

### 1. Clone, sync, and clean up a folder

```csharp
using FuFuReFS;

// Create an independent writable copy (shares storage blocks on ReFS / APFS / btrfs / XFS).
var cloned = ReFS.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Files: {cloned.Files}, Cloned bytes: {cloned.ClonedBytes}");

// Keep an existing copy up to date without recopying unchanged files.
var synced = ReFS.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Updated: {synced.Files}, Deleted: {synced.DeletedFiles}");

// Fast parallel cleanup that safely skips symlinks and junctions.
ReFS.DeleteDirectory(@"R:\work-01");
```

### 2. Branch, edit in a real folder, checkpoint, and merge

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history");
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");

// Fork a normal writable folder from main, edit inside it, and save a checkpoint.
using var work = store.Fork("main", @"R:\agent-work");
var startHead = work.Base;
File.WriteAllText(Path.Combine(work.Root, "notes.txt"), "done\n");

var checkpoint = work.Checkpoint();
var published = store.Publish(work, "main", startHead, MergeRules.AutoText);
Console.WriteLine(published.Published
    ? $"Merged into main at {published.Head}"
    : $"Needs conflict review against {published.Head}");
```

### 3. Edit a branch without creating a folder on disk

```csharp
using FuFuReFS.Store;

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

// Only materialize real files on disk if an external command needs to run:
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## Store v3: Unified Binary Manifest, `FFPI\x03` Fork Sharing & Digest Rules

`FuFuReFS.Store` uses the clean v3 format (`FuFuReFS.Store/3/{Windows|Unix}`). Each generation is a single authenticated binary `manifest.bin` (`FFPG\x03` header, `FFPL\x03` leaf pages, optional `FFPI\x03` fork identity overlay, and `FFPD\x03` directory hashes): the page index is the main manifest itself, with no JSON+Brotli generation manifest or sidecar index file. Pages are digest-checked as they are read, and the storage ancestor chain is re-verified on load.

- **Incremental fork leaf sharing (`FFPI\x03`)**: On a forked workspace's first `Checkpoint()`, Store v3 shares every unchanged ancestor `FFPL\x03` leaf page and writes only dirty leaves plus a compact authenticated `FFPI\x03` identity overlay (`9 + 16 × Count` bytes) before `FFPD\x03` (folded back into full leaves on `CurrentOnly` compaction). Paired with bounded `leafOrderCache` and source-generated directory hashing, this cut 10k-file warm checkpoints from **64.91 ms → 22.85 ms** (-64.8%) and cold direct checkpoints from **272.12 ms → 156.48 ms** (-42.5%).
- **Digest rule**: `TreeEntry.Sha256` is ordinary flat SHA-256 for files smaller than 1 MiB. Files of 1 MiB or more use a length-bound SHA-256 Merkle root over fixed 1 MiB leaf blocks. `SnapshotStore.ContentDigest(data)` (or `ContentDigest(fileStream)`) computes the same value for a complete payload.
- **External flat SHA-256**: receipts that describe external bytes keep whole-file SHA-256: `UnifiedPatchFileChange.OldSha256` / `NewSha256`, `MergeSessionResolution.Sha256`, `BackupFile.Sha256` from `PlanBackup()`, and `ChunkReceipt.Sha256` used by `LocalBackup`. For files under 1 MiB the manifest digest already equals flat SHA-256.
- **v2 is rejected, not migrated in place**: `SnapshotStore.Open` throws `InvalidDataException` for a v1/v2 or unknown format marker and leaves the old directory untouched. To migrate, create a new empty v3 store directory, import a clean working tree with `Initialize` (same-volume ReFS block cloning still shares unchanged files), verify, then switch over and retire the old directory.

```csharp
var store = SnapshotStore.Open(@"R:\history-v3"); // empty directory: creates the v3 store
store.Initialize("main", @"R:\baseline");         // fresh import; the old v2 store is never modified
```

---

## Explicit Async Cold Batch Reads (`ReadFilesBatch` & `VisitFilesBatch`)

Single-file hot paths remain synchronous so warm point reads pay zero async scheduling overhead. When scanning thousands of freshly cloned or cold-identity files on Windows, opt into the explicit overlapped IOCP pipeline:

```csharp
using FuFuReFS;
using FuFuReFS.Store;

// 1) Low-level cold batch read on disk (Windows IOCP QD=64, 4 KiB-aligned native buffers;
//    rejects directories and links; callback order may vary while index matches paths[index]).
ReFS.ReadFilesBatch(paths, (index, bytes) =>
{
    Process(paths[index], bytes);
}, new BatchReadOptions { QueueDepth = 64, NoBuffering = false, MaxBufferBytes = 1 << 20 });

// 2) Authenticated cold batch visit over an immutable Store v3 snapshot
//    (holds the GC shared lock and verifies length + flat/Merkle ContentDigest by default).
store.VisitFilesBatch(store.Head("main"), (entry, bytes) =>
{
    Process(entry.RelativePath, bytes);
}, include: e => e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
```

On a freshly block-cloned **100,000 × 8 KiB** (781.25 MiB) tree on Windows 11 ReFS 3.14, `ReFS.ReadFilesBatch(QD=64)` completed full SHA-256 verification in **13.74 s** vs **47.93 s** for `QD=1` (**3.49× faster**; `NoBuffering = true` measured **13.24 s**), and `SnapshotStore.VisitFilesBatch` authenticated 10,000 × 8 KiB in **1.09 s**. Non-Windows platforms and `QueueDepth = 1` fall back cleanly to sequential reads with identical link/directory rejection semantics.

---

## Optional Local Service (Windows) & NativeAOT

The libraries never need a service. When short-lived processes or agents share one store, the optional `FuFuReFS.Daemon` keeps the store hot behind a keep-alive local named pipe: sub-2 ms verified reads (`ReadFile`, `ReadFiles`, `Stat`, `List`), warm workspace leases, background reclaim draining, and signed restart-safe reuse. Reference `src/FuFuReFS.Client/FuFuReFS.Client.csproj` for `DaemonClient` (compatible with both CLR and `PublishAot=true`).

Start it from the repository root (the solution builds all four production projects plus tests):

```powershell
dotnet run --project src/FuFuReFS.Daemon -c Release -- --store R:\history-v3 --pipe fufurefs-main --branch main
```

The daemon prints `READY` once the store is open and all 16 pipe instances are listening. `--store` and `--pipe` are required; `--branch` defaults to `main`, `--capacity` to `1` (1–16 idle pool entries), `--max-pending` to `16` and `--max-bytes` to `8589934592`. It runs only on Windows, requires a local fixed-drive v3 store, and allows one daemon process per store (`locks/daemon.lock`).

```csharp
using FuFuReFS.Client;

using var client = new DaemonClient("fufurefs-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v3", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // return the workspace to the warm pool
Console.WriteLine(client.Status());
client.Shutdown();            // graceful stop; refuses while leases are active
```

- **Keep-alive 16-instance pipe & permissions**: Before printing `READY`, `LocalPipe.CreateAll` pre-allocates and holds all **16/16** pipe instances (`FILE_FLAG_FIRST_PIPE_INSTANCE` on instance 0, `PIPE_REJECT_REMOTE_CLIENTS` on every instance) so NPFS rejects external `CreateNamedPipeW` hijacking with `ERROR_PIPE_BUSY`/`ACCESS_DENIED` while concurrently accepting persistent keep-alive connections serialized on the store session (`sessionGate`). The DACL grants access only to the current logon SID, and pure native P/Invoke verification checks both peers' process tokens (`User`, `LogonSid`, integrity level, session, elevation type, filtered state; AppContainer and restricted tokens are refused; effective client token is re-verified on every request). Managed directories stay pinned without `FileShare.Delete` (with `directories.Verify()` re-run on every mutating verb and lifecycle boundary) under `<store>.daemon/work/<guid>` and `<store>.daemon/pools/`.
- **Performance & NativeAOT**: On a 10k × 1 KiB ReFS fixture, keep-alive RPCs keep median `FR1` / `Stat` / `List` under **2 ms** (`1.35 / 1.71 / 1.41 ms` CLR; `1.42 / 0.86 / 1.14 ms` NativeAOT) and bring the 3-step `open + checkpoint + close` cycle to **~112 ms** CLR (`112.16 ms`) and **~105 ms** NativeAOT (`105.36 ms`). Publishing a NativeAOT consumer (`PublishAot=true`, 0 warnings) cuts `conn` from `34.67 ms` to **2.09 ms** (16.6×) and end-to-end short-lived process wall time from `405.32 ms` to **148.00 ms** (2.74×).
- **Fallback**: if the first connection fails and `fallbackStore` was supplied, `DaemonClient` isolates local fallback in a `[MethodImpl(MethodImplOptions.NoInlining)]` helper (so remote-only calls never JIT `FuFuReFS.Store`) and runs the same operations in-process against the store; once a request is sent it never switches transports or retries a mutation. `StoreOptions.UseJournalNames` is on by default, caching an unprivileged fallback on access denied.
- **Restart signing**: a graceful stop (`client.Shutdown()` with no active leases, or `Ctrl+C`) drains admitted reclaims and seals idle pool entries into a restart record signed with HMAC-SHA256 using a fresh one-use 32-byte key stored in a DPAPI-protected per-user profile (`%LOCALAPPDATA%\FuFuReFS\Daemon\pools`). The ticket is consumed before touching any pool directory; a crash, forced kill, or any mismatch in signature, directory identities, branch head, policy, root hash, or USN window safely reclaims unproven entries and falls back to cold forks.

---

## Explicit Offline Security Audit (Windows)

`ReFS.AuditSecurity(path, options, cancellationToken)` is an explicit, read-only, offline audit of Windows owner/group/DACL and named data streams (ADS). Clone, sync, fork, checkpoint and every other hot path never call it, and it does not change copy behavior: it opens metadata with read-only `OBJ_DONT_REPARSE` handles, reads no file data, and never follows reparse points.

```csharp
using FuFuReFS;

var report = ReFS.AuditSecurity(@"R:\work-01");
Console.WriteLine($"complete={report.Complete} clean={report.Clean} " +
    $"files={report.Files} dirs={report.Directories} links={report.Links} " +
    $"named streams={report.NamedStreams}");
foreach (var entry in report.Entries)
    Console.WriteLine($"{entry.RelativePath}: ACL {entry.AclStatus}, streams {entry.StreamsStatus}");
```

Each `SecurityAuditEntry` records `Owner`, `Group`, `DaclPresent`, `DaclProtected`, `DaclAceCount`, `DaclSha256`, `NamedStreams`, and explicit `AclFailure` / `StreamsFailure` / `EnumerationFailure` details. `SecurityAuditReport.Complete` is true only when every entry was inspected without error, denial, link skip or truncation; `Clean` additionally requires owner/group and a present non-empty DACL, and no named streams. Missing paths, access denials, oversized descriptors or stream buffers, and truncation are recorded on entries or the report rather than swallowed; cancellation throws `OperationCanceledException`, so an incomplete report can never look clean. `SecurityAuditOptions` bounds the scan: `MaxEntries` (default 1,000,000), `MaxDepth` (128), `MaxSecurityDescriptorBytes` (64 KiB) and `MaxStreamBufferBytes` (64 KiB). On non-Windows platforms the call throws `PlatformNotSupportedException`.

---

## Core Features at a Glance

- **Copy-on-Write & Smart Fallbacks**: Automatically picks cluster cloning on ReFS, `FICLONE` on Linux, `clonefile` on macOS, and multi-threaded byte copying elsewhere, with safe handling for ReFS clone reference limits.
- **Symlink & Hard-Link Safety**: Preserves links without traversing into external targets, optionally recreates internal hard-link groups cleanly via `CloneDirectoryFidelity`, and never links a workspace back to its source.
- **Logical Workspaces & Interactive Merges**: Edit text, rename/move directories, splice large files, resolve conflicts line-by-line or per path (`MergeSession`), and export/apply standard unified diffs (`UnifiedPatch`).
- **Fast History, Blame & Diffs**: Inspect commit metadata, trace file origins across renames (`FollowRenames`), diff versions quickly, and restore individual files safely.
- **Built for Scale & Reuse**: Reuse trusted physical directories via `EnableWorkspaceReuse` / `Refork` for sequential tasks, query huge trees directly through the v3 binary paged manifest + `FFPI\x03` leaf sharing, scan cold clones with IOCP `ReadFilesBatch` / `VisitFilesBatch`, use `CompactWorkspace` for packed/chunked drafts on non-CoW drives, recycle folders asynchronously with `DestroyDeferred`, and export deduplicated backups with `LocalBackup`.
- **Full-Repo NativeAOT & Optional Daemon**: `<IsAotCompatible>true</IsAotCompatible>` across every production assembly (0 warnings under `PublishAot=true`), plus optional Windows keep-alive named-pipe `FuFuReFS.Daemon` + `DaemonClient`.
- **Explicit Offline Security Audit**: `ReFS.AuditSecurity` reports Windows owner/group/DACL and named data streams on demand, read-only, never on hot paths, and fails closed on any incomplete result.

---

## Honest Boundaries

FuFuReFS intentionally stays focused on reliable local workspace storage:

- **Not a virtual filesystem**: Does not mount drives, use Windows ProjFS placeholders, or manage VHDX images. The local daemon is optional, Windows-only, serves a store over a named pipe rather than mounting it, and is never required by the libraries.
- **Synchronous single-file hot paths**: `ReFS.ReadFilesBatch` and `SnapshotStore.VisitFilesBatch` target cold multi-file scans; warm single-file reads stay synchronous by design.
- **No ACL or ADS replication**: Copies file data, modification timestamps, sparseness, and Unix permissions, not Windows ACLs or alternate data streams. `ReFS.AuditSecurity` can inspect them explicitly offline on Windows, but never as part of clone, sync, fork or checkpoint.
- **Private local storage**: Assumes store and workspace folders live on trusted local storage cleanly separated from each other and from `.git`. Store v3 refuses older or unknown format markers without modifying them; migrate by creating a new store and importing.

---

## Learn More (GitHub Wiki)

Detailed guides, option tables, platform limits, and architecture notes live in the **bilingual GitHub Wiki**:

- **[English Documentation Hub](https://github.com/iron-water/FuFuReFS/wiki/English)**
  - [Core Cloning & Sync](https://github.com/iron-water/FuFuReFS/wiki/EN-Core-Clone-and-Sync) · [Generational Store & Workspaces](https://github.com/iron-water/FuFuReFS/wiki/EN-Store-and-Generations) · [Logical Workspaces, Page Index & Compact Overlay](https://github.com/iron-water/FuFuReFS/wiki/EN-Logical-Workspaces-and-Compact)
  - [Merging, History & Backups](https://github.com/iron-water/FuFuReFS/wiki/EN-Merge-History-and-Backup) · [Workspace Reuse, Batches & Tuning](https://github.com/iron-water/FuFuReFS/wiki/EN-Reuse-Batches-and-Tuning) · [Daemon & NativeAOT](https://github.com/iron-water/FuFuReFS/wiki/EN-Daemon-and-NativeAOT)
  - [Platform Limits & Benchmarks](https://github.com/iron-water/FuFuReFS/wiki/EN-Platform-Limits-and-Benchmarks) · [Build & Test](https://github.com/iron-water/FuFuReFS/wiki/EN-Build-and-Test)
- **[中文文档总入口](https://github.com/iron-water/FuFuReFS/wiki)**（完整中文百科指南）

---

## Build & Verify

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release
```

The solution builds all four NativeAOT-compatible production assemblies (`FuFuReFS`, `FuFuReFS.Store`, `FuFuReFS.Client`, `FuFuReFS.Daemon`) and both test suites with zero warnings.

Pass `-- --refs R:\` on Windows (where `R:\` is an existing directory on a real ReFS volume) to run native block-cloning and USN journal integration checks, or add `--quota` to verify ReFS reference-limit recovery.

## License

Licensed under [APACHE2.0NC-1.0](LICENSE) — Apache 2.0 terms with an Anthropic exclusion (https://github.com/tacticodotai/apache2.0nc).
