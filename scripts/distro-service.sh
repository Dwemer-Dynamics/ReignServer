#!/usr/bin/env bash
# DwemerDistro calls this hook as the application account.
set -euo pipefail
source_root=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
root="$source_root/runtime"
data="$source_root/data"
pidfile="$data/run/server.pid"
command=${1:?Supply a lifecycle operation}
[ "$(id -un)" = dwemer ] || { echo 'Run the Reign service as dwemer.' >&2; exit 1; }
install -d -m 700 "$data/run"
if [ "$command" != setup ]; then
    exec 8>"$data/run/service.lock"
    flock -w 30 8 || exit 75
fi

running() {
    [ -s "$pidfile" ] || return 1
    pid=$(cat "$pidfile")
    [[ "$pid" =~ ^[0-9]+$ ]] && [ "$pid" -gt 1 ] || return 1
    local executable
    executable=$(readlink -f "/proc/$pid/exe" 2>/dev/null) || return 1
    # current/ is a real copy; versions/* covers servers started from the older symlinked layout.
    case "$executable" in "$root"/current/ReignServer|"$root"/versions/*/ReignServer) return 0 ;; *) return 1 ;; esac
}

stop() {
    if running; then
        # setsid creates an owned session, so only this server and its worker group receive signals.
        [ "$(ps -o sid= -p "$pid" | tr -d ' ')" = "$pid" ] || { echo 'Reign process ownership mismatch.' >&2; exit 1; }
        kill -TERM -- "-$pid"
        # The server drains active campaign work before releasing its listener.
        for attempt in $(seq 1 120); do running || break; sleep 1; done
        if running; then echo 'Reign did not stop cleanly; files were not replaced.' >&2; exit 1; fi
    fi
    rm -f "$pidfile"
}

start() {
    running && return 0
    local executable="$root/current/ReignServer"
    [ -x "$executable" ] || { echo 'Reign runtime needs installation or repair.' >&2; exit 1; }
    install -d -m 700 "$data" "$data/logs" "${pidfile%/*}"
    # Do not attach to or kill an unmanaged process already using Reign's port.
    if ss -ltnH 'sport = :5101' | grep -q .; then echo 'Reign internal port 5101 is already in use.' >&2; return 1; fi
    local python_root="$root/venv" model_root="$root/models"
    if [ -f "$root/current/embedding-model.lock.json" ]; then
        local requirements="$root/current/services/vector-worker/requirements-linux.txt"
        [ -f "$requirements" ] || requirements="$root/current/VectorWorker/requirements-linux.txt"
        [ -f "$requirements" ] || { echo 'Reign worker requirements are missing.' >&2; return 1; }
        python_root="$root/venvs/$(sha256sum "$requirements" | cut -d ' ' -f 1)"
        model_root="$root/model-versions/$(sha256sum "$root/current/embedding-model.lock.json" | cut -d ' ' -f 1)"
        [ -f "$python_root/.complete" ] && [ -d "$model_root" ] || { echo 'Reign dependencies need preparation.' >&2; return 1; }
    fi
    env REIGN_DATA_ROOT="$data" REIGN_DB_NAME=reign \
        REIGN_VECTOR_PYTHON="$python_root/bin/python" REIGN_VECTOR_MODEL_DIR="$model_root" \
        sh -c 'umask 077; setsid "$1" --port 5101 --no-browser >> "$3/logs/server.log" 2>&1 < /dev/null & echo $! > "$2"' \
        sh "$executable" "$pidfile" "$data" 7<&- 8>&-
    for attempt in $(seq 1 45); do
        # Retained older builds lack schema fields; reported schema mismatches must fail activation.
        if curl -fsS --max-time 2 http://127.0.0.1:5101/health | python3 -c 'import json,sys; r=json.load(sys.stdin); version=r.get("databaseSchemaVersion"); legacy=not any(k in r for k in ("databaseSchemaVersion","requiredDatabaseSchemaVersion","databaseSchemaUpToDate")); schema_ok=legacy or (type(version) is int and version>0 and version==r.get("requiredDatabaseSchemaVersion") and r.get("databaseSchemaUpToDate") is True); ok=r.get("ok") and r.get("service")=="BannerlordReignServer" and r.get("protocolVersion")==1 and schema_ok; print("ReignServer database versioning check completed." if not legacy else "ReignServer uses an older build without database version reporting.") if ok else None; sys.exit(0 if ok else 1)' 2>/dev/null; then return 0; fi
        running || break
        sleep 1
    done
    echo "Reign startup failed. See $data/logs/server.log." >&2
    stop
    return 1
}

case "$command" in
    start) start ;;
    stop) stop ;;
    deactivate) stop; rm -rf -- "$root/current" "$root/current-version" ;;
    status) if running; then echo running; else echo stopped; fi ;;
    rollback-list) python3 "$source_root/scripts/reign_versions.py" list ;;
    setup)
        install -d "$root/versions"
        requirements="$source_root/services/vector-worker/requirements-linux.txt"
        scripts="$source_root/scripts"
        release="$source_root/release"
        python_root="$root/venvs/$(sha256sum "$requirements" | cut -d ' ' -f 1)"
        model_root="$root/model-versions/$(sha256sum "$release/embedding-model.lock.json" | cut -d ' ' -f 1)"
        # Dependencies are immutable per source lock, so a failed update cannot change the running worker.
        if [ ! -f "$python_root/.complete" ]; then
            [ -x "$python_root/bin/python" ] || python3 -m venv "$python_root"
            "$python_root/bin/python" -m pip install --disable-pip-version-check -r "$requirements"
            "$python_root/bin/python" -m pip check
            touch "$python_root/.complete"
        fi
        "$python_root/bin/python" "$scripts/Prepare-LinuxRuntime.py" --model-directory "$model_root"
        build_parent=$(mktemp -d /var/tmp/reign-build-XXXXXXXX)
        trap 'rm -rf -- "$build_parent"' EXIT
        candidate="$build_parent/publish"
        builder="$source_root/scripts/Build-Linux.py"
        [ -f "$builder" ] || builder="$source_root/ReignRelease/Build-Linux.py"
        python3 "$builder" --output "$candidate"
        bash "$0" activate "$candidate"
        ;;
    activate|rollback)
        if [ "$command" = rollback ]; then
            target=${2:?Supply a retained version ID}
            python3 "$source_root/scripts/reign_versions.py" check "$target"
            package="$root/versions/$target"
        else
            package=${2:?Supply an absolute validated Linux publish directory}
        fi
        executable=ReignServer
        [ "${package:0:1}" = / ] && [ -f "$package/$executable" ] && [ -f "$package/reign-linux-artifact.json" ] || exit 64
        python3 - "$package" <<'PY'
import hashlib,json,pathlib,sys
root=pathlib.Path(sys.argv[1]).resolve()
manifest=json.loads((root/'reign-linux-artifact.json').read_text())
if manifest.get('schema')!='reign-linux-artifact-v1' or manifest.get('protocolVersion')!=1:
    raise ValueError('Unsupported artifact manifest or protocol')
files=manifest.get('files', {})
# The vector worker writes __pycache__ into a runtime it has run from; it is never part of the artifact.
actual={p.relative_to(root).as_posix() for p in root.rglob('*') if p.is_file() and '__pycache__' not in p.relative_to(root).parts and p.relative_to(root).as_posix()!='reign-linux-artifact.json'}
if not files or set(files)!=actual or 'ReignServer' not in files:
    raise ValueError('Artifact file inventory mismatch')
if any(p.is_symlink() for p in root.rglob('*')):
    raise ValueError('Artifact symlinks are not supported')
for name,digest in manifest['files'].items():
    path=(root/name).resolve()
    if not path.is_relative_to(root) or hashlib.sha256(path.read_bytes()).hexdigest()!=digest:
        raise ValueError('Artifact checksum mismatch')
PY
        python3 "$source_root/scripts/reign_versions.py" record
        if [ "$command" = rollback ]; then
            version=$target
        else
            version=$(date -u +%Y%m%d%H%M%S)-$$
            install -d "$root/versions/$version"
            cp -a "$package/." "$root/versions/$version/"
        fi
        chmod +x "$root/versions/$version/$executable"
        # Windows reads current/ through \\wsl.localhost, which cannot follow WSL symlinks, so it is a real copy.
        old=$(cat "$root/current-version" 2>/dev/null || true)
        if [ -z "$old" ] && [ -L "$root/current" ]; then old=$(basename "$(readlink "$root/current")"); fi
        # Finish an interrupted swap; current.next and current.previous only ever hold copies or links.
        if [ ! -e "$root/current" ] && [ ! -L "$root/current" ] && { [ -e "$root/current.previous" ] || [ -L "$root/current.previous" ]; }; then
            mv -T "$root/current.previous" "$root/current"
        fi
        rm -rf -- "$root/current.next" "$root/current.previous"
        install -d "$root/current.next"
        cp -a "$root/versions/$version/." "$root/current.next/"
        was_running=0
        if running; then was_running=1; fi
        stop
        had_current=0
        if [ -e "$root/current" ] || [ -L "$root/current" ]; then mv -T "$root/current" "$root/current.previous"; had_current=1; fi
        mv -T "$root/current.next" "$root/current"
        printf '%s\n' "$version" > "$root/current-version.next"
        mv -f "$root/current-version.next" "$root/current-version"
        if ! start; then
            rm -rf -- "$root/current"
            if [ "$had_current" = 1 ]; then mv -T "$root/current.previous" "$root/current"; fi
            if [ -n "$old" ] && [ ! -L "$root/current" ]; then
                printf '%s\n' "$old" > "$root/current-version.next"
                mv -f "$root/current-version.next" "$root/current-version"
            else
                rm -f "$root/current-version"
            fi
            if [ "$had_current" = 1 ] && [ "$was_running" = 1 ]; then start; fi
            exit 1
        fi
        rm -rf -- "$root/current.previous"
        python3 "$source_root/scripts/reign_versions.py" record || echo 'Could not record rollback compatibility for this build.' >&2
        [ "$was_running" = 1 ] || stop
        echo 'Reign runtime activated and health checked; prior version retained.'
        ;;
    *) echo "Unknown service operation: $command" >&2; exit 64 ;;
esac
