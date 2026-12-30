"""Fold alternating, matched Windows runs using only the adjacent CSVs."""
import csv
from collections import defaultdict
from pathlib import Path
from statistics import geometric_mean, median


def load(name):
    with Path(__file__).with_name(name + '.csv').open(encoding='utf-8', newline='') as f:
        return list(csv.DictReader(f))


def interval(values, places=2):
    return f'{median(values):.{places}f} [{min(values):.{places}f}–{max(values):.{places}f}]'


def time(row, metric):
    if metric == 'init':
        return float(row['operation_ms'])
    if metric == 'call':
        return float(row['call_ms'])
    fields = ['mount_ms', 'commit_ms', 'unmount_ms']
    if metric != 'lifecycle':
        fields.append('exec_ms')
    if metric == 'with_prep':
        fields.append('prep_ms')
    return sum(float(row[k]) for k in fields)


print('# Windows 新旧版配对\n')
print('0.2.0（`6b037c8`）与 0.3.0（`e13604b`）共用同一份已验证的输入和计划。每轮运行两个 Release 客户端，顺序为旧新、新旧、旧新。Windows ReFS，冷直连，Git Bash。与 Linux 对照分开采集。全部操作对照已核验的期望摘要。\n')
print('每个样本先合计阶段耗时，再对每项取三轮新/旧比值的中位数，同类等权几何平均。列值为中位数 [最小–最大]。FR1 与导入不进入 26 项工作区几何平均。\n')
print('| 项目 | 尺寸 | 指标 | 旧版 ms | 新版 ms | 新/旧 |')
print('|' + '---|' * 6)
ratios = defaultdict(list)
for file, expected in [('workspaces', 162), ('imports', 18)]:
    rows = load(file)
    assert len(rows) == expected
    groups = defaultdict(dict)
    for r in rows:
        assert r['verified'] == 'True'
        key = (r.get('case', 'init'), r.get('size', r.get('group')))
        n = int(r['round'])
        version = r['version']
        assert (int(r['order']) == 1) == ((n == 2) == (version == 'v030'))
        assert (version, n) not in groups[key]
        groups[key][version, n] = r
    for (name, size), group in groups.items():
        assert len(group) == 6
        for k in ('before', 'after', 'file_sha256', 'digest'):
            assert len({r.get(k) for r in group.values()}) == 1
        metrics = {'init': ['init'], 'FR1': ['call']}.get(name, ['total', 'lifecycle', 'with_prep'])
        for m in metrics:
            old, new = [[time(group[v, i], m) for i in (1, 2, 3)] for v in ('v020', 'v030')]
            rel = [b/a for a, b in zip(old, new)]
            ratios[m].append(median(rel))
            print(f'| {name} | {size} | {m} | {interval(old)} | {interval(new)} | {interval(rel, 4)} |')
print('\n## 等权耗时比\n')
for key, group in ratios.items():
    assert len(group) == {'init': 3, 'call': 1}.get(key, 26)
    print(f'- `{key}` 共 {len(group)} 项，0.3.0 ÷ 0.2.0 为 **{geometric_mean(group):.4f}**。')
print('\n此处没有预设统计显著性阈值。三轮只能说明本次样本，读者可以用同目录 CSV 核查离散程度。')
