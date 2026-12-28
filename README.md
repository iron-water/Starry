# FuFuReFS

**Instant, isolated project workspaces and copy-on-write folder cloning for `.NET 11` — without virtual drives, external dependencies, or a required background service.**

Need to spin up ten isolated copies of a large repository so AI coding agents, parallel test runners, or build pipelines can edit and execute code at the same time — without waiting minutes to duplicate gigabytes or filling up your SSD? **FuFuReFS** uses native copy-on-write cloning on Windows ReFS, macOS APFS, and Linux (`btrfs` / XFS), and adds **FuFuReFS.Store** when you want Git-like local branches, snapshots, merging, and in-memory editing without ever calling `git`.

**English** · [简体中文](README.zh-CN.md) · [English Wiki](https://github.com/iron-water/FuFuReFS/wiki/English) · [中文 Wiki](https://github.com/iron-water/FuFuReFS/wiki) · [License](LICENSE)

---

## Why Use FuFuReFS?

- **Real folders when tools expect real folders**: Unlike FUSE or virtual-filesystem placeholders, a checked-out workspace is an ordinary folder on disk. Compilers, shells, linters, and test runners work normally with zero custom driver setup.
- **No wasted disk writes on supported volumes**: Unchanged files share physical storage blocks until either side edits them. On NTFS, `ext4`, or across drives, it automatically falls back to safe byte-for-byte copying so the same code works everywhere.
- **Skip disk folders altogether for code edits**: With `LogicalWorkspace`, you can read, search, edit, patch, diff, and merge files straight inside the snapshot store — and only materialize a real working folder when you actually need to launch an external tool.
- **Pure `.NET 11`, zero dependencies**: Just reference `FuFuReFS` (core cloning & sync) or `FuFuReFS.Store` (snapshots, branches, merges & backups). Nothing shells out to `git.exe` or installs system services; the optional local daemon is a plain executable you start and stop yourself.

---

## Two Clean Layers (and an Optional Service)

```text
Your App / Build Runner / AI Agent
   ├── FuFuReFS         -> Fast tree cloning, incremental folder sync, parallel cleanup, whole-file store
   ├── FuFuReFS.Store   -> Branches, checkpoints, three-way merges, conflict sessions, blame, GC & backups
   └── FuFuReFS.Client / FuFuReFS.Daemon (optional) -> Local Windows named-pipe service for hot reuse and restart-safe pools
```

| Package | Pick this when you want to... | Platforms |
| --- | --- | --- |
| **`FuFuReFS`** | Clone directories with zero-copy block sharing, sync mirror folders incrementally, compare folder manifests, or delete huge trees fast. | Windows (ReFS CoW + NTFS fallback), Linux (`btrfs` / XFS reflink / `ext4`), macOS (APFS) |
| **`FuFuReFS.Store`** | Keep immutable snapshot history, create multiple writable branches or zero-folder logical sessions, merge parallel edits, recycle workspaces rapidly, or run local chunked backups. | Cross-platform (`.NET 11`), builds on `FuFuReFS` |
| **`FuFuReFS.Client` + `FuFuReFS.Daemon`** (optional) | Keep a store hot across short-lived processes with a local Windows named-pipe service: verified reads, warm workspace leases, background reclaim draining and restart-safe reuse. | Windows only; the libraries above work without it |

---

## Quick Start

Add a project reference (requires the [.NET 11 SDK](https://dotnet.microsoft.com/) and `net11.0+`):

```sh
git clone https://github.com/iron-water/FuFuReFS.git

# Core cloning and sync only:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj

# Full snapshots, branching, logical editing and merges:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Store/FuFuReFS.Store.csproj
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

## Store v3: One Binary Manifest, Clear Digest Rules

`FuFuReFS.Store` uses the clean v3 format (`FuFuReFS.Store/3/{Windows|Unix}`). Each generation is a single authenticated binary `manifest.bin` (`FFPG` header, `FFPL` leaf pages and `FFPD` directory hashes): the page index is the main manifest, with no JSON+Brotli generation manifest or sidecar index file. Pages are digest-checked as they are read, and the storage ancestor chain is re-verified on load.

- **Digest rule**: `TreeEntry.Sha256` is ordinary flat SHA-256 for files smaller than 1 MiB. Files of 1 MiB or more use a length-bound SHA-256 Merkle root over fixed 1 MiB leaf blocks. `SnapshotStore.ContentDigest(data)` computes the same value for a complete payload.
- **External flat SHA-256**: receipts that describe external bytes keep whole-file SHA-256: `UnifiedPatchFileChange.OldSha256` / `NewSha256` from patch preview/apply results, `MergeSessionResolution.Sha256` for explicit-content merge resolutions, `BackupFile.Sha256` from `PlanBackup()`, and `ChunkReceipt.Sha256` used by `LocalBackup`. For files under 1 MiB the manifest digest already equals flat SHA-256.
- **v2 is rejected, not migrated in place**: `SnapshotStore.Open` throws `InvalidDataException` for a v1/v2 or unknown format marker and leaves the old directory untouched. To migrate, create a new empty v3 store directory, import a clean working tree with `Initialize` (same-volume ReFS block cloning still shares unchanged files), verify, then switch over and retire the old directory.

```csharp
var store = SnapshotStore.Open(@"R:\history-v3"); // empty directory: creates the v3 store
store.Initialize("main", @"R:\baseline");         // fresh import; the old v2 store is never modified
```

---

## Core Features at a Glance

- **Copy-on-Write & Smart Fallbacks**: Automatically picks cluster cloning on ReFS, `FICLONE` on Linux, `clonefile` on macOS, and multi-threaded byte copying elsewhere, with safe handling for ReFS clone reference limits.
- **Symlink & Hard-Link Safety**: Preserves links without traversing into external targets, optionally recreates internal hard-link groups cleanly via `CloneDirectoryFidelity`, and never links a workspace back to its source.
- **Logical Workspaces & Interactive Merges**: Edit text, rename/move directories, splice large files, resolve conflicts line-by-line or per path (`MergeSession`), and export/apply standard unified diffs (`UnifiedPatch`).
- **Fast History, Blame & Diffs**: Inspect commit metadata, trace file origins across renames (`FollowRenames`), diff versions quickly, and restore individual files safely.
- **Built for Scale & Reuse**: Reuse trusted physical directories via `EnableWorkspaceReuse` / `Refork` for sequential tasks, query huge trees directly through the v3 binary paged manifest, use `CompactWorkspace` to store packed/chunked drafts on non-CoW drives, recycle folders asynchronously with `DestroyDeferred`, and export deduplicated backups with `LocalBackup`.
- **Clean Store v3 Format & Digests**: Each generation is one authenticated binary manifest; files under 1 MiB keep flat SHA-256 while files of 1 MiB or more use a length-bound SHA-256 Merkle root, with flat SHA-256 receipts at the external boundaries (patches, merge resolutions, backups and chunk receipts).
- **Optional Local Service**: `FuFuReFS.Daemon` + `DaemonClient` keep a store hot across short-lived Windows processes with a permission-scoped named pipe, verified peer identity, in-process fallback and signed restart-safe reuse.
- **Explicit Offline Security Audit**: `ReFS.AuditSecurity` reports Windows owner/group/DACL and named data streams on demand, read-only, never on hot paths, and fails closed on any incomplete result.

---

## Optional Local Service (Windows)

The libraries never need a service. When short-lived processes or agents share one store, the optional `FuFuReFS.Daemon` keeps the store hot behind a local named pipe: verified file reads, `Stat`/`List`, warm workspace leases, background reclaim draining and signed restart-safe reuse. Reference `src/FuFuReFS.Client/FuFuReFS.Client.csproj` for `DaemonClient`.

Start it from the repository root (the solution builds both projects):

```powershell
dotnet run --project src/FuFuReFS.Daemon -c Release -- --store R:\history-v3 --pipe fufurefs-main --branch main
```

The daemon prints `READY` once the store is open and the pipe is listening. `--store` and `--pipe` are required; `--branch` defaults to `main`, `--capacity` to `1` (1–16 idle pool entries), `--max-pending` to `16` and `--max-bytes` to `8589934592`. It runs only on Windows, requires a local fixed-drive v3 store, and allows one instance per store.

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

- **Permissions**: the pipe is local-only (`PIPE_REJECT_REMOTE_CLIENTS`, one instance) and its DACL grants access only to the current logon SID. Both sides verify the peer process token (user, logon SID, integrity level, session, elevation type and filtered-token state; AppContainer and restricted tokens are refused). The daemon pins its store and private `<store>.daemon` directories, rejects reparse-point paths and foreign-format stores, and refuses to touch directories that do not match its recorded identities. Managed workspaces live only under `<store>.daemon/work/<guid>` and pools under `<store>.daemon/pools/`.
- **Fallback**: if the first connection fails and `fallbackStore` was supplied, `DaemonClient` runs the same operations in-process against the store; once a request is sent it never switches transports or retries a mutation. If the restart proof cannot be used (corrupt or stale state, invalid signature, changed identities or a USN journal gap), the daemon discards the unproven pool and serves cold forks instead. `StoreOptions.UseJournalNames` is on by default: it tries the named volume USN read with the current token and caches a fallback to the unprivileged reader on access denied.
- **Signing**: a graceful stop seals idle pool entries into a restart record signed with HMAC-SHA256 using a fresh one-use 32-byte key. The key and the state file identity live only in a DPAPI-protected per-user profile record (`%LOCALAPPDATA%\FuFuReFS\Daemon\pools`), and the ticket is consumed before any pool directory is touched. A forced kill or crash does not seal; the next start reclaims unproven entries and rejects a sealed record whose signature, directory identities, branch head, policy, root hash or journal window does not match, then falls back to cold forks.
- **Stopping**: call `client.Shutdown()` when no leases are active, or press `Ctrl+C` in the daemon console. Both paths stop serving, drain admitted reclaims and, when no leases remain, seal idle pool entries for the next start. `client.Shutdown()` refuses to run while leases are active; return, destroy or release them first.

---

## Explicit Offline Security Audit (Windows)

`ReFS.AuditSecurity(path, options, cancellationToken)` is an explicit, read-only, offline audit of Windows owner/group/DACL and named data streams (ADS). Clone, sync, fork, checkpoint and every other hot path never call it, and it does not change copy behavior: it opens metadata with read-only handles, reads no file data, and never follows reparse points.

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

## Honest Boundaries

FuFuReFS intentionally stays focused on reliable local workspace storage:

- **Not a virtual filesystem**: Does not mount drives, use Windows ProjFS placeholders, or manage VHDX images. The local daemon is optional, Windows-only, serves a store over a named pipe rather than mounting it, and is never required by the libraries.
- **No ACL or ADS replication**: Copies file data, modification timestamps, sparseness, and Unix permissions, not Windows ACLs or alternate data streams. `ReFS.AuditSecurity` can inspect them explicitly offline on Windows, but never as part of clone, sync, fork or checkpoint.
- **Private local storage**: Assumes store and workspace folders live on trusted local storage cleanly separated from each other and from `.git`. Store v3 refuses older or unknown format markers without modifying them; migrate by creating a new store and importing.

---

## Learn More (GitHub Wiki)

Detailed guides, option tables, platform limits, and architecture notes live in the **bilingual GitHub Wiki**:

- **[English Documentation Hub](https://github.com/iron-water/FuFuReFS/wiki/English)**
  - [Core Cloning & Sync](https://github.com/iron-water/FuFuReFS/wiki/EN-Core-Clone-and-Sync) · [Generational Store & Workspaces](https://github.com/iron-water/FuFuReFS/wiki/EN-Store-and-Generations) · [Logical Workspaces, Page Index & Compact Overlay](https://github.com/iron-water/FuFuReFS/wiki/EN-Logical-Workspaces-and-Compact)
  - [Merging, History & Backups](https://github.com/iron-water/FuFuReFS/wiki/EN-Merge-History-and-Backup) · [Workspace Reuse, Batches & Tuning](https://github.com/iron-water/FuFuReFS/wiki/EN-Reuse-Batches-and-Tuning) · [Platform Limits & Benchmarks](https://github.com/iron-water/FuFuReFS/wiki/EN-Platform-Limits-and-Benchmarks) · [Build & Test](https://github.com/iron-water/FuFuReFS/wiki/EN-Build-and-Test)
- **[中文文档总入口](https://github.com/iron-water/FuFuReFS/wiki)**（完整中文百科指南）

---

## Build & Verify

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release
```

The solution also builds the optional `FuFuReFS.Client` and `FuFuReFS.Daemon` projects.

Pass `-- --refs R:\` on Windows (where `R:\` is an existing directory on a real ReFS volume) to run native block-cloning and USN journal integration checks, or add `--quota` to verify ReFS reference-limit recovery.

## License

Licensed under [APACHE2.0NC-1.0](LICENSE) — Apache 2.0 terms with an Anthropic exclusion (https://github.com/tacticodotai/apache2.0nc).
