"""Verify per-stage results and recompute the opt-in read policy gates. Uses only sibling CSVs."""
import csv
from pathlib import Path
from statistics import median


def rows(name):
    with Path(__file__).with_name(name).open(encoding='utf-8', newline='') as f:
        return list(csv.DictReader(f))


def interval(x):
    assert len(x) == 3
    return f'{median(x):.2f} [{min(x):.2f}–{max(x):.2f}]'


samples = rows('samples.csv')
assert all(r['work_and_root_absent'] == 'True' for r in rows('runs.csv'))
assert all(r['ok'] == '1' and r['quick'] == '0' for r in samples)
cells = [r for r in samples if r['stage'] == 'cell']
assert len(cells) == 54
print('# ReFS 批读：按新克隆身份首读\n')
print('每目录 100 文件，8 个克隆工作线程。C3 为 30 万 × 1 KiB，C5 为 10 万 × 8 KiB。混合树 6 万个文件，每百个中 60/30/9/1 个分别为 1/8/64/256 KiB。每轮按两臂轮换起点。未清除系统缓存。\n')
print('所有读法都把逐文件内容与独立生成的 SHA-256 比对，再核对全树摘要。随后另做一次全树结构、内容和时间戳验证。`sync` 是驱动直接使用 `File.OpenRead` 的基线。自适应选择 QD1 时仍执行库的逐路径链接和属性检查，两者不能当成同一函数。\n')
print('三轮中位数 [最小–最大]，单位秒。克隆加读和四阶段均逐次计算，不相加各列中位数。四阶段为克隆、读、二次验证和销毁，不含初次生成数据。\n')
print('| 夹具 | 策略 | 实际深度 | 克隆 | 首读全树 | 克隆加读 | 二次验证 | 销毁 | 四阶段 |')
print('|' + '---|' * 9)
results = {}
for grid in ('C3', 'C5', 'mixed'):
    grid_cells = [r for r in cells if r['grid'] == grid]
    assert len({r['tree_root_sha256'] for r in grid_cells}) == 1
    for arm in ('sync', 'qd8', 'qd16', 'qd32', 'qd64', 'adaptive'):
        group = sorted([r for r in grid_cells if r['arm'] == arm], key=lambda x: int(x['round']))
        assert [r['round'] for r in group] == ['1', '2', '3']
        for r in group:
            assert r['tree_root_sha256'] == r['expected_tree_root_sha256']
            assert r['files'] == r['verified_files'] == r['expected_files']
            assert r['total_bytes'] == r['verified_bytes'] == r['expected_bytes']
            assert int(r['cloned_bytes']) + int(r['copied_bytes']) == int(r['total_bytes'])
            assert abs(float(r['clone_plus_read_ms']) - float(r['clone_ms']) - float(r['read_ms'])) < .001
            phases = [x for x in samples if x['grid'] == grid and x['arm'] == arm and x['round'] == r['round']]
            assert len(phases) == 5 and all(float(x['ms']) >= 0 for x in phases)
            assert abs(sum(float(x['ms']) for x in phases if x['stage'] != 'cell') - float(r['cell_ms'])) < .001
            assert not any(int(x[k] or 0) for x in phases for k in ('mismatches', 'content_mismatches', 'length_mismatches', 'timestamp_mismatches', 'duplicate_callbacks', 'missing_callbacks'))
        depth = ','.join(sorted({r['plan_effective_concurrency'] or r['qd'] or '1' for r in group}))
        if arm == 'sync':
            depth = '同步'
        results[grid, arm] = [float(r['clone_plus_read_ms']) for r in group]
        cols = [interval([float(r[k])/1000 for r in group]) for k in ['clone_ms', 'read_ms', 'clone_plus_read_ms', 'verify_all_ms', 'delete_ms', 'cell_ms']]
        print('| ' + ' | '.join([grid, arm, depth, *cols]) + ' |')
print('\n## 自适应验收\n')
for grid, control in [('C3', 'sync'), ('C5', 'qd64')]:
    ratios = [a/b for a, b in zip(results[grid, 'adaptive'], results[grid, control])]
    marginal = median(results[grid, 'adaptive'])/median(results[grid, control])
    print(f'- {grid} 自适应 ÷ {control} 的逐轮配对比为 {interval([100*v for v in ratios])}%，两臂各取中位再相除为 {100*marginal:.2f}%。上限 105%，**{"通过" if median(ratios) <= 1.05 else "未通过"}**。')
print('\n固定深度路径继续可用。`runs.csv` 将两个小规模预检与正式 54 格分开。')
