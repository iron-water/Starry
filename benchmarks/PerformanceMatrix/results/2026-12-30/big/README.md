# Starry 0.3.0 · 科目4 大文件（Windows ReFS，A=Workspace / B=ChangeSet）· 公开证据汇总（自动生成）

> 本 README 由 `summarize.py` **仅根据公开 CSV**（`data/*.csv`）自动生成；不含绝对路径、本地身份或机器标识；
> 失败/空段/清理记录原样保留（不剔除样本）；`main` 为主统计，`smoke` 单列不混入。

## 公开数据来源（脱敏 CSV）

| file | rows | bytes | sha256 |
|---|---:|---:|---|
| runs.csv | 1 | 973 | `c2b6d3b0b2739ba969c0cc909c62361e93474d63e292c8e2abf6815b98a8aafa` |
| samples.csv | 80 | 170201 | `80495dce75c38d9129329fe8ee21b16eedf483bad7c11f8771e450d5fc1464bb` |
| space.csv | 600 | 124179 | `a96da3de9ee8340318445f435865c2b84816da9c153a1590f36d6d605d1f528c` |
| lcns.csv | 880 | 170865 | `e41d62b94517129dd0bb4bed66e1197e7760fb38f88ac4a310dce0a82e1998b8` |
| cleanup_events.csv | 400 | 26192 | `7f83d71cf146385fe927c2cccb57e0c0fcdd5307a4ed91b15fba8357a2ecac4e` |

## 总览（main tier）

- runs=1；rows=80（期望 80）；ok=80；verified=80；space_ok=80；fail=0；timeout=0；root_absent=80；root_empty=80。
- 矩阵：cells=20/20；ABBA 顺序=OK；完整=YES。
- 版本/环境：git_head=`e13604b8f8559c881121f38c111f75f839e45e06`；dotnet=`11.0.101`；os_family=`windows`；store_dll_sha256=`41E6FC242F0B4C461BE84547D08B668F0CECCFEDBB40780AD74DB7B133A94DC7`；expected_sha256=`173D01C8271BDDB3EBD274E9957AB28C793A99B46D3D18C3CE1603E45FDD0449`。

## 全量验证（main，计数/分母 = 样本数）

（`manifest_flat_matches` 预期为 0：`manifest.Sha256` 是 Store v3 Merkle 根，不是外部 flat SHA-256；`manifest_merkle_matches` 预期满计数；`workspace_*` 仅 ws 臂 40 行分母。）

| check | count |
|---|---:|
| ok / verified / space_ok | 80/80/80 of 80 |
| verification_scope=full | 80 |
| ok=1 | 80 of 80 (false=0, empty=0) |
| verified=1 | 80 of 80 (false=0, empty=0) |
| space_ok=1 | 80 of 80 (false=0, empty=0) |
| root_absent=1 | 80 of 80 (false=0, empty=0) |
| root_empty=1 | 80 of 80 (false=0, empty=0) |
| source_matches=1 | 80 of 80 (false=0, empty=0) |
| source_bytes_equal=1 | 80 of 80 (false=0, empty=0) |
| manifest_matches=1 | 80 of 80 (false=0, empty=0) |
| manifest_merkle_matches=1 | 80 of 80 (false=0, empty=0) |
| manifest_flat_matches=1 | 0 of 80 (false=80, empty=0) |
| reopen_manifest_equal=1 | 80 of 80 (false=0, empty=0) |
| base_manifest_matches=1 | 80 of 80 (false=0, empty=0) |
| oldgen_matches=1 | 80 of 80 (false=0, empty=0) |
| oldgen_bytes_equal=1 | 80 of 80 (false=0, empty=0) |
| payload_matches=1 | 80 of 80 (false=0, empty=0) |
| payload_bytes_equal=1 | 80 of 80 (false=0, empty=0) |
| base_owner_unchanged_lcn=1 | 80 of 80 (false=0, empty=0) |
| base_owner_unchanged_file=1 | 80 of 80 (false=0, empty=0) |
| integrity_healthy=1 | 80 of 80 (false=0, empty=0) |
| old_owner_absent_after_gc=1 | 80 of 80 (false=0, empty=0) |
| new_owner_after_gc_same=1 | 80 of 80 (false=0, empty=0) |
| new_owner_absent_after_gc=1 | 80 of 80 (false=0, empty=0) |
| post_gc_newgen_matches=1 | 80 of 80 (false=0, empty=0) |
| post_gc_integrity_healthy=1 | 80 of 80 (false=0, empty=0) |
| gc1_complete=1 | 80 of 80 (false=0, empty=0) |
| gc2_complete=1 | 80 of 80 (false=0, empty=0) |
| workspace_matches=1 | 40 of 40 (false=0, empty=0) |
| workspace_bytes_equal=1 | 40 of 40 (false=0, empty=0) |

| digest equality | count |
|---|---:|
| payload_flat_eq_expected | 80 |
| payload_merkle_eq_expected | 80 |
| payload_tree_eq_expected | 80 |
| source_flat_eq_expected_orig | 80 |
| source_merkle_eq_expected_orig | 80 |
| oldgen_flat_eq_expected_orig | 80 |
| oldgen_merkle_eq_expected_orig | 80 |
| oldgen_tree_eq_expected_orig | 80 |
| manifest_sha_eq_expected_merkle | 80 |
| manifest_sha_neq_expected_flat | 80 |
| workspace_flat_eq_expected | 40 |
| workspace_merkle_eq_expected | 40 |
| workspace_tree_eq_expected | 40 |

## 计时（ms，中位 [min–max]，每臂每 cell n 见下表；`P95 N/A（n<20）`）

`total_ms`：ws = 活文件编辑 + `Workspace.Checkpoint()`；cs = `BeginChanges` + `ReplaceRange` + `Commit()`；`Initialize`、`Fork`、重开验证、`CheckIntegrity`、删代空间阶段与清理均不计入。`B÷A` = ChangeSet ÷ Workspace（同轮同夹具，`<1` 表示 ChangeSet 更短）。

### 100 MiB

| case | n ws/cs | Workspace total_ms 中位 [min–max] | ChangeSet total_ms 中位 [min–max] | B÷A 中位比 | B÷A R1 / R2 | ws edit+ckpt | cs repl+commit | ws fork | init(ws/cs) | verify(ws/cs) |
|---|---:|---|---|---:|---|---:|---:|---:|---:|---:|
| E1 | 4/4 | 81.75 [80.46–83.82] | 77.63 [75.12–83.42] | 0.9496 | 0.9876 / 0.9273 | 81.74 | 77.02 | 104.64 | 350.03/341.44 | 2136.41/1435.84 |
| E2 | 4/4 | 78.83 [73.79–80.06] | 70.33 [63.42–72.98] | 0.8922 | 0.8902 / 0.8886 | 78.83 | 69.66 | 95.51 | 345.76/342.71 | 2109.08/1394.97 |
| E3 | 4/4 | 206.94 [202.35–225.97] | 131.95 [128.18–148.16] | 0.6376 | 0.6813 / 0.6036 | 206.94 | 131.32 | 95.78 | 346.61/372.08 | 2064.57/1392.39 |
| E4 | 4/4 | 198.96 [194.03–286.13] | 136.50 [131.48–143.42] | 0.6861 | 0.6861 / 0.5725 | 198.95 | 135.96 | 96.35 | 348.57/367.79 | 2075.96/1426.25 |
| E5 | 4/4 | 83.23 [78.16–85.80] | 73.59 [66.71–78.32] | 0.8842 | 0.8845 / 0.8842 | 83.22 | 73.11 | 98.91 | 357.96/355.79 | 2102.21/1419.10 |

### 512 MiB

| case | n ws/cs | Workspace total_ms 中位 [min–max] | ChangeSet total_ms 中位 [min–max] | B÷A 中位比 | B÷A R1 / R2 | ws edit+ckpt | cs repl+commit | ws fork | init(ws/cs) | verify(ws/cs) |
|---|---:|---|---|---:|---|---:|---:|---:|---:|---:|
| E1 | 4/4 | 239.97 [215.90–243.16] | 86.01 [85.65–90.23] | 0.3584 | 0.3872 / 0.3548 | 239.96 | 85.48 | 106.94 | 810.59/768.60 | 10897.53/7366.92 |
| E2 | 4/4 | 224.13 [220.66–229.03] | 79.30 [75.20–84.51] | 0.3538 | 0.3575 / 0.3515 | 224.13 | 78.77 | 102.18 | 783.86/780.71 | 10480.64/7094.63 |
| E3 | 4/4 | 1035.50 [879.52–1255.31] | 363.73 [355.06–550.59] | 0.3513 | 0.2936 / 0.5190 | 1035.49 | 363.19 | 107.95 | 876.27/768.78 | 10806.04/7120.48 |
| E4 | 4/4 | 820.39 [804.06–857.82] | 347.89 [323.17–558.47] | 0.4241 | 0.5522 / 0.4021 | 820.39 | 347.46 | 108.16 | 798.26/804.95 | 10527.59/7070.42 |
| E5 | 4/4 | 227.63 [222.12–233.16] | 80.38 [63.16–84.25] | 0.3531 | 0.3123 / 0.3646 | 227.63 | 79.85 | 110.07 | 849.26/779.56 | 10659.52/7090.06 |

Store 阶段计数（中位）：

| size | case | op_hashed_bytes ws/cs | op_cloned_bytes ws/cs | op_copied_bytes ws/cs | op_cpu_ms ws/cs | peak_rss ws/cs |
|---|---|---|---|---|---|---|
| 100 MiB | E1 | 105906176 / 1048576 | 104853504 / 104853504 | 4096 / 4096 | 132.81 / 78.12 | 74491904 / 71751680 |
| 100 MiB | E2 | 104865792 / 4096 | 104857600 / 104857600 | 4096 / 4096 | 117.19 / 70.31 | 71311360 / 68374528 |
| 100 MiB | E3 | 157294592 / 52432896 | 104861696 / 104857600 | 0 / 4096 | 234.38 / 187.50 | 74457088 / 68421632 |
| 100 MiB | E4 | 157278208 / 52424704 | 104853504 / 104853504 | 0 / 0 | 242.19 / 187.50 | 75579392 / 68222976 |
| 100 MiB | E5 | 105897984 / 1044480 | 104853504 / 104853504 | 0 / 0 | 132.81 / 70.31 | 72396800 / 69447680 |
| 512 MiB | E1 | 537919488 / 1048576 | 536866816 / 536866816 | 4096 / 4096 | 500.00 / 85.94 | 95090688 / 81772544 |
| 512 MiB | E2 | 536879104 / 4096 | 536870912 / 536870912 | 4096 / 4096 | 476.56 / 70.31 | 92938240 / 79724544 |
| 512 MiB | E3 | 805314560 / 268439552 | 536875008 / 536870912 | 0 / 4096 | 1242.19 / 812.50 | 97374208 / 80390144 |
| 512 MiB | E4 | 805298176 / 268431360 | 536866816 / 536866816 | 0 / 0 | 1312.50 / 726.56 | 96913408 / 78063616 |
| 512 MiB | E5 | 537911296 / 1044480 | 536866816 / 536866816 | 0 / 0 | 453.12 / 78.12 | 91492352 / 80660480 |

## 高方差（保留在主统计，单列）

（无高方差 cell：`(max−min)/median>1` 或 `max/min≥2` 均未触发。）

## 共享簇与去重物理 / 删代（ReFS 4 KiB 簇，payload，不含元数据）

`before_clone` = Initialize 后（source+base_owner）；`after_clone` = op 后（+new_owner，ws 另 +workspace_after）；并集×4096 为去重物理；`logical_bytes` = source+base+new(+ws) 逻辑长度和；`dedup_ratio_payload` = logical ÷ after；`old_reclaimable` = `|base_owner \ new_owner|×4096`；`new_reclaimable` = new owner 全部簇×4096。`delta_*` 为卷可用空间变化（每样本先差再取中位；受 TRIM/延迟影响，仅旁证，不作物理口径）。

| size | case | arm | before B | after B | Δ B | logical B | ratio | base∩new (same) | shifted | old_unique | new_unique | old_recl B | new_recl B | gc1 del/exp | gc2 del/exp | Δdelete_old B | Δdelete_new B |
|---|---|---|---:|---:|---:|---:|---:|---|---:|---:|---:|---:|---:|---|---|---:|---:|
| 100 MiB | E1 | cs | 104857600 | 104861696 | 4096 | 314572800 | 3.000 | 25599 (25599) | 0 | 1 | 1 | 4096 | 104857600 | 2/1 | 2/0 | -106496 | -147456 |
| 100 MiB | E1 | ws | 104857600 | 104865792 | 8192 | 419430400 | 4.000 | 25599 (25599) | 0 | 1 | 1 | 4096 | 104857600 | 4/1 | 2/0 | -1310720 | -344064 |
| 100 MiB | E2 | cs | 104857600 | 104861696 | 4096 | 314576896 | 3.000 | 25600 (25600) | 0 | 0 | 1 | 0 | 104861696 | 2/1 | 2/0 | -1171456 | -1015808 |
| 100 MiB | E2 | ws | 104857600 | 104865792 | 8192 | 419438592 | 4.000 | 25600 (25600) | 0 | 0 | 1 | 0 | 104861696 | 4/1 | 2/0 | -1064960 | -344064 |
| 100 MiB | E3 | cs | 104857600 | 104861696 | 4096 | 314576896 | 3.000 | 25600 (12800) | 12800 | 0 | 1 | 0 | 104861696 | 2/1 | 2/0 | 194801664 | 0 |
| 100 MiB | E3 | ws | 104857600 | 157290496 | 52432896 | 419438592 | 2.667 | 12800 (12800) | 0 | 12800 | 12801 | 52428800 | 104861696 | 4/1 | 2/0 | -1171456 | -352256 |
| 100 MiB | E4 | cs | 104857600 | 104857600 | 0 | 314568704 | 3.000 | 25599 (12800) | 12799 | 1 | 0 | 4096 | 104853504 | 2/1 | 2/0 | 0 | 0 |
| 100 MiB | E4 | ws | 104857600 | 157282304 | 52424704 | 419422208 | 2.667 | 12800 (12800) | 0 | 12800 | 12799 | 52428800 | 104853504 | 4/1 | 2/0 | -2449408 | -688128 |
| 100 MiB | E5 | cs | 104857600 | 104857600 | 0 | 314568704 | 3.000 | 25599 (25599) | 0 | 1 | 0 | 4096 | 104853504 | 2/1 | 2/0 | 0 | 0 |
| 100 MiB | E5 | ws | 104857600 | 104857600 | 0 | 419422208 | 4.000 | 25599 (25599) | 0 | 1 | 0 | 4096 | 104853504 | 4/1 | 2/0 | -1163264 | -344064 |
| 512 MiB | E1 | cs | 536870912 | 536875008 | 4096 | 1610612736 | 3.000 | 131071 (131071) | 0 | 1 | 1 | 4096 | 536870912 | 2/1 | 2/0 | 0 | 0 |
| 512 MiB | E1 | ws | 536870912 | 536879104 | 8192 | 2147483648 | 4.000 | 131071 (131071) | 0 | 1 | 1 | 4096 | 536870912 | 4/1 | 2/0 | 1612742656 | -1376256 |
| 512 MiB | E2 | cs | 536870912 | 536875008 | 4096 | 1610616832 | 3.000 | 131072 (131072) | 0 | 0 | 1 | 0 | 536875008 | 2/1 | 2/0 | -32768 | 0 |
| 512 MiB | E2 | ws | 536870912 | 536879104 | 8192 | 2147491840 | 4.000 | 131072 (131072) | 0 | 0 | 1 | 0 | 536875008 | 4/1 | 2/0 | 1610469376 | -147456 |
| 512 MiB | E3 | cs | 536870912 | 536875008 | 4096 | 1610616832 | 3.000 | 131072 (65536) | 65536 | 0 | 1 | 0 | 536875008 | 2/1 | 2/0 | 81920 | 0 |
| 512 MiB | E3 | ws | 536870912 | 805310464 | 268439552 | 2147491840 | 2.667 | 65536 (65536) | 0 | 65536 | 65537 | 268435456 | 536875008 | 4/1 | 2/0 | 1610539008 | -81920 |
| 512 MiB | E4 | cs | 536870912 | 536870912 | 0 | 1610608640 | 3.000 | 131071 (65536) | 65535 | 1 | 0 | 4096 | 536866816 | 2/1 | 2/0 | 81920 | 0 |
| 512 MiB | E4 | ws | 536870912 | 805302272 | 268431360 | 2147475456 | 2.667 | 65536 (65536) | 0 | 65536 | 65535 | 268435456 | 536866816 | 4/1 | 2/0 | 1615048704 | -2621440 |
| 512 MiB | E5 | cs | 536870912 | 536870912 | 0 | 1610608640 | 3.000 | 131071 (131071) | 0 | 1 | 0 | 4096 | 536866816 | 2/1 | 2/0 | 0 | 0 |
| 512 MiB | E5 | ws | 536870912 | 536870912 | 0 | 2147475456 | 4.000 | 131071 (131071) | 0 | 1 | 0 | 4096 | 536866816 | 4/1 | 2/0 | 1615056896 | -2605056 |

## 清理与失败（保留）

### 清理事件汇总（`data/cleanup_events.csv` 聚合）

| scope | key | by | lines | unique_samples | unique_runs |
|---|---|---|---:|---:|---:|
| event | root_checked | worker | 80 | 80 | 1 |
| event | root_empty | worker | 80 | 80 | 1 |
| event | subdir_absent | parent | 80 | 80 | 1 |
| event | subdir_absent | worker | 80 | 80 | 1 |
| event | subdir_created | worker | 80 | 80 | 1 |
| tier | main:rows | samples | 80 | 80 | 1 |
| tier | main:ok | samples | 80 | 80 | 1 |
| tier | main:verified | samples | 80 | 80 | 1 |
| tier | main:space_ok | samples | 80 | 80 | 1 |
| tier | main:fail | samples | 0 | 80 | 1 |
| tier | main:timeout | samples | 0 | 80 | 1 |
| tier | main:root_absent | samples | 80 | 80 | 1 |
| tier | main:root_empty | samples | 80 | 80 | 1 |

### 运行段（含空段/失败尝试/冒烟）

| tier | run_id | status | sizes | edits | abba | rows | ok | verified | space_ok | fail | timeout | root_empty | build | driver_exit | note |
|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|---|---|
| main | 20261229-223745 | ok | 104857600;536870912 | E1;E2;E3;E4;E5 | 2 | 80 | 80 | 80 | 80 | 0 | 0 | 80 | ok | 0 | runner_events=run_start,build_start,build_end,expected_ready,driver_start,driver_exit |

### 失败记录（`failures.csv`）

（无失败记录：所有运行段 status=ok 且所有样本 ok=1/verified=1/space_ok=1/root_absent=1/root_empty=1。）

## 口径与限制

- **夹具**：`big-v1`（单文件 `target.bin`，SHAKE256 分块流；100/512 MiB × E1–E5；域标签与上一轮一致，`expected.json` 摘要相同）。
- **顺序/样本**：每 (尺寸, 编辑) 两组 ABBA = `[ws,cs,cs,ws]×2`（8 样本）；每样本独立 worker 进程与独立子目录；`ws`=Workspace（Fork 计时单列不计入 total），`cs`=ChangeSet；无 warmup。
- **统计**：每 (size_mib, case, arm) n 个样本，报中位 `[min–max]`；`n<20` 不报 P95；高方差 cell（`(max−min)/median>1` 或 `max/min≥2`）保留在主统计并单列；`B÷A` 比值方向为 ChangeSet ÷ Workspace。
- **验证**：`verified=1` 需源/结果/旧代/ws 活文件全字节流比较 + 外部平坦 SHA-256 + `tree_digest` + 独立 v3 Merkle + manifest（重开前后）+ `OpenRead(gen0)` 旧代 + `OpenRead(newHead)` 新代 + `CheckIntegrity(HashPayloads=true)` + 旧代 owner LCN/文件元数据不变；`manifest.Sha256` 为 v3 Merkle（与 flat 分列，二者不混写）。
- **空间**：去重物理 = 角色集合 LCN 并集×4096（4 KiB 簇、payload、不含元数据；元数据 `N/A（未单独测量）`）；卷可用空间含元数据且受 ReFS TRIM/延迟影响会抖动，仅作旁证；逻辑大小/分配求和不当作去重后物理。
- **删代**：每样本校验后（不计入 total）删 source/ws → 设根到 newHead → `CollectGarbage(KeepLast=1, KeepClosedWorkspaces=false, MinimumAge=0, RetentionWindow=0)` 删旧代 → 复核新代 → `DeleteBranch` + GC 删新代；`space_ok=0` 只记 `space_error`，不改写计时样本 `ok`。
- **清理/根**：根由 `run-refs.py` 创建并最终删除；驱动只建每样本子目录 `<root>\sNNNN`，按身份（卷序列号+文件索引）删除子目录并返回空根；`root_absent`=子目录不存在、`root_empty`=根为空且身份未变；`cleanup_failed` 事件保留。公开 CSV 不含路径/根/子目录/卷号/文件索引/随机 generation ID/pid/host/命令行。
- **未测/限制**：单机串行、无并发；未做 drop-cache（样本源文件写后读回处于页缓存热态）；元数据字节 N/A；每 cell n=4（`P95 N/A（n<20）`）；本表只报观测差，不把差异拆成因果比例。

## 用法

```
python -B summarize.py
```
