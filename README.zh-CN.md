# Starry

**面向 `.NET 11` 的真实版本化项目工作区 —— 跨平台写时复制目录克隆与 Store v3 快照，不依赖虚拟盘、FUSE/NFS/ProjFS 层或常驻服务。**

Starry 0.3.0 是 FuFuReFS 0.2.0 更名后的延续版本。它为 AI 编程助手、并行测试任务和构建流水线提供磁盘上相互隔离的普通文件夹，再通过 **Starry.Store** 提供本地分支、快照、合并与安全回收。克隆在支持写时复制的文件系统上使用原生路径，否则安全回退为物理复制；ReFS 只是 Windows 上的一个后端，不再代表整个产品。

[English](README.md) · **简体中文** · [中文 Wiki](https://github.com/iron-water/Starry/wiki) · [English Wiki](https://github.com/iron-water/Starry/wiki/English) · [开源许可](LICENSE)

---

## 为什么选择 Starry？

- **工具需要真实目录时，它就是普通文件夹**：工作区是普通可写目录，编译器、IDE、Shell 和测试工具都通过操作系统的正常文件句柄访问；Starry 不站在读写路径上。
- **写时复制优先，失败安全回退**：在 ReFS、btrfs/XFS reflink、bcachefs/OCFS2 和 APFS 上，未改动文件共享物理块；其他文件系统或跨卷复制使用多线程物理复制，业务代码无需改动。
- **不建目录也能编辑**：`LogicalWorkspace` 与 `ChangeSet` 直接在 Store 分支内读取、检索、打补丁和合并；只有外部工具确实需要时才落地成真实文件夹。
- **核心小而干净**：纯 `.NET 11`，零第三方 NuGet 依赖，不依赖服务即可运行；可选的 Windows 本地服务只是一个由你自行启停的普通可执行程序。

---

## 程序集与层级

```text
你的应用 / 构建系统 / AI 工作流
   ├── Starry         -> Trees：克隆、同步、删除、冷批读、离线审计、ContentStore
   ├── Starry.Store   -> 分支、快照、逻辑编辑、合并、历史、回收、备份
   └── Starry.Client / Starry.Daemon（可选，Windows） -> 保活命名管道服务
```

| 程序集 | 适合用来做什么 | 运行环境 |
| --- | --- | --- |
| **`Starry`** | 目录克隆与增量同步、显式冷批读、Windows ACL/ADS 只读离线审计、极速删树、`ContentStore`。 | Windows（ReFS CoW；NTFS 回退）、Linux（btrfs/XFS reflink；ext4 回退）、macOS（APFS） |
| **`Starry.Store`** | Store v3 分支、检查点、三方合并、逻辑工作区、紧凑草稿、历史/Blame、复用池、本地备份。 | 跨平台（`.NET 11`），仅依赖 `Starry` |
| **`Starry.Client` + `Starry.Daemon`**（可选） | 让多个短命 Windows 进程经本地命名管道共用一个热 Store，提供预热租约、后台回收排空与带签名的重启复用。 | 仅 Windows；上面的两个库无需它也能独立工作 |

4 个生产项目均以 `net11.0` 为目标框架，并设置 `<IsAotCompatible>true</IsAotCompatible>`。

---

## 快速上手

需要 [.NET 11 SDK](https://dotnet.microsoft.com/) 与 `net11.0+`：

```sh
git clone https://github.com/iron-water/Starry.git

# 仅核心克隆、同步、冷批读与离线审计：
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry/Starry.csproj

# Store v3 分支、快照、逻辑编辑与合并：
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry.Store/Starry.Store.csproj

# 可选的 Windows 本地服务客户端：
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry.Client/Starry.Client.csproj
```

核心静态类完整名称是 `Starry.Trees`；`using Starry;` 后调用 `Trees.CloneDirectory(...)`。

### 1. 克隆、增量同步与清理目录

```csharp
using Starry;

var cloned = Trees.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"文件数: {cloned.Files}, 块克隆字节: {cloned.ClonedBytes}");

var synced = Trees.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"更新: {synced.Files}, 清理: {synced.DeletedFiles}");

Trees.DeleteDirectory(@"R:\work-01");
```

### 2. 建立分支、在真实目录编辑、检查点与合并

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
    ? $"已合并到 main ({published.Head})"
    : $"检测到并发修改，请基于 {published.Head} 处理");
```

### 3. 不建目录，直接在逻辑工作区编辑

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
    Console.WriteLine($"{hit.Path} 第 {hit.Line} 行");

// 只有外部工具确实需要时才落地成普通可写目录。
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## Store v3：单份二进制主清单与明确的摘要规则

`Starry.Store` 使用 v3 格式（`Starry.Store/3/{Windows|Unix}`）。每一代只有一份带认证的二进制 `manifest.bin`，包含 `FFPG\x03` 根头、`FFPL\x03` 叶页、`FFPD\x03` 目录哈希和经过认证的根；分叉代可附加 `FFPI\x03` 身份覆盖表，同时共享未改动的叶页。没有 JSON+Brotli 清单，也没有旁路页索引文件；加载时会复核存储祖先链。

- **摘要规则**：小于 1 MiB 的文件，`TreeEntry.Sha256` 是平坦 SHA-256；达到 1 MiB 的文件使用按长度绑定的 SHA-256 Merkle 根，叶块固定为 1 MiB。`SnapshotStore.ContentDigest(data)` 与 `ContentDigest(fileStream)` 对完整内容计算同一个值。
- **外部平坦 SHA-256**：描述外部字节的回执仍保留整文件平坦 SHA-256：`UnifiedPatchFileChange.OldSha256` / `NewSha256`、显式内容裁决的 `MergeSessionResolution.Sha256`、`PlanBackup()` 返回的 `BackupFile.Sha256`，以及 `LocalBackup` 底层 `ChunkReceipt.Sha256`。
- **破坏性的标识变更**：FuFuReFS 0.2.0 的 Store 使用 `FuFuReFS.Store/3/...`；Starry 0.3.0 使用 `Starry.Store/3/...`（伴随格式也改为 `Starry.*`，例如 `Starry.Compact/1`、`Starry.Chunks/1`、`Starry.Extents/1`、`Starry.SmallPack/1`、`Starry.LocalBackup/1`；`ContentStore` 使用 `Starry/1/SHA256`）。不提供兼容层：`SnapshotStore.Open` 遇到 FuFuReFS、旧版或未知 Store 会抛出 `InvalidDataException`，且不修改旧目录。迁移时请新建一个空的 Starry Store 目录，用 `Initialize` 从干净工作树重新导入，校验后再切换并停用旧目录；同卷 ReFS 块克隆仍会共享未改文件。

```csharp
var store = SnapshotStore.Open(@"R:\history-v3"); // 空目录 -> Starry.Store/3/...
store.Initialize("main", @"R:\baseline");         // 全新导入；旧 FuFuReFS Store 不会被改动
```

---

## 显式冷批读

单文件热路径保持同步。需要批量扫描刚克隆或冷身份文件时，可显式使用批读 API：

```csharp
using Starry;
using Starry.Store;

string[] paths = Directory.GetFiles(@"R:\work-01");

// 底层冷批读（Windows 使用重叠 IOCP；其他平台顺序读取）。
Trees.ReadFilesBatch(paths, (index, bytes) =>
{
    Console.WriteLine($"{paths[index]}: {bytes.Length} 字节");
}, new BatchReadOptions { QueueDepth = 64, MaxBufferBytes = 1 << 20 });

// 对不可变 Store 快照做带认证的批读。
var store = SnapshotStore.Open(@"R:\history");
store.VisitFilesBatch(store.Head("main"), (entry, bytes) =>
{
    Console.WriteLine($"{entry.RelativePath}: {bytes.Length} 字节");
}, include: e => e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
```

批读会拒绝目录和链接。`VisitFilesBatch` 会固定该代，并默认校验长度与 `ContentDigest`。队列深度大于 1 时，回调顺序可能与输入顺序不同，但回调中的索引始终对应输入索引。非 Windows 平台使用语义相同的顺序读取；Windows 上 `QueueDepth = 1` 且未开启 `NoBuffering` 时也保持顺序读取。

---

## 可选本地服务（Windows）

核心库和 Store 从不依赖服务。多个短命进程共用一个 Store 时，`Starry.Daemon` 通过本地保活命名管道让 Store 保持打开，客户端为 `Starry.Client.DaemonClient`。

在仓库根目录启动（解决方案会构建 4 个生产项目）：

```powershell
dotnet run --project src/Starry.Daemon -c Release -- --store R:\history-v3 --pipe starry-main --branch main
```

服务会预占保活管道实例，并在 Store 打开后打印 `READY`。`--store` 与 `--pipe` 必填；`--branch` 默认 `main`，`--capacity` 默认 `1`（1–16 个空闲池条目），`--max-pending` 默认 `16`，`--max-bytes` 默认 `8589934592`。它仅在 Windows 运行，要求本地固定磁盘上的 v3 Store，并且每个 Store 只允许一个守护进程（`locks/daemon.lock`）。

```csharp
using Starry.Client;

using var client = new DaemonClient("starry-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v3", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // 归还到预热池
Console.WriteLine(client.Status());
client.Shutdown();            // 优雅关闭；仍有活跃租约时会拒绝
```

- **权限**：所有管道实例都启用 `PIPE_REJECT_REMOTE_CLIENTS`，第一个实例使用 `FILE_FLAG_FIRST_PIPE_INSTANCE`；DACL 只向当前登录会话（logon SID）授权。两端都会核对对端进程令牌（用户、logon SID、完整性级别、会话、提升类型与 filtered-token 状态；拒绝 AppContainer 与受限令牌）。服务会钉住 Store 及私有 `<store>.daemon` 目录，拒绝重解析点与异种格式 Store；托管工作区只位于 `<store>.daemon/work/<guid>`，复用池位于 `<store>.daemon/pools/`。
- **降级**：首次连接失败且提供了 `fallbackStore` 时，`DaemonClient` 会在进程内对同一 Store 执行同样的操作；一旦请求已发出，就不再切换传输或重试写操作。重启证明无法验证时，未经验证的池项会被回收，服务改用冷分叉。`StoreOptions.UseJournalNames` 默认开启，遇拒绝访问时缓存该卷并回退到非特权读取。
- **签名**：优雅关闭时，空闲池项会写入一条重启记录，使用一次性的 32 字节随机密钥做 HMAC-SHA256 签名。密钥与状态文件身份只保存在当前用户 DPAPI 保护的本机配置中（`%LOCALAPPDATA%\Starry\Daemon\pools`），并在触碰任何池目录前先消费票据。崩溃或强杀不会封存；不匹配或未经验证的池项会在下次启动时回收。
- **关闭**：没有活跃租约时调用 `client.Shutdown()`，或在服务控制台按 `Ctrl+C`。`client.Shutdown()` 在仍有租约时会拒绝，需要先归还、销毁或释放租约。

- **发布**：`Checkpoint(id)` 只创建私有代。确认 `Capabilities().SupportsCheckpointAndPublish` 后，停止写入并调用 `CheckpointAndPublish(id, expectedHead, requestId)`。只对绑定分支做比较交换，冲突保留私有代。回复丢失时，在释放租约前用同一客户端、租约、预期头和请求 ID 调用 `QueryPublication`；结果未知则先核对分支和工作区，不要盲目重试。
- **调度**：默认串行，不在后台补池。可独立指定 `--scheduler parallel --cold-slots 1 --pool-slots 2`，另用 `--refill true` 启用预算补池。`--capacity` 是空闲上限，不是就绪数。`Return` 在不能安全复用时可销毁工作区，`Destroy` 不会转为归还。`--diagnostics <新文件>` 只用于独立诊断轮。
- **批读**：`Trees.ReadFilesBatchAdaptive` 利用现有清单中的大小分布，限制在途句柄和字节。原 `ReadFilesBatch` 保留调用方指定的策略；外部工具的读写不会经过 Starry。

---

## 显式离线安全审计（Windows）

`Trees.AuditSecurity(path, options, cancellationToken)` 是显式、只读、离线的 Windows 所有者/组/DACL 与命名数据流（ADS）审计。克隆、同步、分叉、检查点等任何热路径都不会调用它；它只以只读 `OBJ_DONT_REPARSE` 句柄读取元数据，不读取文件数据，也从不跟随重解析点。

```csharp
using Starry;

var report = Trees.AuditSecurity(@"R:\work-01");
Console.WriteLine($"complete={report.Complete} clean={report.Clean} " +
    $"files={report.Files} dirs={report.Directories} links={report.Links} " +
    $"named streams={report.NamedStreams}");
foreach (var entry in report.Entries)
    Console.WriteLine($"{entry.RelativePath}: ACL {entry.AclStatus}, streams {entry.StreamsStatus}");
```

每个 `SecurityAuditEntry` 记录 `Owner`、`Group`、`DaclPresent`、`DaclProtected`、`DaclAceCount`、`DaclSha256`、`NamedStreams`，以及显式的 `AclFailure` / `StreamsFailure` / `EnumerationFailure`。只有每个条目都完成检查且没有错误、拒绝访问、链接跳过或截断时，`SecurityAuditReport.Complete` 才为真；`Clean` 还要求存在所有者/组、DACL 存在且非空，并且没有命名数据流。缺失路径、拒绝访问、安全描述符或流缓冲区超限以及截断都会记录在条目或报告里而不会被吞掉；取消会抛出 `OperationCanceledException`。`SecurityAuditOptions` 提供上限（`MaxEntries` 1,000,000；`MaxDepth` 128；描述符/流缓冲区 64 KiB）。非 Windows 平台会抛出 `PlatformNotSupportedException`。

---

## 平台、CI 与后端边界

| 平台 | 当前写时复制路径 | 回退 / 状态 |
| --- | --- | --- |
| Windows | ReFS 块克隆；ReFS USN 日志用于增量同步/检查点 | NTFS 或不支持的卷使用物理复制；依赖 USN 的路径回退为全量扫描。CI：`windows-latest`；另有自托管 ReFS 工作流。 |
| Linux | 支持的卷使用整文件 `FICLONE`。可通过 `StoreOptions.UseTreeSnapshots` 显式选择 btrfs 子卷快照。 | 遇到非子卷根或嵌套子卷可走逐文件路径；ext4 使用物理复制。`btrfs.yml` 使用独立回环镜像测试。 |
| macOS | APFS 逐文件 `clonefile` | 其他情况使用物理复制。代码和测试已存在，但没有 macOS CI 任务或基准；目录克隆属于计划项。 |

- **不是虚拟文件系统**：Starry 不使用 FUSE、NFS、ProjFS、WinFsp 或内核驱动，也不挂载任何目录。交付的工作区就是普通目录，外部工具直接读写。
- **卷能力**：`Trees.Probe(path).Features` 区分文件与区间克隆、快照、日志、变更提示和批读。btrfs 变更号和特权树搜索只提供候选项；发布前仍在只读候选快照上逐文件核验。
- **声明执行范围**：`logical.GetExecutionRoot(destination, ["src", "build/output"])` 只落地指定的输入、输出与必要父目录。改名要声明两端；`PublishExecution()` 不会删除未选路径。依赖未知时在启动命令前改用完整分叉。这不是进程沙箱。
- **独立导入去重**：`StoreOptions.CrossLineageStore` 可指定路径互不相交的 `ContentStore`，用额外校验和缓存维护换取不同来源的树共享整簇。ReFS 亚簇文件不受益。

CI 配置位于 `.github/workflows/test.yml`（在 `windows-latest` 与 `ubuntu-latest` 上做便携构建、测试与 `dotnet pack`）和 `.github/workflows/refs.yml`（配置仓库变量 `STARRY_REFS_ROOT` 或手动输入 `refs_root` 后，在 `self-hosted, windows, refs` 运行器上跑真实 ReFS 测试；从不由拉取请求触发）。`scripts/ci/Resolve-RefsRoot.ps1` 会在测试前校验 ReFS 根目录。

---

## 项目状态、路线图与历史数据

- **从 FuFuReFS 0.2.0 升级**：Starry 0.3.0 与旧源码及磁盘标识不兼容。保留原库，用导出的文件树初始化新库。Store v3 的固定大小 Merkle 叶格式不变。
- **历史基准数据已封存**：更名前产生的基准记录属于 FuFuReFS 0.2.0（例如 2026-12-29 的配对测试）。它们是更名的基线，不是 Starry 0.3.0 的测量结果，不能作为 Starry 的新性能对外宣称。
- [0.3.0 实测和局限](benchmarks/PerformanceMatrix/results/2026-12-30/)：16 路混合负载下，一个冷建槽的并行调度将 1 KiB 首读 P95 从 7,056 ms 降至 4.76 ms，但每波吞吐中位数由 1.67 降至 1.39 客户端/秒，默认仍串行。这是本机实测，不是服务承诺。APFS 目录克隆按计划等 macOS 真机验证。
- 10k 文件 W2 循环中，第 2–20 次直接发布的三轮中位为 CLR 25.03 ms、NativeAOT 25.16 ms。首次分别为 170.88 和 163.52 ms。30 万 × 1 KiB 的批读策略没有达到同步基线，因此由调用方显式选择。[复算和限制](benchmarks/PerformanceMatrix/results/2026-12-30/README.md)

---

## 深入了解（GitHub Wiki）

完整 API 手册、选项表、平台限制与架构说明收录在双语 GitHub Wiki：

- **[中文百科首页](https://github.com/iron-water/Starry/wiki)**
  - [核心克隆与增量同步](https://github.com/iron-water/Starry/wiki/Core-Clone-and-Sync) · [分代存储与实体工作区](https://github.com/iron-water/Starry/wiki/Store-and-Generations) · [逻辑工作区与紧凑覆盖](https://github.com/iron-water/Starry/wiki/Logical-Workspaces-and-Compact)
  - [合并、历史与备份](https://github.com/iron-water/Starry/wiki/Merge-History-and-Backup) · [复用、批处理与调优](https://github.com/iron-water/Starry/wiki/Reuse-Batches-and-Tuning) · [本地服务与 NativeAOT](https://github.com/iron-water/Starry/wiki/Daemon-and-NativeAOT)
  - [平台边界与基准](https://github.com/iron-water/Starry/wiki/Platform-Limits-and-Benchmarks) · [构建与测试](https://github.com/iron-water/Starry/wiki/Build-and-Test)
- **[English Wiki Hub](https://github.com/iron-water/Starry/wiki/English)**（完整英文同步文档）

---

## 版本管理

四个产品项目共用 `build/Version.props`。每次克隆后运行 `pwsh -NoProfile -File eng/git/install-hooks.ps1`，在当前仓库启用日常递增。稳定版提交涉及 `src/`、`tests/`、`build/` 或根构建配置时，补丁号自动加一。纯文档、基准、手动改号和预发布版本保持原值。临时设置 `STARRY_SKIP_VERSION_BUMP=1` 可以跳过一次递增。

| 用途 | 例子 | 操作与验证 |
|---|---|---|
| 日常 | `0.3.0 → 0.3.1` | 提交钩子自动递增，常规 CI，不触发发布 |
| 小版本 | `0.3.1 → 0.4.0` | `pwsh -File eng/version.ps1 -Bump minor`，Windows 发布候选 |
| 大版本 | `0.4.2 → 1.0.0` | `pwsh -File eng/version.ps1 -Bump major`，Windows 和 Linux 发布候选 |

`pwsh -File eng/version.ps1` 查看版本，升级时加 `-DryRun` 可预览。`eng/ci/detect-release.ps1` 对照已有 `vX.Y.Z` 标签判定资格。候选检查仅由显式标签或手动运行触发，未经授权不会创建标签或发布包。普通 CI 继续验证 Windows 和 Linux。

## 构建、测试与 CI

```sh
dotnet build Starry.sln -c Release -warnaserror
dotnet run --project tests/Starry.Tests --no-build -c Release
dotnet run --project tests/Starry.Store.Tests --no-build -c Release
```

在 Windows 上跑真实 ReFS 检查时，传入任意已存在的 ReFS 目录（核心套件加 `--quota` 还会测试引用上限触发与恢复）：

```powershell
dotnet run --project tests/Starry.Tests --no-build -c Release -- --refs R:\ --quota
dotnet run --project tests/Starry.Store.Tests --no-build -c Release -- --refs R:\
```

`Starry.sln` 包含 4 个生产项目与两套测试控制台工程；CI 工作流见“平台、CI 与后端边界”。

## 开源许可

基于 [APACHE2.0NC-1.0](LICENSE) 开源（`SPDX-License-Identifier: LicenseRef-APACHE2.0NC-1.0`，Apache 2.0 条款并排除 Anthropic 使用）。