#!/usr/bin/env python3
"""Compare x86/arm fnOS package payloads without installing or executing them."""

import argparse
import hashlib
from io import BytesIO
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import tarfile

ROOT = Path(__file__).resolve().parents[1]
DEV_IMAGE = '${MFP_IMAGE:-multifunplayer:local}'
LIMIT = 16 * 1024**2


def sha(data):
    return hashlib.sha256(data).hexdigest()


def inventory(raw):
    files, seen, total = {}, set(), 0
    with tarfile.open(fileobj=BytesIO(raw), mode='r:gz') as archive:
        for entry in archive:
            name = PurePosixPath(entry.name)
            if (name.is_absolute() or '..' in name.parts or str(name) == '.' or str(name) in seen
                    or (entry.mode & 0o7000) or not (entry.isfile() or entry.isdir())):
                raise ValueError(f'unsafe, duplicate or unrecognized archive member: {entry.name!r}')
            seen.add(str(name))
            if entry.isfile():
                total += entry.size
                if total > LIMIT:
                    raise ValueError('package exceeds unpacked audit budget')
                content = archive.extractfile(entry).read()
                if len(content) != entry.size:
                    raise ValueError('truncated package member')
                files[str(name)] = (entry.mode & 0o777, content)
            else:
                files[str(name)] = (entry.mode & 0o777, None)
    return files


def strip_platform(content, platform):
    lines = content.splitlines(keepends=True)
    items = [line for line in lines if re.match(rb'^[ \t]*platform[ \t]*=', line)]
    if len(items) != 1 or items[0].split(b'=', 1)[1].strip() != platform.encode():
        raise ValueError(f'expected one exact {platform} manifest platform entry')
    return b''.join(line for line in lines if line not in items)


def product(path, platform, image):
    if path.stat().st_size > LIMIT:
        raise ValueError('package exceeds compressed audit budget')
    raw = path.read_bytes()
    if path.with_name(path.name + '.sha256').read_text().split() != [sha(raw), path.name]:
        raise ValueError(f'{platform} FPK sidecar differs')
    outer = inventory(raw)
    manifest_mode, manifest = outer.pop('manifest')
    outer['manifest'] = (manifest_mode, strip_platform(manifest, platform))
    app_mode, app = outer.pop('app.tgz')
    inner = inventory(app)
    compose = inner['docker/docker-compose.yaml'][1]
    subprocess.run([str(ROOT / 'deploy/validate-fpk.sh'), str(path), platform, *([image] if image else [])],
                   check=True, capture_output=True, timeout=15)
    images = re.findall(rb'^[ \t]*image:[ \t]+([^\s]+)[ \t]*$', compose, re.M)
    if images != [(image or DEV_IMAGE).encode()]:
        raise ValueError(f'{platform} image reference is not the expected common deployment reference')
    return (outer, app_mode, inner), {
        'archiveSha256': sha(raw), 'appTgzSha256': sha(app), 'composeSha256': sha(compose),
        'platform': platform, 'deploymentImageReference': (image or DEV_IMAGE),
        'outerFileCountExcludingApp': sum(data is not None for _, data in outer.values()),
        'innerFileCount': sum(data is not None for _, data in inner.values())}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--x86', type=Path, required=True)
    p.add_argument('--arm', type=Path, required=True)
    p.add_argument('--image', help='expected common repository@sha256 digest; omit for development packages')
    p.add_argument('--output', type=Path, required=True)
    args = p.parse_args()
    report = {'scope': 'static FPK layout, permissions and payload parity; no registry resolution or NAS installation',
              'status': 'fail', 'nasExecuted': False, 'immutableImageReferencePresent': False}
    try:
        a, x86 = product(args.x86, 'x86', args.image)
        b, arm = product(args.arm, 'arm', args.image)
        if a != b:
            raise ValueError('outer file content/modes or inner payload differ beyond the manifest platform')
        report.update(status='pass', immutableImageReferencePresent=bool(args.image), platforms={'x86': x86, 'arm': arm})
    except (OSError, KeyError, ValueError, TypeError, AttributeError, subprocess.SubprocessError, tarfile.TarError) as exc:
        report['error'] = str(exc)
    args.output.write_text(json.dumps(report, indent=2) + '\n')
    print(f"{report['status']}: {args.output}")
    return int(report['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
