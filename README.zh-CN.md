# Starry

**面向 `.NET 11` 的真实版本化项目工作区 —— 跨平台写时复制目录克隆与 Store v4 快照，不依赖虚拟盘、FUSE/NFS/ProjFS 层或常驻服务。**

Starry 0.4.0 引入 Store v4。AI 编程助手和构建任务可以在同一个库中独立编辑各自的项目状态，运行编译器和测试时再从槽位池借用真实目录。核心库优先使用原生写时复制，不支持时回退为普通复制。

**从 Store v3 升级时请保留旧库。** 先用旧版导出需要的文件，再在空目录中初始化新库。Store v4 会拒绝打开旧格式，不提供原地转换。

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
| **`Starry.Store`** | Store v4 分支、检查点、三方合并、逻辑工作区、紧凑草稿、历史/Blame、执行槽位、本地备份。 | 跨平台（`.NET 11`），仅依赖 `Starry` |
| **`Starry.Client` + `Starry.Daemon`**（可选） | 多个短期 Windows 进程通过本地命名管道共享打开的 Store，支持工作区租约和延迟回收。 | 仅 Windows；上面的两个库无需它也能独立工作 |

4 个生产项目均以 `net11.0` 为目标框架，并设置 `<IsAotCompatible>true</IsAotCompatible>`。

---

## 快速上手

安装 [.NET 11 SDK](https://dotnet.microsoft.com/)，目标框架选择 `net11.0` 或更新版本。使用快照和工作区时，安装 **`StarryLive.Store`** 即可，NuGet 会自动引入核心库 **`StarryLive`**。如果只需要克隆和同步，可单独安装 `StarryLive`。

```sh
dotnet package add StarryLive.Store --version 0.4.0 --project MyApp/MyApp.csproj
```

程序集和 C# 命名空间仍为 `Starry` 和 `Starry.Store`。如果已使用 GitHub 上最初发布的 v0.4.0 包，将旧包引用替换为对应的新包名即可。nuget.org 的同名 `Starry` 属于其他项目。

离线安装时，从 [v0.4.0 发布页](https://github.com/iron-water/Starry/releases/tag/v0.4.0) 将 `StarryLive.0.4.0.nupkg` 和 `StarryLive.Store.0.4.0.nupkg` 下载到 `./feed`，在上面的命令末尾加上 `--source ./feed`。

也可以克隆仓库，直接引用源码项目。

```sh
git clone https://github.com/iron-water/Starry.git

# 仅核心克隆、同步、冷批读与离线审计：
dotnet add MyApp/MyApp.csproj reference Starry/src/Starry/Starry.csproj

# Store v4 分支、快照、逻辑编辑与合并：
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

## Store v4 快照与内容身份

`SnapshotStore.Open` 要求 `Starry.Store/4/{Windows|Unix}`，会在恢复前拒绝旧版及未知格式，保留原目录内容。请在空目录中从干净的工作树初始化新库。每代仅有一份经过认证的二进制 `manifest.bin`，包含 `FFPG\x04` 根头、`FFPL\x04` 叶页和 `FFPD\x04` 目录哈希。分叉代可通过 `FFPI\x04` 身份覆盖表共享未改动的叶页。

`GetStateId` 读取由路径、条目类型、文件摘要、链接目标和可执行位决定的状态标识。标为 `EntryPolicy.Derived` 的产物留在本地。仅修改时间不会产生新代。切换已有工作区时，内容未变的文件保持原样，变动的文件使用当前时间并保证修改时间单调递增。

- **摘要规则**：小于 1 MiB 的文件，`TreeEntry.Sha256` 是平坦 SHA-256；达到 1 MiB 的文件使用按长度绑定的 SHA-256 Merkle 根，叶块固定为 1 MiB。`SnapshotStore.ContentDigest(data)` 与 `ContentDigest(fileStream)` 对完整内容计算同一个值。
- **外部平坦 SHA-256**：描述外部字节的回执仍保留整文件平坦 SHA-256：`UnifiedPatchFileChange.OldSha256` / `NewSha256`、显式内容裁决的 `MergeSessionResolution.Sha256`、`PlanBackup()` 返回的 `BackupFile.Sha256`，以及 `LocalBackup` 底层 `ChunkReceipt.Sha256`。
- `TryUpdateRef` 在同一把锁内检查预期代并推进引用。预期代传 `null` 表示仅允许新建，目标代传 `null` 表示删除，遇到并发更新则返回 `false`。

```csharp
var store = SnapshotStore.Open(@"R:\history-v4");
var first = store.Initialize("main", @"R:\baseline");
var state = store.GetStateId(first);
var created = store.TryUpdateRef(new RefName("scope/test"), null, first);
```

---

## 执行槽位

将编译产物标记为 `EntryPolicy.Derived`。工具链键为 `dotnet-msbuild` 时，即使选择 `DerivedPolicy.Trust`，删除或改名输入、修改工程定义也会清理受影响工程的产物。共享 `.props` 或 `.targets` 变化时清理整个槽位的派生产物。普通源码内容编辑仍然保留增量缓存。如果命令自身修改了跟踪的输入，默认策略和 MSBuild 策略会在下次交接时清除来源不明的产物。

每个活跃租约获得从 `PortStart` 到 `PortEnd` 的 64 个端口。同一操作系统命名对象空间内的各个槽位池跨项目、跨进程协调分配。外部程序仍可占用这些端口，调用方需处理绑定失败。需要在全新目录中验证时，请以 `requireClean: true` 调用 `BorrowAsync`。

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
dotnet run --project src/Starry.Daemon -c Release -- --store R:\history-v4 --pipe starry-main --branch main
```

服务打开本地固定磁盘上已初始化的 Store v4 后会打印 `READY`。启动时指定 `--store` 和 `--pipe`。默认分支为 `main`。`--capacity` 限制活跃租约数，取值 1–16，默认为 16。待回收队列默认最多 16 项（`--max-pending`），最多 8589934592 字节（`--max-bytes`）。每个 Store 通过 `locks/daemon.lock` 限制为一个守护进程。

```csharp
using Starry.Client;

using var client = new DaemonClient("starry-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v4", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // 销毁工作区并关闭租约
Console.WriteLine(client.Status());
client.Shutdown();            // 优雅关闭；仍有活跃租约时会拒绝
```

命名管道拒绝远程客户端，仅允许当前登录会话的 SID 访问。两端都会校验对端进程令牌。服务会钉住 Store 和 `<store>.daemon` 目录，拒绝重解析点，在 `<store>.daemon/work/<guid>` 下创建租用的工作区。

若首次连接失败且提供了 `fallbackStore`，客户端可在进程内执行。发出请求后，客户端会保持原有连接方式，不自动重试写操作。释放全部租约后可调用 `client.Shutdown()` 关闭服务，也可以在服务控制台按 `Ctrl+C`。

- **发布**：`Checkpoint(id)` 只创建私有代。确认 `Capabilities().SupportsCheckpointAndPublish` 后，停止写入并调用 `CheckpointAndPublish(id, expectedHead, requestId)`。只对绑定分支做比较交换，冲突保留私有代。回复丢失时，在释放租约前用同一客户端、租约、预期头和请求 ID 调用 `QueryPublication`；结果未知则先核对分支和工作区，不要盲目重试。
- 服务默认串行调度。可使用 `--scheduler parallel --cold-slots 1` 开启并行调度。`Return` 立即销毁租用的工作区。`Destroy` 请求延迟回收，入队失败时租约仍然有效。需要复用执行目录的应用可以直接使用 `Starry.Store.SlotPool`。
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

- **从 FuFuReFS 0.2.0 升级**：Starry 0.3.0 与旧源码及磁盘标识不兼容。保留原库，用导出的文件树初始化新库。Store v4 的固定大小 Merkle 叶格式不变。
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

采用 [MIT 许可证](LICENSE)。