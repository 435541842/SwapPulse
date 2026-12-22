#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
source ops/env.sh
echo "验证 13 条规则，并短暂停用 V14 的 B 网关以检查告警和恢复。请在日常 1 倍速运行时单独执行。"
bash ops/test-rules.sh
python3 -u tests/notify.py
exec python3 -u tests/monitor.py
