<#
.SYNOPSIS
    Starry MIT 公理设计架构边界守卫（严格下三角矩阵检查）。

.DESCRIPTION
    以机械断言检查：
      1. app/lib 分层导入矩阵严格下三角（无上三角反向依赖、无模块间双向环）。
      2. 纯 Dart 核心层（core/model, format, vault, graph, study）不导入 package:flutter/。
      3. app/pubspec.yaml 声明的第三方/本地包必须在 lib/、test/ 中至少被导入一次。
#>
[CmdletBinding()]
param([string]$Root)

$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path }
$Root = (Resolve-Path $Root).Path

$py = @'
import pathlib, re, sys
from collections import defaultdict

root = pathlib.Path(sys.argv[1]).resolve()
app = root / 'app'
lib = app / 'lib'
errors = []

LAYER_RANK = {
    'core/model': 10,
    'core/format': 20,
    'core/vault': 21,
    'core/graph': 22,
    'core/study': 23,
    'core/graph_view': 25,
    'core/perf': 25,
    'ui': 30,
    'l10n': 30,
    'features/settings': 50,
    'features/notes': 51,
    'features/knowledge': 52,
    'root': 60,
}

ORTHOGONAL_FORBIDDEN = {
    'core/format': {'core/vault', 'core/graph', 'core/study'},
    'core/vault': {'core/graph', 'core/study'},
    'core/graph': {'core/format', 'core/study'},
    'core/study': {'core/graph'},
    'features/notes': {'features/knowledge'},
}

PURE_DART_BUCKETS = {
    'core/model', 'core/format', 'core/vault', 'core/graph', 'core/study',
}

def bucket_of(rel: str) -> str:
    parts = rel.split('/')
    if parts[0] in ('main.dart', 'app.dart'):
        return 'root'
    if parts[0] in ('ui', 'l10n'):
        return parts[0]
    if len(parts) >= 2:
        return f'{parts[0]}/{parts[1]}'
    return parts[0]

import_re = re.compile(r"""^\s*(?:import|export|part)\s+['"]([^'"]+)['"]""", re.MULTILINE)
dart_files = sorted(lib.rglob('*.dart'))
bucket_edges = defaultdict(set)
imported_packages = set()

for path in dart_files:
    rel = str(path.relative_to(lib)).replace('\\', '/')
    sb = bucket_of(rel)
    if sb not in LAYER_RANK:
        errors.append(f'[unknown-bucket] {rel} -> bucket "{sb}" 未登记在 LAYER_RANK')
        continue
    text = path.read_text(encoding='utf-8', errors='ignore')
    for m in import_re.finditer(text):
        uri = m.group(1)
        if uri.startswith('dart:'):
            continue
        if uri.startswith('package:'):
            pkg = uri[len('package:'):].split('/', 1)[0]
            imported_packages.add(pkg)
            if pkg == 'flutter' and sb in PURE_DART_BUCKETS:
                errors.append(f'[pure-dart] {rel} ({sb}) 不得导入 {uri}')
            if pkg != 'starry':
                continue
            target = (lib / uri[len('package:starry/'):]).resolve()
        else:
            target = (path.parent / uri).resolve()
        if not target.exists() or lib not in target.parents:
            continue
        trel = str(target.relative_to(lib)).replace('\\', '/')
        tb = bucket_of(trel)
        if sb == tb:
            continue
        bucket_edges[sb].add(tb)
        if tb not in LAYER_RANK:
            continue
        if LAYER_RANK[tb] > LAYER_RANK[sb]:
            errors.append(f'[upper-triangle] {rel} ({sb}:{LAYER_RANK[sb]}) -> {trel} ({tb}:{LAYER_RANK[tb]})')
        elif tb in ORTHOGONAL_FORBIDDEN.get(sb, set()):
            errors.append(f'[orthogonal] {rel} ({sb}) -> {trel} ({tb})')

for folder in ('test', 'integration_test'):
    d = app / folder
    if not d.exists():
        continue
    for path in d.rglob('*.dart'):
        text = path.read_text(encoding='utf-8', errors='ignore')
        for m in import_re.finditer(text):
            uri = m.group(1)
            if uri.startswith('package:'):
                imported_packages.add(uri[len('package:'):].split('/', 1)[0])

color = {}
def dfs(u, stack):
    color[u] = 1
    for v in sorted(bucket_edges.get(u, ())):
        if color.get(v) == 1:
            cyc = ' -> '.join(stack[stack.index(v):] + [v])
            errors.append(f'[bucket-cycle] {cyc}')
        elif color.get(v, 0) == 0:
            dfs(v, stack + [v])
    color[u] = 2

for b in sorted(LAYER_RANK):
    if color.get(b, 0) == 0:
        dfs(b, [b])

ignore_pkgs = {'flutter', 'flutter_localizations', 'flutter_test', 'integration_test', 'flutter_lints', 'test'}
pubspec = (app / 'pubspec.yaml').read_text(encoding='utf-8')
section = None
for line in pubspec.splitlines():
    if re.match(r'^(dependencies|dev_dependencies):\s*$', line):
        section = line.split(':')[0]
        continue
    if re.match(r'^[a-zA-Z_]', line):
        section = None
        continue
    if section:
        m = re.match(r'^  ([a-zA-Z0-9_]+):', line)
        if m:
            pkg = m.group(1)
            if pkg not in ignore_pkgs and pkg not in imported_packages:
                errors.append(f'[unused-dep] app/pubspec.yaml ({section}): "{pkg}" 在 lib/test 中无任何导入')

if errors:
    print(f'ARCHITECTURE GUARD FAILED ({len(errors)} issue(s)):')
    for e in errors:
        print('  -', e)
    sys.exit(1)

print(f'ARCHITECTURE GUARD OK: {len(dart_files)} Dart files, strict lower-triangular matrix, 0 cycles, 0 unused deps.')
'@

$py | python - $Root
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
