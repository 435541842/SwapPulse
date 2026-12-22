#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
mode="${1:-start}"
if [[ "$mode" == index ]];then
  # 映射文件不含配置、密码和其他项目的容器。重建容器后刷新一次。
  docker ps -a --no-trunc --filter label=com.docker.compose.project=swappulse-v14 --format '{{.ID}} {{.Label "com.docker.compose.service"}}' |
    compose exec -T observer sh -ec 'cat >/state/nodes.new && mv /state/nodes.new /state/nodes'
  exit
fi
for image in prometheus alertmanager tempo loki collector grafana router; do
  if [[ "$mode" == build ]] || ! docker image inspect "swappulse-v14-$image:local" >/dev/null 2>&1; then
    docker build -t "swappulse-v14-$image:local" "monitor/$image"
  fi
done
[[ "$mode" != images ]] || exit 0
compose run --rm --no-deps -T initvol
other=""
if [[ "$SWAP_MONITOR_MODE" == ha ]];then
    other="tempo2 loki2 otel2 grafana2"
else
    COMPOSE_FILE=compose.yaml compose stop -t 12 tempo2 loki2 otel2 grafana2
fi
compose up -d --no-deps observer receiver mfront1 mfront2 tempo1 loki1 alertmanager alertmanager2 otel1 prometheus prometheus2 grafana $other
mkdir -p .run
echo "$SWAP_MONITOR_MODE" >.run/monitor-mode
