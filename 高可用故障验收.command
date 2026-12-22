#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
source ops/env.sh
echo "V14 演练会逐一停止并恢复 5 个节点，产生 5 批共 49,365 笔记录。请等到原速度恢复。"
python3 -u tests/ha.py postgres rabbit redis mqtt etcd
python3 -u tests/audit.py
