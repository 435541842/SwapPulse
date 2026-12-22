#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
source ops/env.sh
echo "需要已启动的 ha 监控配置。短暂停止主组的六个监控组件，验证备用监控链路，随后恢复。"
exec python3 -u tests/failover.py
