"""Recompute the Windows 0.3.0 scheduler gates from sanitized public CSVs."""
import csv
import math
from itertools import groupby
from pathlib import Path
from statistics import median

root = Path(__file__).resolve().parent


def data(name):
    with (root / (name + '.csv')).open(encoding='utf-8', newline='') as f:
        return list(csv.DictReader(f))


def col(rows, k):
    return [float(r[k]) for r in rows if r.get(k)]


def pct(values):
    assert len(values) >= 20
    return sorted(values)[math.ceil(len(values) * .95) - 1]


def summary(values):
    if len(values) < 3:
        return ', '.join(f'{v:.2f}' for v in values) or '—'
    text = f'{median(values):.2f} [{min(values):.2f}–{max(values):.2f}]'
    return text if len(values) < 20 else text + f' / {pct(values):.2f}'


def line(*cells):
    print('| ' + ' | '.join(map(str, cells)) + ' |')


def header(*cells):
    line(*cells)
    line(*(['---'] * len(cells)))


def by(rows, *keys):
    def key(r):
        return tuple(r[k] for k in keys)
    return {k: list(group) for k, group in groupby(sorted(rows, key=key), key=key)}


def matching(rows, **spec):
    return [r for r in rows if all(r.get(k) == str(v) for k, v in spec.items())]


runs = {r['run']: r for r in data('runs') if r['tier'] == 'formal'}
assert all(r['trace'] == 'False' and r['failed_rows'] == '0' and r['timeout_count'] == '0' and r['root_absent'] == 'True' for r in runs.values())
assert len({r['fixture_tree_sha256'] for r in runs.values()}) == 1
assert all(r['files'] == '10000' and r['size'] == '1024' and r['modify'] == '10' for r in runs.values())
clients, waves, checks = data('clients'), data('waves'), data('checks')
assert all(r['ok'] == '1' for r in clients + waves + [r for r in checks if r['run'] in runs])
assert all(r['verify_ok'] == '1' and r['reclaims_left'] == '0' for r in waves)
print('# Windows 调度与周转\n')
print('每个正式实例从独立 Store 开始，4、8、16 路依次运行，同组不同并发档之间保留自己的池。标号对应 `runs.csv`。每档 5 波，原混合负载按槽位等分归还与销毁。`direct` 为进程内并行任务；另两臂为独立 CLR 客户端进程。短读是 1 KiB 请求。正式计时关闭诊断。\n')
print('列出中位数 [最小–最大]，n ≥ 20 时另列 / 最近秩 P95，时间均为毫秒。三项周期逐笔合计 open、commit、close。波总吞吐按所有完成数除以活跃窗口总秒数，含第一波。波后另验完整 head 和池条目，客户端验证改动文件、隔离及首读，不声称每个客户端全树核验。\n')
header('组', '负载', '调度', '并发', '冷/池槽', '补池', '暖租/全部', '每波客户/s', '总客户/s', '首读', '三项周期', '进程墙钟')
reference = {}
for (run, profile, arm, k), group in sorted(by(waves, 'run', 'profile', 'arm', 'K').items(), key=lambda p: (int(p[0][0]), p[0][1], int(p[0][3]), p[0][2])):
    cfg = runs[run]
    assert sorted(int(r['wave']) for r in group) == [1, 2, 3, 4, 5]
    s = matching(clients, run=run, profile=profile, arm=arm, K=k)
    assert len(s) == 5 * int(k) and all(r['verify_ok'] == '1' for r in s)
    warm = sum(int(r['warm']) for r in s)
    assert warm == sum(int(r['pool_hits']) for r in group)
    assert sum(r['close_op'] == 'destroy' for r in s) == {'mix': len(s)//2, 'warm-return': 0, 'cold': len(s)}[profile]
    cold, pool, refill = cfg['cold_slots'], cfg['pool_slots'], cfg['refill'] == 'True'
    active = col(group, 'active_span_ms')
    rate = [1000 * int(k) / t for t in active]
    aggregate = 1000 * len(s) / sum(active)
    line(run, profile, arm, k, f'{cold}/{pool}', '开' if refill else '关', f'{warm}/{len(s)}', summary(rate), f'{aggregate:.3f}',
         *(summary(col(s, m)) for m in ['fr1_ms', 'cycle3_ms', 'process_wall_ms']))
    if profile == 'mix' and k == '16' and not refill and cold == '1' and pool == '2':
        reference[arm] = median(rate), aggregate, pct(col(s, 'fr1_ms'))
print('\n## 与同轮串行路径的判定\n')
a, b = reference['serial'], reference['parallel']
print(f'16 路、冷建 1 槽、池 2 槽、补池关闭。吞吐中位数比 {b[0]/a[0]:.3f}×，五波总率比 {b[1]/a[1]:.3f}×：三倍且总率不降的目标 **{"通过" if b[0]>=3*a[0] and b[1]>=a[1] else "未通过"}**。首读 P95 {a[2]:.2f} → {b[2]:.2f}，减半目标 **{"通过" if b[2]<=a[2]/2 else "未通过"}**。同轮基线为新版 serial，不是 0.2.0 二进制。\n')
print('## 全归还、资源和预热成本\n')
print('命中率只数正式租约。预热包括实际租借构建成本。总时长为整个 run，含初始化、所有档次、波后验证及清理；有些 run 还含混合负载。峰值工作集取进程计数器。\n')
header('组', '调度', '暖租', '命中率', '≥90%', '预热合计 ms', '波后排空合计 ms', '组墙钟 s', '峰值 MiB')
resources = data('resources')
for (run, arm), s in by(matching(clients, profile='warm-return'), 'run', 'arm').items():
    warm = sum(int(r['warm']) for r in s)
    warmup = matching(checks, run=run, arm=arm, profile='warm-return', operation='Preheat')
    sub = matching(waves, run=run, arm=arm, profile='warm-return')
    peak = col(matching(resources, run=run, arm=arm, profile='warm-return'), 'peak_ws_bytes')
    line(run, arm, f'{warm}/{len(s)}', f'{100*warm/len(s):.2f}%', '通过' if warm >= .9*len(s) else '未通过',
         f"{sum(col(warmup, 'preheat_ms')):.2f}", f"{sum(col(sub, 'drain_ms')):.2f}", f"{float(runs[run]['seconds']):.2f}", f'{max(peak)/2**20:.1f}' if peak else '—')
print('\n## 单客户长跑\n')
header('轮数', '暖租', '首轮', '后续周期', '后续墙钟', '末次活动/待回收/残留', '首/末十次私有 MiB 中位', '首/末十次句柄中位')
for (run,), s in by(data('soak'), 'run').items():
    assert len(s) == int(runs[run]['rounds']) and all(r['ok'] == '1' for r in s)
    end, = matching(checks, operation='SoakEnd', run=run)
    final = [end[k] for k in ('status_active', 'pending_after_drain', 'reclaims_left')]
    assert final == ['0'] * 3 and s[0]['warm'] == '0'
    stats = matching(resources, run=run, role='daemon')[1:]
    assert len(stats) == len(s)//10
    def trend(key, scale):
        x = col(stats, key)
        return f'{median(x[:10])/scale:.1f} / {median(x[-10:])/scale:.1f}'
    line(len(s), sum(int(r['warm']) for r in s), s[0]['cycle3_ms'], summary(col(s[1:], 'cycle3_ms')),
         summary(col(s[1:], 'process_wall_ms')), '/'.join(final), trend('private_bytes', 2**20), trend('handles', 1))
print('\n从冷启动开始，每十轮采样，表中趋势不含单列的第 1 轮资源点。100 轮只有十个周期采样，首尾窗口相同。统计没有发现持续单调增长，不能据此保证长期无泄漏。\n')
print('## 单独诊断：16 路，三波\n')
print('按 QPC 活跃窗口筛选，不含波后检查。`ReadFile` 含首读与隔离检查，不对应正式首读分位数。各耗时存在包含关系。磁盘队列是离散采样，不表示设备饱和百分比。\n')
header('调度', '请求', '结果', '次数', '准入等待', '冷建槽等待', '冷建', '执行', '磁盘队列峰值')
for (arm, verb, status), s in by(data('requests'), 'scheduler', 'verb', 'outcome').items():
    if verb in ('Fork', 'ReadFile', 'Checkpoint', 'Return'):
        line(arm, verb, status, len(s), *(summary(col(s, m)) for m in ('admission_wait_ms', 'cold_wait_ms', 'cold_ms', 'work_ms')), int(max(col(s, 'disk_queue'))))
print('\n中断、预热失败和诊断波分别列在 `attempts.csv`、`diagnostic-waves.csv` 与 `runs.csv`。原预热循环重复租回同一棵树；修正为同时持有不同租约再归还。`checks.csv` 中的原始 round 字段为零起始，`soak.csv` 和 `resources.csv` 用一开始的轮次。')

print('\n## 旧版二进制单独复测\n')
print('用归档中 SHA-256 匹配的 `fbb8036` CLR 可执行文件在同机重新运行，`src` 与 `6b037c8` 一致。旧驱动和新版按相同 10k 夹具、每客户十改、半归还半销毁、每波完整核验 head 和池条目。协议与附加能力查询有差异。版本分批运行，不能单独归因于调度器。\n')
prior = data('prior')
assert len(prior) == 155 and all(r['ok'] == '1' for r in prior)
header('旧版并发', '样本', '首波客户/s', '每波客户/s', '总客户/s', '首读', '三项周期', '进程墙钟')
for k in (4, 8, 16):
    client = matching(prior, operation='Sample', conc=k)
    wave = matching(prior, operation='ConcWave', conc=k)
    assert len(wave) == 5 and len(client) == k*5
    assert all(r['reclaims_left'] == r['pending_after_drain'] == '0' and r['verify_ok'] == '1' for r in wave)
    span = col(wave, 'active_span_ms')
    speed = [1000*k/d for d in span]
    agg = len(client)*1000/sum(span)
    line(k, len(client), f'{speed[0]:.3f}', summary(speed), f'{agg:.3f}', *(summary(col(client, field)) for field in ('fr1_ms', 'cycle3_ms', 'process_wall_ms')))
old = median(speed), agg, pct(col(client, 'fr1_ms'))
print(f'\n16 路旧版的每波吞吐中位为 {old[0]:.3f}，三倍门槛 {3*old[0]:.3f}。并行单冷建槽、两池槽下每波 {b[0]:.3f}，总率 {b[1]:.3f}，两项均未通过。首读 P95 从 {old[2]:.2f} 降至 {b[2]:.2f} ms，通过。\n')
print('## 保留代与锁文件趋势\n')
print('增加独立 1,000 轮采样。每 10 轮在操作计时外枚举 Store 私有目录，并做全树验证。每 100 轮另做租还验证。未主动清除历史。与主长跑分开统计。每段操作 n=100，资源与验证 n=10，CPU、内存和队列均为离散采样。\n')
audits, samples = data('trend'), data('trend-rounds')
assert len(audits) == 101 and len(samples) == 1000
assert all(r['ok'] == '1' for r in samples) and all(r['verify_ok'] == '1' for r in audits[1:])
assert len({r['head_sha256'] for r in audits[1:]}) == 1
assert all(r['status_active'] == r['status_pending'] == r['workspace_records'] == r['reclaim_directories'] == '0' for r in audits)
header('至第几轮', '代数', '锁标记', '工作集 MiB', '私有 MiB', '句柄', '三项周期 ms', '验 head ms')
for n in range(100, 1001, 100):
    chunk = audits[1+(n-100)//10:1+n//10]
    last = chunk[-1]
    line(n, last['generations'], last['leases'], *(summary([v / 2**20 for v in col(chunk, k)]) for k in ('ws_bytes', 'private_bytes')),
         summary(col(chunk, 'handles')), summary(col(samples[n-100:n], 'cycle3_ms')), summary(col(chunk, 'verify_head_ms')))
print('\n各采样点活动租约、工作区绑定文件、回收目录与待回收均为零，但磁盘条目随轮次增长。基线加 1,000 个私有检查点共 1,001 代。`AtomicFiles.Lock` 保留每个路径的 `.lease` 以保护跨进程互斥，最后一次采样有 1,009 个锁标记，包含额外的池校验租约。不能将活动租约归零解释为存储占用恒定。')
