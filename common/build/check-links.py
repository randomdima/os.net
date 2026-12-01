#!/usr/bin/env python3
# Checks that every relative link in the repository's Markdown files names a file or folder that exists.
#
#   common/build/check-links.py            fail on a dangling link (dotnet build -t:TreeCheck)
#   common/build/check-links.py --report   list them, exit 0

import re
import subprocess
import sys
from pathlib import Path

LINK = re.compile(r'\]\(([^)\s]+)\)')
FENCE = re.compile(r'^\s*```')


def repo_root():
    return Path(subprocess.run(['git', 'rev-parse', '--show-toplevel'], check=True, capture_output=True,
                               text=True).stdout.strip())


def dangling(root):
    docs = subprocess.run(['git', 'ls-files', '--cached', '--others', '--exclude-standard', '*.md'], cwd=root,
                          check=True, capture_output=True, text=True).stdout.split()
    for name in docs:
        doc = root / name
        if not doc.exists():
            continue
        in_fence = False
        for number, line in enumerate(doc.read_text(errors='replace').splitlines(), 1):
            if FENCE.match(line):
                in_fence = not in_fence
            if in_fence:
                continue
            for target in LINK.findall(line):
                if re.match(r'^[a-z][a-z0-9+.-]*:', target) or target.startswith('#'):
                    continue
                path = target.split('#')[0]
                if path and not (doc.parent / path).exists():
                    yield f'{name}:{number}: {target}'


def main():
    report = '--report' in sys.argv[1:]
    found = list(dangling(repo_root()))
    for line in found:
        print(line)
    print(f'check-links: {len(found)} dangling link(s)')
    return 0 if report or not found else 1


if __name__ == '__main__':
    sys.exit(main())
