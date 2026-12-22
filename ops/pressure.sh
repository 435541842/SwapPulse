#!/bin/bash
# 在小内存环境暂时让出监控资源，退出时只恢复原本运行的服务。
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
[[ $# -gt 0 ]] || exit 2
read -r total available < <(compose exec -T observer awk '/MemTotal:/ {t=$2} /MemAvailable:/ {a=$2} END{print int(t/1024),int(a/1024)}' /vm/meminfo)
echo "演示机内存共 ${total} MiB，可用 ${available} MiB"
if (( available >= 920 ));then exec "$@";fi
echo "可用内存不足 920 MiB。分批验收时保留主要指标采集、告警和收件器，暂停图表、日志及追踪。"
running="$(compose ps --status running --services)"
paused=()
for component in grafana grafana2 prometheus2 otel1 otel2 loki1 loki2 tempo1 tempo2; do
  if grep -Fxq "$component" <<<"$running";then paused+=("$component");fi
done
if [[ ${#paused[@]} -eq 0 ]];then exec "$@";fi
restore(){
  echo "恢复演练前的监控服务"
  compose start "${paused[@]}"
  bash ops/monitor.sh index
}
trap restore EXIT
trap 'exit 130' INT TERM
compose stop -t 18 "${paused[@]}"
"$@"
