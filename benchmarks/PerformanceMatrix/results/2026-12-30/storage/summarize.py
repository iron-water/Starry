"""Offline summary for Starry's snapshot, unrelated-import and splice experiments."""
import csv
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent


def load(name):
    with (HERE / name).open(encoding='utf-8', newline='') as f:
        return list(csv.DictReader(f))


def selected(rows, **criteria):
    return [r for r in rows if all(r[k] == str(v) for k, v in criteria.items())]


def interval(values):
    values = list(values)
    if len(values) < 3:
        return ', '.join(f'{v:.2f}' for v in values)
    return f'{median(values):.2f} [{min(values):.2f}–{max(values):.2f}]'


def values(rows, column, scale=1):
    return interval(float(r[column]) / scale for r in rows)


def table(header):
    print('| ' + ' | '.join(header) + ' |')
    print('|' + '---|' * len(header))


def row(*fields):
    print('| ' + ' | '.join(map(str, fields)) + ' |')


def snapshots():
    samples = load('btrfs.csv')
    phases = load('btrfs-phases.csv')
    assert len(samples) == 27
    print('## WSL2 回环 btrfs\n')
    print('普通用户，无 `user_subvol_rm_allowed`。每棵树每文件 1 KiB，三轮交错。原始 ioctl、Store 快照分叉和 Store 逐文件克隆分开计。单位为毫秒，列出中位数 [最小–最大]。\n')
    table(['文件数', '请求', '调用或完整 Fork', '加载清单', '身份探测', '首读', '独立验证', '回收完成'])
    for files in (10000, 100000, 300000):
        for arm in ('ioctl', 'snapshot', 'ficlone'):
            group = selected(samples, files=files, requested=arm)
            assert sorted(int(r['round']) for r in group) == [1, 2, 3]
            assert all(r['hit'] == 'True' and r['actual'] == arm and int(r['verifiedBytes']) == files * 1024 for r in group)
            indexes = selected(phases, files=files, requested=arm, phase='LoadIndex')
            row(files, arm, values(group, 'ioctlMs' if arm == 'ioctl' else 'forkMs'),
                values(indexes, 'wallMs') if indexes else '—',
                *(values(group, c) for c in ('identityProbeMs', 'firstReadMs', 'verifyMs', 'reclaimMs')))
    print('\n`forkMs` 包括 Store 交付工作。`identityProbeMs` 是额外的探测计时。`btrfs-phases.csv` 的分段有嵌套，不能相加。清单、扫描与写入工作区绑定仍随树规模增长。回环挂载的结果仅供参考。\n')


def lineage():
    samples = load('lineage.csv')
    assert len(samples) == 54
    print('## ReFS 独立导入\n')
    print('每格三轮，A 和 B 分别导入。总量按 Store 和缓存可见 LCN 的并集计算，未映射逻辑字节与文件系统元数据另计。时间为毫秒。\n')
    table(['每文件 B', '相同 %', '缓存', 'A 导入', 'B 导入', 'A/B 共享 MiB', '两树含缓存 MiB', '删除 A 并回收后含缓存 MiB', '清缓存后 MiB'])
    for size in sorted({int(r['size_b']) for r in samples}):
        for percent in (0, 50, 100):
            groups = [selected(samples, size_b=size, same_pct=percent, mode=m) for m in ('baseline', 'cache')]
            for group in groups:
                assert sorted(int(r['round']) for r in group) == [1, 2, 3]
                assert all(r['verification'] == 'full_sha256_and_store_integrity' and all(r[c] == '1' for c in ('pair_stable', 'after_store_gc_stable', 'final_stable')) for r in group)
                row(size, percent, group[0]['mode'], values(group, 'a_initialize_ms'), values(group, 'b_initialize_ms'),
                    *(values(group, c, 2**20) for c in ('pair_ab_overlap_lcn_b', 'pair_total_unique_lcn_b', 'after_store_gc_total_unique_lcn_b', 'final_total_unique_lcn_b')))
            assert len({(r['a_tree_sha256'], r['b_tree_sha256']) for g in groups for r in g}) == 1
    print('\n小于簇的 1,023 B 文件没有共享整簇。高重合的大文件可节省空间，但导入和缓存回收都要计成本。`lineage.csv` 保留每棵树的内容摘要、未映射字节及各次 GC 耗时。\n')


def splice():
    methods, states = load('splice.csv'), load('splice-states.csv')
    assert len(methods) == 448 and len(states) == 112
    checks = load('splice-checks.csv')
    assert len(checks) == 1 and checks[0]['Event'] == 'pass'
    for state in states:
        key = {k: state[k] for k in ('MiB', 'Round', 'Case', 'Generation')}
        subset = selected(methods, **key)
        arms = {r['Method']: r for r in subset}
        assert len(subset) == len(arms) == 4
        assert arms['FixedDelta']['Root'] == arms['FixedFull']['Root']
        assert arms['Flat']['Root'] == state['Sha256']
    print('## 分段摘要研究\n')
    print(f"四轮轮换。每个尺寸包含基线、五种独立编辑以及八次连续拼接。拒绝测试 {checks[0]['Rejected']} 项。只比较原型索引构建成本，重验、恢复与随机读计时另列。\n")
    table(['MiB', '操作', '方法', '重算载荷 MiB', '构建 ms', '索引 B'])
    for size in (100, 512):
        for case in ('E1', 'E2', 'E3', 'E4', 'E5'):
            for method in ('FixedDelta', 'Splice'):
                group = selected(methods, MiB=size, Case=case, Method=method)
                assert len(group) == 4
                row(size, case, method, values(group, 'PayloadBytes', 2**20), values(group, 'Build_Ms'), values(group, 'IndexBytes'))
    print('\n`Splice` 绑定片段顺序和长度。同一内容的不同编辑历史可能生成不同的根。页复用由内存原型统计，不能据此计算 ReFS 共享簇。Store v3 继续使用原有摘要格式。')


if __name__ == '__main__':
    print('# Starry 0.3.0 存储实验\n')
    snapshots()
    lineage()
    if (HERE / 'splice.csv').is_file():
        splice()
