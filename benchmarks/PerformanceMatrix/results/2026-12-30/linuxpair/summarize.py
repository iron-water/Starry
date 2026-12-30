#!/usr/bin/env python3
"""Print an independently reproducible Linux LayerPair report using only adjacent public CSVs."""
from __future__ import annotations

from collections import Counter
import csv
import math
from pathlib import Path
from statistics import median

ROOT = Path(__file__).resolve().parent
ARMS = ('lf', 'cold', 'snapshots', 'filewise')
PAIRS = (('snapshots', 'lf'), ('filewise', 'lf'), ('snapshots', 'filewise'), ('snapshots', 'cold'))
ROUNDS = (1, 2, 3)


def read(name):
    path = ROOT / name
    if path.is_symlink():
        raise SystemExit('Expected local regular CSV files.')
    with path.open(encoding='utf-8-sig', newline='') as f:
        return list(csv.DictReader(f))


def number(value):
    if value in (None, ''):
        return None
    value = float(value)
    if not math.isfinite(value) or value < 0:
        raise SystemExit('Invalid numeric evidence.')
    return value


def fmt(value):
    return '-' if value is None else format(value, '.6g')


def describe(values):
    # Preserve order for one or two observations; do not imply an estimated median.
    items = [n for n in values if n is not None]
    n = len(items)
    if n < 3:
        return f'n={n} raw=' + (', '.join(map(str, items)) or '-')
    text = f'n={n} {fmt(median(items))} [{fmt(min(items))}, {fmt(max(items))}]'
    if n >= 20:
        text += ' p95=' + fmt(sorted(items)[(95*n + 99)//100 - 1])
    return text


def table(header, rows):
    print('| ' + ' | '.join(header) + ' |')
    print('|' + '---|' * len(header))
    for row in rows:
        print('| ' + ' | '.join(str(v).replace('|', '&#124;') for v in row) + ' |')
    print()


def total(row, metric='total'):
    if not row or row['status'] != 'ok' or row['verified'] != '1':
        return None
    if row['case'] == 'Init':
        return number(row['operation_ms']) if metric == 'total' else None
    if row['case'] == 'FR1':
        return number(row['call_ms']) if metric == 'total' else None
    if metric in ('total', 'lifecycle', 'with_prep'):
        fields = ['open_ms', 'commit_ms', 'close_ms']
        if metric != 'lifecycle':
            fields.append('exec_ms')
        if metric == 'with_prep':
            fields.append('prep_ms')
        vals = [number(row[field]) for field in fields]
        return math.fsum(vals) if None not in vals else None
    return number(row[metric])


def ratio(a, b):
    return a / b if a and b else None


def report(attempt, rows, cycles, checks):
    print(f'## Attempt {attempt}')
    failed = [c for c in checks if c['status'] != 'ok']
    cases = list(dict.fromkeys((r['case'], r['size']) for r in rows))
    regular = [k for k in cases if k[0] not in ('Init', 'FR1')]
    imports = [k for k in cases if k[0] == 'Init']
    samples = {(int(r['round']), r['arm'], (r['case'], r['size'])): r for r in rows}
    w2 = {(int(c['round']), c['arm'], int(c['cycle'])): c for c in cycles}
    if len(samples) != len(rows) or len(w2) != len(cycles):
        raise SystemExit('Duplicate observations: refusing ambiguous pairing.')
    counts = Counter(row['status'] for row in rows)
    valid = len(regular) == 26 and len(imports) == 3 and len(cases) == 30 and counts == {'ok': 360} and \
        len(cycles) == 240 and all(c['status'] == 'ok' for c in cycles) and not failed and len(checks) == 49
    print('Status:', 'complete' if valid else 'incomplete: diagnostic only',
          f'| sample slots {len(rows)}/360 | W2 slots {len(cycles)}/240 | failed checks {len(failed)}/{len(checks)}')
    if failed:
        table(('Round (0=run)', 'Arm', 'Check', 'Status'),
              ((r['round'], r['arm'], r['check'], r['status']) for r in failed))
    print('### Coverage and observed routing')
    coverage = []
    for arm in ARMS:
        data = [r for r in rows if r['arm'] == arm]
        count = Counter(r['status'] for r in data)
        routes = lambda field, expected: sum(r[field] == expected for r in data)
        coverage.append([arm, count['ok'], count['timeout'], count['missing'],
                         sum(v for k, v in count.items() if k not in ('ok', 'timeout', 'missing')),
                         routes('baseline', 'sealed'), routes('workspace', 'snapshot'), routes('workspace', 'filewise'),
                         sum(int(r['sealed'] or 0) for r in data), sum(int(r['filewise'] or 0) for r in data)])
    table(('Arm', 'OK', 'Timeout', 'Missing', 'Other failures', 'Sealed bases', 'Snapshot forks',
           'Filewise forks', 'Sealed captures', 'Filewise captures'), coverage)
    bad = [(r['round'], r['arm'], r['case'], r['size'], r['status']) for r in rows if r['status'] != 'ok']
    if bad:
        print('### Non-passing samples (retained, no zero imputation)')
        table(('Round', 'Arm', 'Case', 'Size', 'Status'), bad)

    def times(case, arm, metric='total'):
        return [total(samples.get((rd, arm, case)), metric) for rd in ROUNDS]

    def ratios(case, pair, metric='total'):
        return [ratio(a, b) for a, b in zip(times(case, pair[0], metric), times(case, pair[1], metric))]

    print('### Per-item time in ms')
    table(('Case', 'Size', *ARMS), ((*case, *(describe(times(case, arm)) for arm in ARMS)) for case in cases))
    print('### Matched total ratios, numerator / denominator')
    table(('Case', 'Size', *('/'.join(p) for p in PAIRS)),
          ((*case, *(describe(ratios(case, pair)) for pair in PAIRS)) for case in cases))
    print('### Equal-weight geometric means')
    geo = []
    for name, keys, expected, metrics in [('workspace', regular, 26, ('total', 'lifecycle', 'with_prep')),
                                          ('init', imports, 3, ('total',))]:
        for metric in metrics:
            for pair in PAIRS:
                middle = []
                for case in keys:
                    data = ratios(case, pair, metric)
                    if all(v is not None and v > 0 for v in data):
                        middle.append(median(data))
                complete = len(middle) == len(keys) == expected
                g = math.exp(math.fsum(map(math.log, middle)) / expected) if complete else None
                geo.append([name, metric, '/'.join(pair), f'{len(middle)}/{expected}', fmt(g) if complete else 'incomplete'])
    table(('Population', 'Time', 'Ratio', 'Items with three pairs', 'Geometric mean'), geo)

    print('### W2 repeated commits (ms, by round)')
    by_round = []
    by_arm = {}
    for arm in ARMS:
        first, later = [], []
        for rd in ROUNDS:
            key = next((case for case in cases if case[0] == 'W2'), None)
            sample_ok = total(samples.get((rd, arm, key))) is not None
            values = [number(c['commit_ms']) if c and c['status'] == 'ok' else None
                      for c in (w2.get((rd, arm, n)) for n in range(1, 21))]
            complete = sample_ok and None not in values
            first.append(values[0] if complete else None)
            later.append(median(values[1:]) if complete else None)
            by_round.append([arm, rd, 'ok' if complete else 'partial (raw only)',
                             describe(values[:1]), describe(values[1:]), describe(values)])
        by_arm[arm] = (first, later)
    table(('Arm', 'Round', 'Status', 'Cycle 1', 'Cycles 2-20', 'All 20 (not independent rounds)'), by_round)
    print('### W2 across complete rounds only')
    combined = [[arm, *map(describe, by_arm[arm])] for arm in ARMS]
    for a, b in PAIRS:
        combined.append([a + '/' + b, *(describe(ratio(x, y) for x, y in zip(left, right))
                         for left, right in zip(by_arm[a], by_arm[b]))])
    table(('Arm or ratio', 'First commit', 'Within-round median of cycles 2-20'), combined)
    bad_cycles = [(r['arm'], r['round'], r['cycle'], r['status']) for r in cycles if r['status'] != 'ok']
    if bad_cycles:
        table(('Arm', 'Round', 'W2 cycle', 'Status'), bad_cycles)


def main():
    samples, cycles, checks = (read(name) for name in ('samples.csv', 'w2.csv', 'checks.csv'))
    print('# Linux btrfs LayerPair replay')
    print('Prior LF host and Windows Cold receipts, later Linux replay on the same input batch. '
          'Not interleaved across platforms. Attempts are not pooled.')
    print('Milliseconds: total = open + exec + commit + close. Lifecycle excludes exec. '
          'With-prep adds preparation to total. Drain is separate. Init = operation. FR1 = direct call only.')
    print('n < 3: observed values in round order. Otherwise median [min, max]. n >= 20: nearest-rank P95. '
          'Ratios > 1 mean a slower numerator. Match rounds first, take the median ratio per item, '
          'then the equal-weight geometric mean. Missing pairs suppress full means. FR1 is not pooled.')
    print('Failed cycles and attempts remain visible. Only validated samples enter ratios; '
          'partial W2 timings are diagnostic. Empty route fields are unobserved, not proof of fallback.\n')
    attempts = sorted({int(r['attempt']) for r in samples + cycles + checks})
    if not attempts:
        raise SystemExit('No attempts.')
    for attempt in attempts:
        report(attempt, *([r for r in table_rows if int(r['attempt']) == attempt] for table_rows in (samples, cycles, checks)))


if __name__ == '__main__':
    main()
