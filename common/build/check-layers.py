#!/usr/bin/env python3
# Checks the dependency rules of Restructure-Plan.md §4.1 (OS-Plan.md §3.14) over every project's ProjectReference
# and Compile Include items:
#   - a project never references a layer above its own (1-boot < 2-runtime < 3-system < 4-apps); errors;
#   - a slice references only its layer's common/, its own slice and lower layers; a project at the layer root (the
#     composition root) and the layer's test runner (common/tests) may reference any slice of its layer. Sibling-slice
#     references are warnings until the assembly splits of Restructure-Plan.md stage 5.
#
#   common/build/check-layers.py            fail on an upward reference (dotnet build -t:TreeCheck)
#   common/build/check-layers.py --report   list findings, exit 0

import re
import subprocess
import sys
from pathlib import Path

ITEM = re.compile(r'<(ProjectReference|Compile)\s+Include="([^"]+)"')


def repo_root():
    return Path(subprocess.run(['git', 'rev-parse', '--show-toplevel'], check=True, capture_output=True,
                               text=True).stdout.strip())


def layer_and_slice(root, path):
    """(layer number, slice name or None at the layer root), or None outside the layers."""
    try:
        parts = path.resolve().relative_to(root).parts
    except ValueError:
        return None
    match = re.fullmatch(r'([1-4])-[a-z]+', parts[0]) if parts else None
    if not match:
        return None
    return int(match.group(1)), (parts[1] if len(parts) > 2 else None)


def references(project):
    text = project.read_text()
    for kind, include in ITEM.findall(text):
        for item in include.split(';'):
            if '$(' in item or not item.strip():
                continue
            # A glob names its directory; that is enough to place it.
            target = item.strip().replace('\\', '/').split('*')[0]
            yield kind, item.strip(), (project.parent / target)


def findings(root):
    errors, warnings = [], []
    projects = subprocess.run(['git', 'ls-files', '--cached', '--others', '--exclude-standard', '*.csproj'], cwd=root,
                              check=True, capture_output=True, text=True).stdout.split()
    for name in projects:
        project = root / name
        own = layer_and_slice(root, project)
        if own is None:
            continue
        runner = name.split('/')[1:3] == ['common', 'tests']
        for kind, item, target in references(project):
            other = layer_and_slice(root, target)
            if other is None:
                continue
            line = f'{name}: {kind} {item}'
            if other[0] > own[0]:
                errors.append(f'{line}: layer {own[0]} references layer {other[0]}')
            elif other[0] == own[0] and own[1] is not None and not runner and other[1] not in (None, 'common', own[1]):
                warnings.append(f'{line}: slice {own[1]} references sibling slice {other[1]}')
    return errors, warnings


def main():
    report = '--report' in sys.argv[1:]
    errors, warnings = findings(repo_root())
    for line in errors:
        print('error:', line)
    for line in warnings:
        print('warning:', line)
    print(f'check-layers: {len(errors)} error(s), {len(warnings)} warning(s)')
    return 0 if report or not errors else 1


if __name__ == '__main__':
    sys.exit(main())
