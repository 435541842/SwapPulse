#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
source ops/env.sh
echo "仅针对正在运行的 V14。从主库所在机房开始依次模拟三机房各自掉电并恢复，每轮产生两批全站上报和正常流水。请勿并行发令。"
python3 -u tests/sites.py
python3 -u tests/audit.py
python3 tests/render.py
