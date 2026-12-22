#!/bin/bash
# 分批建立 TLS 连接，控制首轮握手的 CPU 和内存峰值。每站一条独立长连接。
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
for group in 0 1 2 3;do
  compose up -d --no-deps "fleet$group"
  python3 -u - "$group" <<'PY'
import sys,time
sys.path.insert(0,"tests")
from check import get
i=int(sys.argv[1])
expected=[2500,2500,2500,2373][i]
for n in range(120):
    try:
        current=get("edge")
        nodes=current["nodes"]
        g=next((s for s in nodes if s["index"]==i),{})
        if n%5==0:print("fleet",i,g.get("connected",0),"of",expected,"; total",current["connected"])
        if g.get("connected")==expected and g["first"]==i*2500+1 and g["last"]==i*2500+expected:break
    except (ValueError,KeyError,OSError):pass
    time.sleep(2)
else:raise RuntimeError(f"fleet{i} connections incomplete")
PY
done
