#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PY="$ROOT_DIR/.venv/bin/python3"
if [[ ! -x "$PY" ]]; then
    PY="$(command -v python3)"
fi

exec "$PY" "$ROOT_DIR/app/server.py" --open "$@"
