"""Rebuild 21-state storage and timing tables from all six runs."""
import csv
import math
from pathlib import Path
from statistics import median


def read(name):
    with (Path(__file__).resolve().parent / 'data' / (name + '.csv')).open(encoding='utf-8', newline='') as f:
        return list(csv.DictReader(f))


def select(rows, **spec):
    return [r for r in rows if all(r[key] == value for key, value in spec.items())]


def stats(values, decimals=2):
    values = sorted(values)
    if len(values) < 3:
        return ', '.join(map(str, values)) or '—'
    result = f'{median(values):.{decimals}f} [{min(values):.{decimals}f}–{max(values):.{decimals}f}]'
    if len(values) >= 20:
        result += f' / {values[math.ceil(.95 * len(values)) - 1]:.{decimals}f}'
    return result


def line(*cells):
    print('| ' + ' | '.join(map(str, cells)) + ' |')


def header(*names):
    line(*names)
    line(*(['---'] * len(names)))


runs = sorted(read('runs'), key=lambda r: r['started_utc'])
assert [r['arm'] for r in runs] == ['store', 'compact', 'compact', 'store', 'store', 'compact']
assert len({r['plan_sha256'] for r in runs}) == 1
states, space, checks, cleanup = map(read, ['states', 'space', 'verify', 'cleanup'])
reference = {r['name']: r for r in read('reference_states')}
meta = {r['key']: r['value'] for r in read('reference_meta')}
assert len(reference) == 21 and sum(int(r['bytes']) for r in reference.values()) == int(meta['logical_bytes_all_states'])
assert all(r['status'] == 'ok' for r in states + space + checks)
print('# ReFS 混合树的 21 个状态\n')
print('基线 9,520 个文件，连续提交 10 代，再从第 10 代创建并修改 10 个分支。每轮先验证全部 21 态，再删除 10 个分支并回收，重新核验 11 态。三组交错，保留前两轮。\n')
header('轮次', '先后', '路径', '21 态摘要', 'GC 后摘要', '清理', '21 态可见 B', '逻辑/可见')
for index, r in enumerate(runs):
    key = r['run_id']
    assert r['status'] == 'ok' and r['cleanup_bad'] == r['root_entries_after'] == '0'
    assert r['work_absent'] == r['root_identity_matched'] == '1'
    assert len(select(cleanup, run_id=key, event='work-absent', verified_absent='1')) == 1
    for group, count in [('verify_all', 21), ('verify_all_after_gc', 11)]:
        subset = select(checks, run_id=key, kind=group)
        assert len(subset) == len({x['state'] for x in subset}) == count
        for item in subset:
            expect = reference[item['state']]
            if count == 11:
                assert expect['kind'] != 'branch'
            assert item['verified'] == '1' and item['tree_digest'] == expect['tree_digest']
            assert item['verified_files'] == expect['files'] and item['verified_bytes'] == expect['bytes']
    final, = select(space, run_id=key, stage='final')
    assert final['logical_bytes_states'] == meta['logical_bytes_all_states']
    line(index // 2 + 1, index % 2 + 1, r['arm'], '21/21', '11/11', '通过', final['physical_post_dedup_bytes'], final['dedup_ratio'])
print('\n## 空间随引用、修改和回收的变化\n')
print('单位为字节，三次中位数 [最小–最大]。可见占用按 LCN 并集算，含保留草稿。未映射字节与应用元数据单列，部分重叠，不能相加。没有测量文件系统内部元数据。\n')
header('路径', '阶段', '可见占用', '逻辑/可见', '无可见 LCN', '应用元数据')
for arm in ('store', 'compact'):
    for stage in ('init', 'gen10', 'branch_ref_b01', 'branch_mod_b01', 'final', 'after_branch_gc', 'after_branch_gc_with_drafts', 'after_branch_drafts_removed', 'after_all_drafts_removed'):
        group = select(space, arm=arm, stage=stage)
        if group:
            assert len(group) == 3
            assert all(r['verified'] == '1' and int(r['physical_post_dedup_bytes']) == int(r['unique_clusters'])*int(r['cluster_bytes']) for r in group)
            line(arm, stage, *(stats((float(r[k]) for r in group), d) for k, d in [('physical_post_dedup_bytes', 0), ('dedup_ratio', 3), ('inline_bytes', 0), ('metadata_bytes', 0)]))
print('\n## 计时\n')
print('每条原始操作的 duration_ms 单独统计。Store 包括排队与提交，Compact 包括编辑与发布。准备、固定、打开、读回和校验均有独立列。单位为毫秒。至少 20 个样本时额外给出最近秩 P95。\n')
header('路径', '阶段', '次数', '操作耗时', '读取文件树', '独立校验')
for arm in ('store', 'compact'):
    for stage in ('init', 'generation', 'branch_ref', 'branch_mod', 'gc', 'draft_cleanup'):
        group = select(states, arm=arm, kind=stage)
        if group:
            line(arm, stage, len(group), *(stats(float(r[k]) for r in group if r[k]) for k in ('duration_ms', 'read_ms', 'verify_ms')))
print('\n草稿的两次清理按存储阶段分开记录在 `data/states.csv` 与 `data/space.csv`。空间倍率只反映同血缘演进。不同来源的去重对照见 [独立导入](../storage/)。')
