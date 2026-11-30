#!/usr/bin/env python3
# Checks the folder rules of Restructure-Plan.md §4.1 over the files git tracks or would track:
#   1. at most 6 subfolders per folder (dot-folders do not count);
#   2. a folder with subfolders holds only index files (README.md, build manifests, NuGet.config) and docs (*.md) of its own level;
#      LICENSE files and dotfiles (tool configuration) are allowed anywhere; the repository root also holds global.json.
#
#   common/build/check-structure.py            fail on any violation (make check)
#   common/build/check-structure.py --report   list violations, exit 0

import subprocess
import sys
from collections import defaultdict
from pathlib import Path, PurePosixPath

MAX_SUBFOLDERS = 6
INDEX_NAMES = {'Makefile', 'Directory.Build.props', 'Directory.Build.targets', 'NuGet.config'}
INDEX_SUFFIXES = {'.md', '.csproj', '.proj', '.targets', '.mk', '.slnf'}
ROOT_ONLY = {'global.json'}


def repo_root():
    return Path(subprocess.run(['git', 'rev-parse', '--show-toplevel'], check=True, capture_output=True,
                               text=True).stdout.strip())


def tracked_files(root):
    out = subprocess.run(['git', 'ls-files', '--cached', '--others', '--exclude-standard', '-z'], cwd=root, check=True,
                         capture_output=True, text=True).stdout
    return [PurePosixPath(p) for p in out.split('\0') if p and (root / p).exists()]


def hidden(path):
    return any(part.startswith('.') for part in path.parts[:-1])


def allowed_beside_subfolders(folder, name):
    if name in INDEX_NAMES or name == 'LICENSE' or name.startswith('.') or PurePosixPath(name).suffix in INDEX_SUFFIXES:
        return True
    return folder == PurePosixPath('.') and name in ROOT_ONLY


def violations(files):
    subfolders = defaultdict(set)
    loose = defaultdict(list)
    for f in files:
        if hidden(f):
            continue
        parents = [PurePosixPath('.')] + [PurePosixPath(*f.parts[:i]) for i in range(1, len(f.parts))]
        for parent, child in zip(parents, parents[1:]):
            subfolders[parent].add(child.name)
        loose[parents[-1]].append(f.name)
    found = []
    for folder in sorted(set(subfolders) | set(loose)):
        subs = subfolders.get(folder, set())
        if len(subs) > MAX_SUBFOLDERS:
            found.append(f'{folder}: {len(subs)} subfolders (max {MAX_SUBFOLDERS}): {", ".join(sorted(subs))}')
        if subs:
            stray = sorted(n for n in loose.get(folder, []) if not allowed_beside_subfolders(folder, n))
            if stray:
                shown = ', '.join(stray[:8]) + (f', … ({len(stray)} files)' if len(stray) > 8 else '')
                found.append(f'{folder}: files beside subfolders: {shown}')
    return found


def main():
    report = '--report' in sys.argv[1:]
    found = violations(tracked_files(repo_root()))
    for line in found:
        print(line)
    print(f'check-structure: {len(found)} violation(s)')
    return 0 if report or not found else 1


if __name__ == '__main__':
    sys.exit(main())
