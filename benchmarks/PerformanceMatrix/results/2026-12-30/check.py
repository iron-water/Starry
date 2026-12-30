"""Verify inventory and regenerate all reports off-tree using the published data."""
import hashlib
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent
MODULES = ('turn', 'read', 'versions', 'matrix', 'pair', 'linuxpair', 'big', 'mixed', 'storage')


def checked(condition, message):
    if not condition:
        raise SystemExit(message)


def files(root):
    result = {}
    for path in root.rglob('*'):
        if '__pycache__' in path.parts:
            continue
        checked(not path.is_symlink(), f'Unexpected symlink {path.name}')
        if path.is_file():
            result[path.relative_to(root).as_posix()] = path
    return result


def normalized(b):
    return b'\n'.join(line.rstrip(b' \t') for line in b.replace(b'\r\n', b'\n').split(b'\n')).rstrip(b'\n') + b'\n'


def main():
    inventory = files(ROOT)
    manifest = inventory.pop('SHA256SUMS').read_text(encoding='utf-8').splitlines()
    observed = [f'{hashlib.sha256(p.read_bytes()).hexdigest()}  {k}' for k, p in sorted(inventory.items())]
    checked(observed == manifest, 'File list or SHA-256 mismatch')
    print(f'PASS {len(observed)} checksums')
    with tempfile.TemporaryDirectory(prefix='starry-results-') as temp:
        for name in MODULES:
            src = ROOT / name
            dst = Path(temp) / name
            dst.mkdir()
            shutil.copyfile(src / 'summarize.py', dst / 'summarize.py')
            if (src / 'data').is_dir():
                shutil.copytree(src / 'data', dst / 'data')
            else:
                for item in src.glob('*.csv'):
                    shutil.copyfile(item, dst / item.name)
            proc = subprocess.run([sys.executable, '-I', '-B', '-X', 'utf8', 'summarize.py'], cwd=dst,
                                  stdout=subprocess.PIPE, check=True)
            if not (dst / 'README.md').exists():
                (dst / 'README.md').write_bytes(proc.stdout)
            expected, actual = files(src), files(dst)
            checked(expected.keys() == actual.keys(), f'{name} file list changed: {expected.keys() ^ actual.keys()}')
            for key in sorted(expected):
                checked(normalized(expected[key].read_bytes()) == normalized(actual[key].read_bytes()),
                        f'Unexpected result in {name}/{key}')
            print(f'PASS {name}')


if __name__ == '__main__':
    main()
