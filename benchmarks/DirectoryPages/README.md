# Store 目录页对照

当前工作树对照 Store v3；`rename` 行用 `storeFormat` 标明实际版本，`initialManifestBytes`、`deltaManifestBytes` 统计两代各自 `manifest.bin` 的完整长度（v3 包含本代叶页、目录摘要和根）。原型只投影命名空间与内容定位，不模拟 `LogicalId` 历史。下方存档是 v2 的历史测量（来自改名前的 FuFuReFS 0.2 时代，`results/` 保留旧名与旧快照），不能当作 v3 结果。

在仓库根目录用 PowerShell 7 运行。需要本地 .NET 11 SDK 和 R 盘 ReFS。默认直接引用工作区项目（`DirectoryPages.csproj` 指向 `src/Starry.Store`）；重新运行时请给结果文件换名以保留原始数据。

```powershell
$out = "$PWD\artifacts\pages05"
New-Item -ItemType Directory -Force -Path $out | Out-Null
dotnet build benchmarks/DirectoryPages -c Release --artifacts-path artifacts/pages05/build -p:NuGetAudit=false -p:RestoreSources="$PWD\benchmarks\DirectoryPages"
if ($LASTEXITCODE) { throw 'Build failed' }
dotnet "$out\build\bin\DirectoryPages\release\DirectoryPages.dll" | Tee-Object -FilePath "$out\repeat.jsonl"
if ($LASTEXITCODE) { throw 'Verification failed' }
```

固定源码时可用 `-p:StoreSource=<src 目录>`；`DirectoryPages.csproj` 只在 `$(StoreSource)` 下找 `Starry.Store/Starry.Store.csproj`，因此覆写值必须是含改名后 `Starry.Store` 的 `src` 目录。示例里旧提交 `f27ea7288365990f4451fca8b80b67b5eb8c1780` 属于改名前的 FuFuReFS（目录名 `src/FuFuReFS`、`src/FuFuReFS.Store`，命名空间 `FuFuReFS`），不能直接作为当前探针的 `StoreSource`；该类历史数据只保留在 `results/`，不与改名后的新测混算。

传 `--smoke` 将文件数减为 200。程序创建唯一的 `R:\pages05-<guid>`，结束时删除。独立生成 100 个目录各 100 个小文件，初始化后在同一源目录 Attach，执行 `tree` 到 `tree2` 的纯改名。保持文件身份稳定，未计分叉。对照数据来自 `ExportJsonLines` 和 `Manifest`。页内保存相对名称和稳定的物理来源路径，导出时还原 OwnerPath。SHA-256 覆盖每页和根记录，篡改子页必须被拒绝。

仅在已知默认策略、无链接、单一根子目录纯改名的条件下替换根页。策略或内部绝对链接可能受影响时必须重新检查相关条目，可从 Store 重新导入。改名计时只覆盖页和根记录读写，Store Checkpoint 包含扫描和提交。三种读取均重新打开文件并校验，同进程固定顺序单次计时，缓存和 JIT 均未控制。映射方案逐页映射并复制到托管缓冲。读取字节为逻辑字节。Store 重开包含 Open 和 Manifest，额外承担 Store 校验及索引构建。

历史样本由 Store 执行实际双父合并，将四代分别导入和重开核对。页原型独立截断根记录并回收不可达页，再与 Store CurrentOnly 后重开的版本、全量条目对照，抽查全部三个文件内容。原型不实现合并算法、生产发布、崩溃恢复或迁移。

## 单轮记录

`artifacts/pages05/n1.jsonl` 在 .NET 8.0.34、ReFS 上记录了 10,101 条目。v2 改动 20,202 条，增量清单 612,259 B。原型遍历 1 条，复用 101/102 页，新页 95 B 加根记录 396 B。初始页和根记录共 1,429,810 B，超过 v2 的 571,796 B。保留两代时页原型合计 1,430,301 B，v2 为 1,184,055 B。单轮改名节省增量，尚未抵消初始开销。

| 读取方式 | 全量 ms | 单条 ms | 单条逻辑字节 |
|---|---:|---:|---:|
| 紧凑二进制整读 | 61.52 | 13.18 | 1,536,859 |
| 按页读取 | 37.82 | 0.83 | 23,699 |
| 逐页内存映射 | 64.48 | 0.97 | 23,699 |

单条读取访问 3 页、201 条目。单样本不足以判断稳定性能或确定生产格式。

[本轮工作树的完整 N1 回执](results/2026-12-15/n1.jsonl)来自当时的默认项目引用。10,000 个文件全部复用哈希，v2 增量清单 614,230 B，页原型的改名新增 491 B。两代总量仍高于 v2，当时的决定是继续保留 v2。
