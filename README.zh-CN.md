# FuFuReFS

**面向 `.NET 11` 的高速写时复制目录克隆、Store v3 二进制快照与 NativeAOT 就绪工作区引擎 —— 无需虚拟盘驱动、零第三方依赖，核心库不依赖常驻服务。**

当你需要让多个 AI 编程助手、并行测试任务或构建流水线同时改动同一份大型代码库，又不想每次复制几万个文件等上几十秒、或者把 SSD 空间成倍撑爆时，**FuFuReFS** 可以帮你在 Windows ReFS、macOS APFS 和 Linux（`btrfs` / XFS）上近乎零拷贝地分出相互独立的真实工作目录；再配合可选的 **`FuFuReFS.Store`（v3）**，直接获得本地分支、快照检查点、历史追溯、三方合并，甚至**不落盘目录就能直接读写与改代码**的能力，而且全程不依赖 `git` 命令行。

[English](README.md) · **简体中文** · [中文 Wiki](https://github.com/iron-water/FuFuReFS/wiki) · [English Wiki](https://github.com/iron-water/FuFuReFS/wiki/English) · [开源许可](LICENSE)

---

## 为什么选择 FuFuReFS？

- **需要真实目录时，它就是普通文件夹**：不同于 FUSE 或系统占位符驱动，分出来的工作区是磁盘上货真价实的可写目录，各类编译器、脚本、Shell 和测试工具都能直接运行，不用装任何驱动。
- **支持写时复制的系统自动省空间，不支持的系统平滑接管**：在 ReFS、APFS、btrfs、XFS reflink 上未改动文件共享物理簇，只有写入时才分配新块；切到 NTFS、ext4 或跨盘操作时自动回退为高速多线程物理复制，业务代码无需改动。
- **纯代码编辑阶段甚至不用建目录**：通过 `LogicalWorkspace`，在带认证的 Store v3 二进制分页主清单上就能直接读文件、全文检索、局部改写、重命名移动、三方合并；真正要跑外部编译或测试命令时，再按需一键生成物理工作区。
- **纯 `.NET 11`、零依赖、全仓 NativeAOT 就绪**：全部 4 个生产程序集（`FuFuReFS`、`FuFuReFS.Store`、`FuFuReFS.Client`、`FuFuReFS.Daemon`）均开启 `<IsAotCompatible>true</IsAotCompatible>` 并使用 `System.Text.Json` 源生成（`PublishAot=true` 零警告发布）；默认不启动常驻守护进程，也不触碰你的 `.git`，可选本地服务由你自行启停。

---

## 两个干净的层级（外加可选服务）

```text
你的应用 / 构建系统 / AI 工作流（CLR 或 NativeAOT）
   ├── FuFuReFS         -> 目录写时复制、增量同步、IOCP 异步冷批读、离线 ACL/ADS 审计、并行删树、ContentStore
   ├── FuFuReFS.Store   -> Store v3 二进制分页主清单 + FFPI 分叉覆盖、多分支快照、逻辑编辑、三方合并、批读校验、回收与备份
   └── FuFuReFS.Client / FuFuReFS.Daemon（可选） -> Windows 保活命名管道服务：亚 2 ms 读取、热复用与可验证的重启复用池
```

| 程序集 | 适合什么时候直接引入 | 运行环境 |
| --- | --- | --- |
| **`FuFuReFS`** | 高效克隆目录、增量同步镜像文件夹、用异步 IOCP 批读加速新克隆冷树扫描（`ReadFilesBatch`）、显式离线审计 Windows ACL/ADS（`AuditSecurity`），或极速删除大目录树。 | Windows（ReFS CoW + NTFS 回退）、Linux（`btrfs` / XFS reflink / `ext4`）、macOS（APFS）；`IsAotCompatible` |
| **`FuFuReFS.Store`** | 像本地版本库一样维护 Store v3 不可变历史代、并发分支、三方合并、免落盘逻辑编辑、高频复用池、经认证的异步冷批读（`VisitFilesBatch`）或增量本地备份。 | 跨平台（`.NET 11`），单向基于 `FuFuReFS`；`IsAotCompatible` |
| **`FuFuReFS.Client` + `FuFuReFS.Daemon`**（可选） | 跨短命进程保活同一 Store：经 Windows 保活命名管道提供亚 2 ms 认证读取（`Stat`/`List`/`ReadFile`）、预热工作区租约（10k 三项周期 CLR ~112 ms / AOT ~105 ms）、后台回收排空、透明 `fallbackStore` 降级与 DPAPI + HMAC-SHA256 重启复用池。 | 仅 Windows（`IsAotCompatible`，支持 NativeAOT）；上面的两个库无需它也能独立工作 |

---

## 快速上手

环境需要 [.NET 11 SDK](https://dotnet.microsoft.com/)（项目目标框架为 `net11.0`）：

```sh
git clone https://github.com/iron-water/FuFuReFS.git

# 仅使用底层克隆、同步、冷批读与离线审计原语：
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj

# 需要 Store v3 分支、快照、逻辑编辑与合并等完整能力：
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Store/FuFuReFS.Store.csproj

# 可选 Windows 保活本地服务客户端（兼容 CLR 与 PublishAot=true）：
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Client/FuFuReFS.Client.csproj
```

### 1. 克隆、增量同步与极速删除目录

```csharp
using FuFuReFS;

// 分出一份独立可写副本（在 ReFS / APFS / btrfs / XFS 上自动共享未改内容块）。
var cloned = ReFS.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"文件数: {cloned.Files}, 块克隆字节: {cloned.ClonedBytes}");

// 仅同步变动部分到已有副本，跳过未改动文件并清理失效条目。
var synced = ReFS.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"更新: {synced.Files}, 清理: {synced.DeletedFiles}");

// 并行自底向上删除整棵目录，不误伤符号链接和 Junction 指向的外部目录。
ReFS.DeleteDirectory(@"R:\work-01");
```

### 2. 建立分支、工作区检查点与合并发布

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history");
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");

// 从 main 分出普通可写工作目录，由任意工具自由修改后保存检查点。
using var work = store.Fork("main", @"R:\agent-work");
var startHead = work.Base;
File.WriteAllText(Path.Combine(work.Root, "notes.txt"), "done\n");

var checkpoint = work.Checkpoint();
var published = store.Publish(work, "main", startHead, MergeRules.AutoText);
Console.WriteLine(published.Published
    ? $"已合并发布到 main ({published.Head})"
    : $"检测到并发修改冲突，请基于 {published.Head} 处理");
```

### 3. 不在磁盘建目录，直接在逻辑工作区编辑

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
    Console.WriteLine($"{hit.Path} 第 {hit.Line} 行");

// 只有真的要运行外部命令时，才按需落地成真实可写目录：
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## Store v3：统一二进制主清单、`FFPI\x03` 分叉叶共享与摘要规则

`FuFuReFS.Store` 使用干净的 v3 格式（`FuFuReFS.Store/3/{Windows|Unix}`）。每一代只有一份带认证的二进制主清单 `manifest.bin`（`FFPG\x03` 头、`FFPL\x03` 叶页、可选 `FFPI\x03` 分叉身份覆盖表与 `FFPD\x03` 目录哈希）——分页索引就是主清单本身，不再有 JSON+Brotli 清单或旁路页索引文件；读取时逐页校验摘要，加载时复核存储祖先链。

- **增量分叉叶页共享（`FFPI\x03`）**：分叉工作区首次 `Checkpoint()` 时不再整树重写全部叶页，而是直接共享所有未改动的祖代 `FFPL\x03` 叶页，仅重写脏叶并在 `FFPD\x03` 之前附写受根 SHA-256 认证的紧凑 `FFPI\x03` 身份覆盖表（`9 + 16 × Count` 字节；`CurrentOnly` 压缩时自动折入叶页并清除）。配合有界 `leafOrderCache` 与源生成目录哈希，10k 文件常驻检查点中位数由 **64.91 ms → 22.85 ms**（-64.8%），冷直连检查点由 **272.12 ms → 156.48 ms**（-42.5%）。
- **摘要规则**：小于 1 MiB 的文件，`TreeEntry.Sha256` 是普通平坦 SHA-256；达到 1 MiB 的文件使用按长度绑定的 SHA-256 Merkle 根，叶块固定为 1 MiB。`SnapshotStore.ContentDigest(data)`（以及 `ContentDigest(fileStream)`）对完整内容计算同一个值。
- **外部平坦 SHA-256**：描述外部字节的回执仍保留整文件平坦 SHA-256：`UnifiedPatchFileChange.OldSha256` / `NewSha256`、`MergeSessionResolution.Sha256`、`PlanBackup()` 返回的 `BackupFile.Sha256`，以及 `LocalBackup` 底层 `ChunkReceipt.Sha256`。小于 1 MiB 的文件其清单摘要本来就等于平坦 SHA-256。
- **v2 只拒绝，不原地迁移**：`SnapshotStore.Open` 遇到 v1/v2 或未知格式标记会抛出 `InvalidDataException`，且不修改旧目录。迁移时请新建一个空的 v3 Store 目录，用 `Initialize` 从干净工作树重新导入（同卷 ReFS 块克隆仍会共享未改文件），校验通过后再切换并停用旧目录。

```csharp
var store = SnapshotStore.Open(@"R:\history-v3"); // 空目录：创建 v3 Store
store.Initialize("main", @"R:\baseline");         // 全新导入；旧 v2 Store 不会被改动
```

---

## 显式异步冷批读（`ReadFilesBatch` 与 `VisitFilesBatch`）

单文件热路径有意保持同步，避免给缓存命中的点查引入异步调度开销。当需要在 Windows 上批量读取成千上万份刚克隆或冷身份文件时，可显式选用重叠 IOCP 冷批读管道：

```csharp
using FuFuReFS;
using FuFuReFS.Store;

// 1) 底层目录冷批读（Windows IOCP QD=64、4 KiB 页对齐原生缓冲；
//    拒绝目录与重解析点；回调顺序可能与输入不同，但 index 始终对应 paths[index]）。
ReFS.ReadFilesBatch(paths, (index, bytes) =>
{
    Process(paths[index], bytes);
}, new BatchReadOptions { QueueDepth = 64, NoBuffering = false, MaxBufferBytes = 1 << 20 });

// 2) Store v3 不可变快照的经认证冷批读
//    （全程持 GC 共享锁，默认逐文件校验长度与平坦/Merkle ContentDigest）。
store.VisitFilesBatch(store.Head("main"), (entry, bytes) =>
{
    Process(entry.RelativePath, bytes);
}, include: e => e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
```

在 Windows 11 ReFS 3.14 全新块克隆的 **100,000 × 8 KiB**（781.25 MiB）数据集上，`ReFS.ReadFilesBatch(QD=64)` 完成全量 SHA-256 校验仅需 **13.74 秒**，相较 `QD=1` 的 **47.93 秒** 提速 **3.49×**（`NoBuffering = true` 实测 **13.24 秒**）；`SnapshotStore.VisitFilesBatch` 完成 10,000 × 8 KiB 完整内容认证仅需 **1.09 秒**。非 Windows 平台或 `QueueDepth = 1` 自动以相同语义顺序回退。

---

## 可选本地服务（Windows）与 NativeAOT

核心库和 Store 从不依赖服务。若短命进程或 AI Agent 频繁共用同一个 Store，可另启 `FuFuReFS.Daemon`：它通过保活本地命名管道让 Store 保持热状态，提供亚 2 ms 的已验证读取（`ReadFile`、`ReadFiles`、`Stat`、`List`）、预热工作区租约、后台回收排空与带签名的重启复用。客户端为 `FuFuReFS.Client.DaemonClient`，引入 `src/FuFuReFS.Client/FuFuReFS.Client.csproj` 即可使用（同时兼容 CLR 与 `PublishAot=true`）。

在仓库根目录启动（解决方案会一并构建全部 4 个生产项目与测试套件）：

```powershell
dotnet run --project src/FuFuReFS.Daemon -c Release -- --store R:\history-v3 --pipe fufurefs-main --branch main
```

服务打开 Store 并预占全部 16 个管道实例后会打印 `READY`。参数中 `--store` 与 `--pipe` 必填；`--branch` 默认 `main`，`--capacity` 默认 `1`（1–16 个空闲池条目），`--max-pending` 默认 `16`，`--max-bytes` 默认 `8589934592`。它仅在 Windows 运行，要求本地固定磁盘上的 v3 Store，并且每个 Store 只允许一个守护进程（由 `locks/daemon.lock` 排他锁定）。

```csharp
using FuFuReFS.Client;

using var client = new DaemonClient("fufurefs-main", timeoutMs: 2000,
    fallbackStore: @"R:\history-v3", branch: "main");
var lease = client.Fork();
File.WriteAllText(Path.Combine(lease.Root, "notes.txt"), "done\n");
var checkpoint = client.Checkpoint(lease.Id);
client.Return(lease.Id);      // 归还到预热池
Console.WriteLine(client.Status());
client.Shutdown();            // 优雅关闭；仍有活跃租约时会拒绝
```

- **16 实例保活管道与权限模型**：在打印 `READY` 前，`LocalPipe.CreateAll` 预创建并长持全部 **16/16** 个命名管道实例（0 号强制 `FILE_FLAG_FIRST_PIPE_INSTANCE`，全部启用 `PIPE_REJECT_REMOTE_CLIENTS`），使 NPFS 对外部 `CreateNamedPipeW` 抢注直接返回 `ERROR_PIPE_BUSY`/`ACCESS_DENIED`，同时并发接受多路持久保活连接并在会话层经单一 `sessionGate` 严格串行化执行。DACL 只向当前登录会话（logon SID）授权，两端经纯原生 P/Invoke 核对对端进程令牌（用户、logon SID、完整性级别、会话、提升类型与 filtered-token 状态，拒绝 AppContainer 与受限令牌；服务端每次请求均重验有效客户端令牌）。托管目录全生命周期以无 `FileShare.Delete` 句柄钉驻（全部变更型动词与收尾操作重跑 `directories.Verify()`），托管工作区仅位于 `<store>.daemon/work/<guid>`，复用池位于 `<store>.daemon/pools/`。
- **实测性能与 NativeAOT**：在 10k × 1 KiB ReFS 夹具上，保活管道将常驻 `FR1` / `Stat` / `List` 中位数全部压至 **2 ms 以内**（CLR `1.35 / 1.71 / 1.41 ms`，NativeAOT `1.42 / 0.86 / 1.14 ms`），三项周期（`open + checkpoint + close`）达 **~112 ms**（CLR `112.16 ms`）与 **~105 ms**（NativeAOT `105.36 ms`）。独立 `PublishAot=true` 客户端（0 警告）将建连+`Status` 由 `34.67 ms` 降至 **2.09 ms**（16.6×），短命进程端到端墙钟由 `405.32 ms` 降至 **148.00 ms**（2.74×）。
- **降级**：首次连接失败且提供了 `fallbackStore` 时，`DaemonClient` 将本地回退隔离在 `[MethodImpl(MethodImplOptions.NoInlining)]` 路径中（避免远程调用触发 `FuFuReFS.Store` JIT），并在进程内对同一 Store 执行同样的操作；一旦请求已发出，就不再切换传输或重试写操作。`StoreOptions.UseJournalNames` 默认开启，遇权限拒绝时缓存该卷并静默回退到非特权 USN 读取。
- **重启签名与关闭**：无活跃租约时调用 `client.Shutdown()` 或在服务控制台按 `Ctrl+C`，两者都会停止接收请求、排空已入队回收，并使用一次性的 32 字节随机密钥对空闲池重启记录做 HMAC-SHA256 签名；密钥与状态文件身份只保存在当前用户 DPAPI 保护的本机配置记录中（`%LOCALAPPDATA%\FuFuReFS\Daemon\pools`），并在触碰任何池目录前先消费票据。强杀、崩溃或签名/目录身份/分支头/策略/根哈希/USN 窗口任一不符时，服务回收未验证池项并退回冷分叉。

---

## 显式离线安全审计（Windows）

`ReFS.AuditSecurity(path, options, cancellationToken)` 是显式、只读、离线的 Windows 所有者/组/DACL 与命名数据流（ADS）审计。克隆、同步、分叉、检查点等任何热路径都不会调用它；它也不会改变常规复制行为：只以只读 `OBJ_DONT_REPARSE` 句柄打开元数据，不读取文件数据，也从不跟随重解析点。

```csharp
using FuFuReFS;

var report = ReFS.AuditSecurity(@"R:\work-01");
Console.WriteLine($"complete={report.Complete} clean={report.Clean} " +
    $"files={report.Files} dirs={report.Directories} links={report.Links} " +
    $"named streams={report.NamedStreams}");
foreach (var entry in report.Entries)
    Console.WriteLine($"{entry.RelativePath}: ACL {entry.AclStatus}, streams {entry.StreamsStatus}");
```

每个 `SecurityAuditEntry` 记录 `Owner`、`Group`、`DaclPresent`、`DaclProtected`、`DaclAceCount`、`DaclSha256`、`NamedStreams`，以及显式的 `AclFailure` / `StreamsFailure` / `EnumerationFailure`。只有每个条目都完成检查且没有错误、拒绝访问、链接跳过或截断时，`SecurityAuditReport.Complete` 才为真；`Clean` 还要求存在所有者/组、DACL 存在且非空，并且没有任何命名数据流。缺失路径、拒绝访问、安全描述符或流缓冲区超限以及截断都会记录在条目或报告里而不会被吞掉，取消则抛出 `OperationCanceledException`，因此不完整的报告绝不会看起来是干净的。`SecurityAuditOptions` 提供上限：`MaxEntries`（默认 1,000,000）、`MaxDepth`（128）、`MaxSecurityDescriptorBytes`（64 KiB）与 `MaxStreamBufferBytes`（64 KiB）。非 Windows 平台调用会抛出 `PlatformNotSupportedException`。

---

## 核心能力一览

- **原生 CoW 优先、全平台平滑回退**：自动利用 ReFS 簇克隆、Linux `FICLONE`、macOS `clonefile`，并在触发 ReFS 单区引用上限或非 CoW 卷时无缝切换为安全物理复制。
- **严谨的链接与隔离边界**：工作区绝不与源目录共享可写硬链接；如确实需要在克隆体内保留源树原有的硬链接组，可选用 `CloneDirectoryFidelity` 安全重建；默认跳过而不穿越外部链接目标。
- **逻辑工作区与可恢复合并会话**：不落盘即可完成文件检索、文本替换、大文件局部修改、统一补丁（`UnifiedPatch`）导入导出，以及支持逐项裁决与跨进程断点续接的 `MergeSession`。
- **完整历史审计、重命名追踪与安全回收**：支持查看提交元信息、按文件真实身份跨重命名追踪 `Blame`、按保留窗口做有界垃圾回收（以及异步延迟释放目录）、以及去重校验的增量本地备份（`LocalBackup`）。
- **高频任务、冷批读与非 CoW 卷优化**：提供可信目录高频复用（`EnableWorkspaceReuse` / `Refork`）、Store v3 二进制分页主清单与 `FFPI\x03` 增量叶页共享、IOCP 异步冷批读（`ReadFilesBatch` / `VisitFilesBatch`），以及专为普通盘节省空间的打包分块工作区（`CompactWorkspace`）。
- **全仓 NativeAOT 与可选本地服务**：全部 4 个生产程序集均开启 `<IsAotCompatible>true</IsAotCompatible>`（`PublishAot=true` 零警告），并附带可选 Windows 保活命名管道服务 `FuFuReFS.Daemon` + `DaemonClient`。
- **显式离线安全审计**：`ReFS.AuditSecurity` 按需只读报告 Windows 所有者/组/DACL 与命名数据流，绝不进入热路径，任何不完整结果都明确标出。

---

## 清晰的设计边界

为了让库保持简单、可靠、可控，以下行为是有意**不做**的：

- **不是虚拟文件系统或挂盘服务**：不提供 Windows ProjFS 占位符、VHDX 容器、内核驱动或 FUSE 守护进程。可选本地服务仅通过命名管道服务 Store，不会挂载目录，库本身不依赖它。
- **单文件热路径保持同步**：`ReFS.ReadFilesBatch` 与 `SnapshotStore.VisitFilesBatch` 面向大批量冷树扫描；单文件点查维持同步零调度开销。
- **不迁移系统权限与备用流**：专注于常规文件内容、稀疏布局、修改时间戳与 Unix 权限位，不复制 Windows ACL 或 NTFS/ReFS 备用数据流（ADS）；需要时可在 Windows 上显式调用 `ReFS.AuditSecurity` 做只读离线审计，但它不属于克隆、同步、分叉或检查点路径。
- **假定受控本地存储**：存储目录、基线源目录与工作目录需互不包含，且位于受控安全的本地存储环境；Store v3 会拒绝旧格式目录，请新建 Store 导入迁移。

---

## 深入了解（GitHub Wiki 中英百科）

完整 API 手册、结构与原理图解、选项速查表、实测平台差异与构建打包指南全部收录在 **双语 GitHub Wiki**：

- **[中文百科首页（完整中文文档）](https://github.com/iron-water/FuFuReFS/wiki)**
  - [核心克隆与增量同步](https://github.com/iron-water/FuFuReFS/wiki/Core-Clone-and-Sync) · [分代存储与实体工作区](https://github.com/iron-water/FuFuReFS/wiki/Store-and-Generations) · [逻辑工作区、页索引与紧凑覆盖](https://github.com/iron-water/FuFuReFS/wiki/Logical-Workspaces-and-Compact)
  - [合并、历史追踪与本地备份](https://github.com/iron-water/FuFuReFS/wiki/Merge-History-and-Backup) · [工作区复用、批处理与调优参数](https://github.com/iron-water/FuFuReFS/wiki/Reuse-Batches-and-Tuning) · [本地服务与 NativeAOT](https://github.com/iron-water/FuFuReFS/wiki/Daemon-and-NativeAOT)
  - [平台边界与性能基准](https://github.com/iron-water/FuFuReFS/wiki/Platform-Limits-and-Benchmarks) · [构建、测试与打包](https://github.com/iron-water/FuFuReFS/wiki/Build-and-Test)
- **[English Wiki Hub](https://github.com/iron-water/FuFuReFS/wiki/English)**（完整英文同步文档）

---

## 构建与测试

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release
```

解决方案会一并零警告构建全部 4 个 NativeAOT 就绪生产程序集（`FuFuReFS`、`FuFuReFS.Store`、`FuFuReFS.Client`、`FuFuReFS.Daemon`）与两套测试套件。

在 Windows 上如需跑完真实的 ReFS 块克隆与 USN 日志验证，只需传入任意已存在的 ReFS 目录（加 `--quota` 还会测试引用上限触发与恢复）：

```powershell
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release -- --refs R:\ --quota
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release -- --refs R:\
```

## 开源许可

基于 [APACHE2.0NC-1.0](LICENSE) 开源（Apache 2.0 条款 + 排除 Anthropic 使用，见 https://github.com/tacticodotai/apache2.0nc）。
