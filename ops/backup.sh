#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
umask 077
case "${1:-}" in
  now) compose exec -T backup /usr/local/bin/backup once;;
  latest) compose exec -T backup cat /base/LATEST;;
  export)
    # 目标目录可选择独立主机的加密挂载。演示默认写到本机非交付目录。
    dir="${SWAP_BACKUP_DIR:-$PWD/.run/exports}"
    mkdir -p "$dir"
    name="$dir/swap14-$(date -u +%Y%m%dT%H%M%SZ).tar"
    base=$(compose exec -T backup cat /base/LATEST)
    [[ "$base" =~ ^[0-9]{8}T[0-9]{6}Z$ ]]
    compose exec -T backup tar -C / -cf - "base/$base" wal >"$name.part"
    tar -tf "$name.part" >/dev/null
    mv "$name.part" "$name"
    shasum -a 256 "$name" > "$name.sha256"
    echo "$name";;
  recover)
    [[ "$#" == 3 ]]
    compose run --rm -T --no-deps recovery recover "$2" "$3";;
  *) echo 'now | latest | export | recover <base> <UTC timestamp>  (SQL on stdin)' >&2;exit 2;;
esac
