#!/usr/bin/env python3
"""Catalogue retained Reign artifacts whose database compatibility was observed at startup."""
import hashlib
import json
import os
import pathlib
import pwd
import re
import shutil
import stat
import subprocess
import sys
import urllib.request

ROOT = pathlib.Path('/var/www/html/ReignServer/runtime')
ID = re.compile(r'[0-9]{14}-[0-9]+')


def database_version():
    account = ['runuser', '-u', 'postgres', '--'] if os.geteuid() == 0 else []
    result = subprocess.run([*account, 'psql', '-XAt', '-v', 'ON_ERROR_STOP=1',
        '-d', 'reign', '-c', "SELECT version FROM reign_meta.storage_version WHERE component='reign_postgresql';"],
        check=True, capture_output=True, text=True, timeout=10)
    return int(result.stdout.strip())


def artifact(version_id):
    if not ID.fullmatch(version_id):
        raise ValueError('Invalid retained version ID')
    path = ROOT / 'versions' / version_id
    if path.is_symlink() or not path.is_dir() or path.resolve().parent != (ROOT / 'versions').resolve():
        raise ValueError('Retained version is missing or redirected')
    return path


def record_current():
    """Bind a healthy running artifact's manifest to the schema version it actually supports."""
    current = ROOT / 'current'
    selected = ROOT / 'current-version'
    if selected.is_file():
        version_id = selected.read_text().strip()
        if not ID.fullmatch(version_id) or current.is_symlink() or not current.is_dir():
            return
        path = artifact(version_id)
        current_manifest = current / 'reign-linux-artifact.json'
        retained_manifest = path / 'reign-linux-artifact.json'
        if not current_manifest.is_file() or not retained_manifest.is_file() or current_manifest.read_bytes() != retained_manifest.read_bytes():
            return
    else:
        # Existing installations used a symlink before Windows-accessible current directories.
        path = current.resolve()
        if path.parent != (ROOT / 'versions').resolve() or not ID.fullmatch(path.name):
            return
    try:
        with urllib.request.urlopen('http://127.0.0.1:5101/health', timeout=2) as response:
            health = json.loads(response.read(16384))
        pidfile = pathlib.Path('/run/reignserver/server.pid') if os.geteuid() == 0 else ROOT.parent / 'data/run/server.pid'
        pid = int(pidfile.read_text())
        process_exe = pathlib.Path(f'/proc/{pid}/exe')
        if not any(candidate.is_file() and os.path.samefile(process_exe, candidate)
                   for candidate in (current / 'ReignServer',)) or health.get('processId') != pid:
            return
        schema = health.get('databaseSchemaVersion')
        if not (health.get('ok') is True and health.get('service') == 'BannerlordReignServer'
                and health.get('databaseName') == 'reign'
                and type(schema) is int and schema > 0 and schema == health.get('requiredDatabaseSchemaVersion')
                and health.get('databaseSchemaUpToDate') is True and schema == database_version()):
            return
    except (OSError, ValueError, subprocess.SubprocessError):
        return  # Stopped and pre-reporting builds cannot establish rollback compatibility.
    path = artifact(path.name)
    manifest = path / 'reign-linux-artifact.json'
    release = json.loads(manifest.read_text())
    metadata = dict(id=path.name, manifestSha256=hashlib.sha256(manifest.read_bytes()).hexdigest(),
        databaseName='reign', databaseSchemaVersion=schema, version=release.get('version', health.get('serverVersion', 'unknown')))
    destination = ROOT / 'rollback-metadata' / (path.name + '.json')
    temporary = destination.with_suffix('.tmp')
    temporary.write_text(json.dumps(metadata))
    temporary.replace(destination)


def compatible(version_id, schema):
    path = artifact(version_id)
    metadata = json.loads((ROOT / 'rollback-metadata' / (version_id + '.json')).read_text())
    digest = hashlib.sha256((path / 'reign-linux-artifact.json').read_bytes()).hexdigest()
    if metadata.get('id') != version_id or metadata.get('manifestSha256') != digest:
        raise ValueError('Retained artifact does not match its verified metadata')
    if metadata.get('databaseName') != 'reign' or metadata.get('databaseSchemaVersion') != schema:
        raise ValueError('Retained server is incompatible with the current database schema')
    return metadata


def retain(package, version_id):
    """Share only verified read-only libraries between retained distro builds."""
    if not ID.fullmatch(version_id):
        raise ValueError('Invalid runtime version')
    versions = ROOT / 'versions'
    destination = versions / version_id
    previous = (ROOT / 'current-version').read_text().strip() if (ROOT / 'current-version').is_file() else ''
    prior = versions / previous if ID.fullmatch(previous) else None
    files = json.loads((package / 'reign-linux-artifact.json').read_text())['files']

    def copy_library(src, dst):
        source = pathlib.Path(src)
        name = source.relative_to(package).as_posix()
        info = source.lstat()
        if not stat.S_ISREG(info.st_mode) or name not in files or info.st_size < 65536 or not name.endswith(('.dll', '.so')):
            return shutil.copy2(src, dst)
        mode = stat.S_IMODE(info.st_mode) & ~0o222
        if prior is not None:
            candidate = prior / name
            try:
                old = candidate.lstat()
                if (stat.S_ISREG(old.st_mode) and old.st_uid == os.geteuid()
                        and stat.S_IMODE(old.st_mode) == mode and old.st_size == info.st_size
                        and candidate.resolve() == candidate
                        and hashlib.sha256(candidate.read_bytes()).hexdigest() == files[name]):
                    os.link(candidate, dst, follow_symlinks=False)
                    return dst
            except OSError:
                pass  # Missing previous build or filesystem without hard links.
        shutil.copy2(src, dst)
        os.chmod(dst, mode)
        return dst

    # copytree creates an exclusive destination. Activation still copies to an independent current/.
    shutil.copytree(package, destination, copy_function=copy_library)


def main():
    if os.geteuid() and pwd.getpwuid(os.geteuid()).pw_name != 'dwemer':
        raise PermissionError('Use reignctl to manage retained builds')
    for path in (ROOT, ROOT / 'versions', ROOT / 'rollback-metadata'):
        if path.is_symlink():
            raise ValueError('Redirected runtime directories are not supported')
    (ROOT / 'rollback-metadata').mkdir(mode=0o700, exist_ok=True)
    action = sys.argv[1]
    if action == 'retain':
        retain(pathlib.Path(sys.argv[2]).resolve(), sys.argv[3])
        return
    if action == 'record':
        record_current()
        return
    schema = database_version()
    selected = ROOT / 'current-version'
    current = selected.read_text().strip() if selected.is_file() else (ROOT / 'current').resolve().name
    if not ID.fullmatch(current):
        raise ValueError('The active Reign version marker is invalid')
    if action == 'check':
        version_id = sys.argv[2]
        if version_id == current:
            raise ValueError('That retained build is already active')
        compatible(version_id, schema)
        return
    if action != 'list':
        raise ValueError('Unsupported retained-version operation')
    record_current()
    targets = []
    for path in sorted((ROOT / 'rollback-metadata').glob('*.json'), reverse=True):
        if path.stem == current:
            continue
        try:
            metadata = compatible(path.stem, schema)
            stamp = path.stem[:14]
            date = f'{stamp[:4]}-{stamp[4:6]}-{stamp[6:8]} {stamp[8:10]}:{stamp[10:12]} UTC'
            targets.append(dict(id=path.stem, version=metadata['version'], date=date,
                label=f"{metadata['version']} | {date} | Schema {schema} | {path.stem}"))
        except (OSError, ValueError, KeyError):
            continue
        if len(targets) == 50:
            break
    print(json.dumps(dict(current=current, targets=targets)))


if __name__ == '__main__':
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print('Reign rollback: ' + str(error), file=sys.stderr)
        sys.exit(1)
