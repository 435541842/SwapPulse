#!/bin/bash
# 只在四个站组均已停止时执行。原卷只读，临时副本保留 WAL 以便 SQLite 正常恢复。
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
active="$(compose ps --status running --services)"
if grep -Eq '^fleet[0-3]$' <<<"$active";then echo "请先停止四个模拟站组" >&2;exit 1;fi
mounts=()
for i in 0 1 2 3;do
  vol="swappulse-v14_edge$i"
  [[ "$(docker volume inspect --format '{{index .Labels "com.docker.compose.project"}}' "$vol")" == swappulse-v14 ]]
  mounts+=(--mount "type=volume,source=$vol,target=/station$i,readonly,volume-nocopy")
done
docker run --rm -i --pull never --read-only --network none --cap-drop ALL --security-opt=no-new-privileges --tmpfs /tmp:rw,noexec,nosuid,size=128m \
  "${mounts[@]}" --entrypoint python3 swappulse-v14-pg:local -B - <<'PY'
from pathlib import Path
import sqlite3,shutil,datetime,json
results=[]
for i in range(4):
    src=Path(f"/station{i}/outbox.db")
    dst=Path(f"/tmp/check{i}.db")
    shutil.copyfile(src,dst)
    for suffix in ("-wal","-journal"):
        if Path(str(src)+suffix).is_file():
            shutil.copyfile(str(src)+suffix,str(dst)+suffix)
    with sqlite3.connect(dst) as conn:
        check=conn.execute("PRAGMA quick_check").fetchone()[0]
        pending=conn.execute("SELECT count(*) FROM pending").fetchone()[0]
        staged=conn.execute("SELECT count(*) FROM staged").fetchone()[0]
    conn.close()
    results.append(dict(group=i,integrity=check,pending=pending,staged=staged))
ok=all(x["integrity"]=="ok" and x["pending"]==x["staged"]==0 for x in results)
print(json.dumps(dict(at=datetime.datetime.now(datetime.timezone.utc).isoformat(),groups=results,passed=ok),indent=2))
if not ok:raise SystemExit(1)
PY
