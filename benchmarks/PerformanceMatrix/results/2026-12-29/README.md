# 2026-12-29 · Windows ReFS、WSL2 与 LayerFS 对照

这批数据回答三个不同的问题。只要一个可用的目录，LayerFS 挂载更快。派生后要读遍大量 1 KiB 文件，Windows 实体目录在四组测试中都早于 FUSE 挂载树读完，LayerFS 直接导出后全读又更快。若调用者已经知道改动范围，Store v3 的 `ReplaceRange` 在 512 MiB 文件中插入 4 KiB 只新增一个数据簇，代价仍包括后半段的哈希计算。

[上游 130 行](upstream/cases.csv) · [逐项三轮](pair/items.csv) · [目录树](scale/stats.csv) · [短命进程](turn/short.csv) · [并发](turn/concurrent.csv) · [大文件](edits/) · [多代空间](mixed/space.csv) · [跨系统](platforms/matrix.csv) · [百轮资源](soak/resources.csv)

## 机器、版本和复算

| 组件 | 本次实际使用值 |
|---|---|
| 机器 | Core Ultra 7 255HX，20 逻辑核，31.36 GiB 内存 |
| Windows | Windows 11 Enterprise 10.0.26300.9711，ReFS Dev Drive，4 KiB 簇，.NET SDK 11.0.101，Release |
| WSL2 | Ubuntu 26.04，6.18.58.1-microsoft-standard-WSL2，ext4 和回环 btrfs，FUSE 3.18.2，.NET SDK 11.0.101 |
| FuFuReFS | `fbb8036b1a910898aeccc61342a3807ca174e71f`，Store v3 |
| LayerFS | 主线 `f820e2f9957a6f5835f3954b286b69a0ca74f523`，CLI 报 2.0.1，Release 构建，`workspace mount --host`。稳定标签 `v2.0.1` 指向另一提交 `55f2f59f0` |
| 旧版对照 | `e581188f7756ead42b17369b010eaa0e7478a91a`。上游套件用同机重建，LayerPair 的历史对照来自另一天 |
| layerfs-benchmark | `7f801df209f78f5c0ebfacd8978807e7a7a3492e` |

在仓库根目录运行下列命令即可从公开 CSV 复算主要统计。脚本只读本目录，使用 Python 3.9+ 标准库。它不启动服务、不挂载卷，也不重跑工作负载。

```sh
python benchmarks/PerformanceMatrix/results/2026-12-29/summarize.py
```

[SHA256SUMS](SHA256SUMS) 覆盖本目录 36 份 CSV、复算脚本与本页，以 Git 中的 LF 换行字节计算。CSV 为 UTF-8。时间默认用毫秒，正文速览表取中位数，范围和样本数见对应 CSV 或复算输出。`n ≥ 20` 时 P95 取排序后第 `ceil(0.95 × n)` 项。耗时合计先按样本相加，缺失和不适用保留空值。复算输出用 `HV` 标注极差大于中位数或最大值至少为正最小值两倍的组。少于三次的组直接列原值。冷建指新目录或新实例，系统页缓存未清空。此次公开归档提供计时样本、摘要和复算逻辑，专用驱动、故障现场和机器日志保留在本地。仓库中的 [LayerPair](../../../LayerPair/) 和 [Scale](../../../Scale/) 提供基础工作负载。

## 1. 上游与同夹具对照

**上游宿主变体**覆盖 21 套，成功 126/130。缺少官方镜像和密封工具包，使用 WSL2 `--host`。单次观察不能估计冷缓存性能。新旧两版在共同的 18 套上分别成功 115/119 和 116/119。两版的 `100k` T7、T2、T6 均触发 25 秒超时，新版 B4 在第 1,000 个分支触发 300 秒准备预算。其余 3 套 `fs-basic` 只测新版，11/11。见[用例、预算和失败原因](upstream/cases.csv)与[共同套件的 633 条指标](upstream/metrics.csv)，各指标优劣方向看 `better` 列。`metrics.csv` 中 `comparison_status=failed_case` 的行保留失败前测得的准备耗时，不能参与成功用例的速度比较。`unavailable` 表示原始指标没有双端有效状态。

`deltabox`、`crosshost`、`deltabox-lite`、`fault-recovery`、`opendsec`、`storage-ablation`、`warm-merge` 需要额外节点、镜像、外部依赖或特权环境，本机未运行。上游套件按各自成功标准验收，未逐项验证整树 SHA-256。

**LayerPair** 在同一轮内以各实现耗时除以 LayerFS 耗时，先取每个用例的三轮配对比中位数，再对 26 项等权取几何平均。小于 1 表示用时更短。导入另按三组计算。`lifecycle` 包含打开、提交和关闭，`total` 另含命令执行，`with_prep` 再含该轮准备。FR1 独立列出。

| 实现 | total | lifecycle | with_prep | 导入 | total 用时更短的项数 |
|---|---:|---:|---:|---:|---:|
| LayerFS | 1.000 | 1.000 | 1.000 | 1.000 | 基准 |
| Windows Cold | 1.657 | 1.114 | 0.955 | 1.073 | 5/26 |
| Daemon + CLR 客户端 | 2.115 | 2.189 | 2.136 | 0.616 | 3/26 |
| Daemon + NativeAOT 客户端 | 2.048 | 2.170 | 2.074 | 0.579 | 4/26 |

- [冷直连与 LayerFS](pair/paired.csv)、[其他路径与不支持项](pair/additional.csv)、[输入与结果摘要](pair/digests.csv)、[逐项范围与比值](pair/items.csv)、[几何平均](pair/geomeans.csv)、[三组导入](pair/imports.csv)。`sensitivity_ratio_of_medians` 是各臂中位数之比，单独保留。
- [FR1](pair/fr1.csv) 读取同一份 10,365 字节文件。Cold 进程内读取的中位数为 3.024 ms，LayerFS `file read` 含 CLI 启停为 6.824 ms，配对比中位数为 0.468。该项只验证目标文件。免挂载的 [12 项共同操作](pair/logical.csv) 中，Windows 和 WSL2 Logical 相对 LayerFS 免挂载的耗时比分别为 0.341 和 0.203。LayerFS 免挂载接口缺少等价的范围替换操作。
- [W2](pair/w2.csv) 每轮 20 次提交。Cold 首次提交的配对比为 0.743。每轮先取第 2 至 20 次中位数，再跨轮比较，提交比为 0.844，含命令执行为 2.504。W2 在每轮结束时验树。[空命令](pair/shell.csv) 各 75 次，Git Bash、WSL Bash、LayerFS exec 分别为 68.02、3.03、13.93 ms，未从实测时间扣减。
- 两种客户端都连接 CLR 服务端。这里的 Daemon 驱动在私有检查点后另做临时分支创建、快进合并和删除。对 W2 每轮第 2 至 20 次逐次计算 `publish_ms / commit_ms`，各轮中位数在 CLR 为 85.60%–86.47%，NativeAOT 为 87.87%–88.97%。[逐次发布分解](pair/daemon-commits.csv)解释了与第 3 节周转数据的差别。[冷直连提交](pair/cold-commits.csv)单列。
- [跨日历史诊断](pair/historical.csv)的 26 项新旧中位耗时比几何平均为 0.806。两次运行时间、缓存和工具环境有差异，不能把全部变化归给版本升级。

## 2. 目录树就绪与全读

每格三轮，表内单位为秒。Windows 就绪计实体树克隆，LayerFS 就绪计 fork 与 mount。同步全读从派生开始计时，依次读前 100 个文件和余下文件。QD64 列计新树克隆与 `ReFS.ReadFilesBatch`。导出列独立计 `project export` 与导出树读取。

| 规模 | Windows 就绪 | LayerFS 就绪 | Windows 同步全读 | Windows QD64 含克隆 | LayerFS 挂载全读 | LayerFS 导出全读 |
|---|---:|---:|---:|---:|---:|---:|
| C1 10k × 1 KiB | 0.883 | 0.062 | 1.443 | 1.437 | 2.919 | 0.550 |
| C2 100k × 1 KiB | 8.328 | 0.087 | 14.174 | 14.439 | 28.830 | 5.341 |
| C3 300k × 1 KiB | 26.357 | 0.089 | 44.446 | 45.426 | 90.027 | 19.217 |
| C4 10k × 1 KiB 单目录 | 1.051 | 0.064 | 1.656 | 1.615 | 2.734 | 0.549 |
| C5 100k × 8 KiB | 11.549 | 0.091 | 45.736 | 21.371 | 30.559 | 6.261 |

除 C4 外每目录 100 文件。原 `refs` 驱动仅第一轮读完剩余文件，表中 Windows 就绪和同步全读统一取补测 `sync3` 三轮。比较队列深度应使用独立的 `batch-sync` 配对工作负载。C5 只读阶段从 34.43 s 降至 11.05 s，C3 从 20.16 s 增至 22.76 s。见[逐轮数据](scale/rounds.csv)、[分组统计及原生 cp 对照](scale/stats.csv)、[Windows 阶段](scale/windows-stages.csv)和 [Linux 阶段](scale/linux-stages.csv)。

[300k 树的 100 轮增量同步](scale/burst.csv)每轮改 100 文件，写入加跟踪同步为 34.92 [19.77–92.47] ms，P95 为 56.99 ms。每轮另验整树。并行阶段的工作线程累计时间可能超过墙钟时间。

## 3. 短命进程与并发

10k × 1 KiB，每次改 10 文件。周期取同一客户端的 `open + commit + close`。进程墙钟另含启动和全量验证。Windows 做私有 `Checkpoint`，LayerFS 的 `workspace commit` 推进工作分支。这里的 FR1 是 1 KiB，LayerFS 直接读挂载点。两端的返回、销毁与元数据查询也有语义差异。额外 Destroy 组共 10 次，汇总表保留整组分布，复算输出单列 1 次暖租与 9 次冷建。

| 实现 | 20 次周期中位 [最小–最大] ms | P95 ms | 进程墙钟中位 ms |
|---|---:|---:|---:|
| Cold | 1594.72 [1479.86–1727.90] | 1699.87 | 5548.75 |
| Daemon + CLR | 103.15 [85.81–122.25] | 115.47 | 4325.97 |
| Daemon + NativeAOT | 64.91 [53.60–79.74] | 76.39 | 3960.16 |
| LayerFS | 142.60 [130.33–5123.46] | 151.58 | 7817.30 |

[逐客户端样本](turn/samples.csv) · [九项短命指标](turn/short.csv) · [ACCA 重启与销毁回收](turn/other.csv) · [逐波记录](turn/waves.csv) · [并发分位数](turn/concurrent.csv)

| 并发数 | Windows 每波吞吐中位 | LayerFS 每波吞吐中位 | Windows 五波总吞吐 | LayerFS 五波总吞吐 |
|---|---:|---:|---:|---:|
| 4 | 2.15 | 10.07 | 1.765 | 9.878 |
| 8 | 2.15 | 12.94 | 2.007 | 4.916 |
| 16 | 2.09 | 13.28 | 1.919 | 1.212 |

单位为客户端数/秒。总吞吐取完成数除以五波 `active_span` 之和，含首波和重试。两端各完成 140/140 次。16 路最后一波 LayerFS 经历 6 次 Busy 重试，活跃窗口达 61.27 s。Windows 池容量为 16，返回和销毁各占一半，实际 62 次暖租、78 次冷建。并发验证覆盖工作区的 10 处修改、每波完整 head 和归还的池或分支，未逐客户端扫描整树。

## 4. 大文件与多代空间

每个尺寸和操作两组 ABBA，每臂四次。下表给出中位 ms。Windows `ws` 计编辑和私有检查点，`cs` 计 `ReplaceRange` 与提交。Linux `A` 计 LayerFS 编辑与提交，`B` 计 btrfs 克隆与编辑。挂载、初始化、核验等时间另列。中插、中删在普通文件接口上要移动后缀，`ReplaceRange` 已知编辑范围。

| 操作 | 100 MiB ws / cs | 100 MiB A / B | 512 MiB ws / cs | 512 MiB A / B |
|---|---:|---:|---:|---:|
| E1 覆写 | 77.98 / 64.46 | 39.87 / 8.36 | 233.78 / 75.31 | 43.54 / 8.99 |
| E2 追加 | 77.39 / 65.35 | 38.23 / 8.29 | 226.77 / 70.58 | 38.69 / 8.67 |
| E3 中插 | 206.45 / 125.80 | 2041.65 / 171.07 | 856.84 / 311.09 | 10423.40 / 976.95 |
| E4 中删 | 198.92 / 121.61 | 1955.95 / 165.90 | 808.91 / 301.72 | 10234.08 / 849.91 |
| E5 截短 | 75.73 / 70.36 | 35.05 / 7.34 | 232.26 / 79.14 | 39.01 / 7.77 |

每次变动 4 KiB。160 个正式样本通过读回校验。[Windows 样本](edits/windows.csv)含哈希字节数与新旧 LCN 共享簇。512 MiB 中插时，`cs` 共享移位后的 65,536 个后缀簇，只新增 1 簇，仍哈希约 256 MiB。普通工作区新增 65,537 簇。[Linux 样本](edits/linux.csv)中 `selected=False` 保留首次回环设备识别失败的整批记录，含 20 个跳过项及同一批的 20 个成功项。正式数据只取 `selected=True` 的 80 行。btrfs 记录 FIEMAP，LayerFS 记录存储增量。

混合树从 9,520 个文件演进 10 代，再从第 10 代派生并修改 10 个分支。[五条路径的 21 份状态摘要](mixed/states.csv)逐一相同，累计逻辑量为 5,834,706,229 B。

| 实现 | 建库单次 ms | 主线每代状态变更中位 ms | 全读含 SHA 中位 ms | 最终计量 B | 逻辑/计量 |
|---|---:|---:|---:|---:|---:|
| Store v3 | 1263.27 | 39.59 | 1307.95 | 271646720 | 21.479 |
| Compact 含基底及草稿 | 1239.54 | 310.20 | 1450.63 | 489078784 | 11.930 |
| LayerFS | 1949.82 | 144.74 | 4094.51 | 283766784 | 20.562 |
| btrfs | 874.84 | 26.21 | 621.77 | 282214400 | 20.675 |
| ext4 | 448.46 | 441.64 | 401.92 | 6202171392 | 0.941 |

[阶段边界](mixed/times.csv)随实现变化。Store 和 Compact 从已发布代读取，LayerFS 从已挂载目录读取，原生路径读普通目录。[21 态全读](mixed/reads.csv)另列 LayerFS 导出与含挂载时间。[空间审计](mixed/space.csv)按 ReFS 唯一 LCN 或 Linux 实测分配范围计量。Store 有 7,964 个无可见 LCN 的文件，共 18,847,391 B，内联数据与文件系统元数据无法同口径计入。相近数字不足以判定磁盘实际占用排名。

## 5. 跨系统控制

[六项对照](platforms/matrix.csv)将 Windows ReFS、FuFuReFS Linux 两种文件系统、LayerFS 和两种原生文件系统分开列出。Windows 的 100k × 8 KiB 同步首读使用补测三轮。[Linux 逐项记录](platforms/linux.csv)的 1,282 条指标来自 340 次试验，同一次试验可产生多个指标。`10k-turn` 是周转分项的另一种视图，`view_alias=True` 标记了也出现在单点视图中的 200 项。跨视图统计时必须排除重复。`observation` 在相同实现、用例、模式、变体、单点和指标内按出现顺序编号，区分原始 `sample_idx` 重用的 Shell 记录。原生修改不提交版本，原生 FR1 可能包含 `cat` 启动，FUSE 卸载也不等于删除实体树。系统、运行时、执行模型和引擎同时变化，不能从比值分摊各自的因果百分比。

## 6. 百轮稳定性及数据质量

同一 Daemon、容量 1、每轮改 10 文件后归还。[100 轮](soak/rounds.csv)全部完成。首轮冷建 1414.07 ms，后 99 轮周期为 94.73 [74.64–117.15] ms，P95 为 108.24 ms。[102 个资源观测点](soak/resources.csv)覆盖初始、每轮与末次空闲。轮末待回收数均为 0。保留代和租约文件随轮次增长。全量验证扫描的末十轮中位耗时比前十轮高 16.6%。这段观测无法证明长期无泄漏。

早期 9 次旧版上游尝试有并行干扰，已隔离并串行复测。M06 的 4 次旧尝试曾写删共享临时路径，无法确认执行前状态。两端均改为私有路径后重测，这 4 次结果不计入成绩。另有测试配置目录位于系统临时区，退出后已清理。故障、超时与高方差记录留存于原始档案。公开 CSV 的范围限于去除机器身份信息后的成绩与核验字段。
