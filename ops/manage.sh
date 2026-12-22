#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
url="http://127.0.0.1:5410"
action="${1:-start}"
# 停止V14 服务时保留命名卷，下一次启动继续使用原来的账本和待发记录。
if [[ "$action" == stop ]]; then
  if docker info >/dev/null 2>&1; then
    if [[ -f .run/ca.crt && -f .run/automation.key ]];then
      python3 ops/drain.py || echo "继续安全停机，不移除数据卷。"
    fi
    # 单组超时后继续停止其余服务，最后以实际运行的项目容器为准。
    stop_v14_group(){
      COMPOSE_FILE=compose.yaml compose stop --timeout "$@" || echo "有容器尚未退出，稍后复核。"
    }
    stop_v14_group 25 fleet0 fleet1 fleet2 fleet3
    stop_v14_group 15 idp crl access1 access2 edge1 edge2 edge3 ingress0 ingress1 worker0a worker0c worker1b worker1c board1 board2 board3
    stop_v14_group 35 backup pg1 pg2 pg3 mq1 mq2 mq3 broker1 broker2 broker3 rc1 rc2 rc3 rc4 rc5 rc6
    stop_v14_group 15 etcd1 etcd2 etcd3
    stop_v14_group 20 observer receiver mfront1 mfront2 tempo1 tempo2 loki1 loki2 alertmanager alertmanager2 otel1 otel2 prometheus prometheus2 grafana grafana2
    stop_v14_group 5 server1 server2 server3 mqtt1 mqtt2 mqtt3 data1 data2 data3
    running="$(COMPOSE_FILE=compose.yaml compose ps --services --status running)"
    if [[ -n "$running" ]];then
      COMPOSE_FILE=compose.yaml compose stop --timeout 30 || true
    fi
    left="$(docker ps -q --filter label=com.docker.compose.project=swappulse-v14)"
    if [[ -n "$left" ]];then echo "V14 仍有容器未停止，请检查服务状态。" >&2;exit 1;fi
  else
    echo "Docker 不可达，无法核实是否停止。" >&2;exit 1
  fi
  # 与旧版共享虚拟机，只停止本项目的容器。
  echo "V14 已停止，数据库、待发记录和消息卷已保留。"
  exit
fi
if [[ "$(uname)" == Darwin ]] && ! docker info >/dev/null 2>&1; then
  if [[ -f "$HOME/.colima/swappulse/colima.yaml" ]];then
    colima start swappulse --activate=false
  else
    colima start swappulse --activate=false --vm-type vz --cpus 4 --memory 6 --disk 16 --mount "$PWD"
  fi
fi
case "$action" in
 status) compose ps; exit;;
 test) shift; exec python3 tests/check.py "$@";;
 start|build) ;;
 *) echo "使用 start / stop / build / status / test"; exit 2;;
esac
# 用独立镜像传输应用文件，已有虚拟机无须重新挂载项目路径。
if [[ "$action" == build ]] || ! docker image inspect swappulse-v14:local >/dev/null 2>&1; then
  dotnet restore --locked-mode
  mkdir -p .run
  out="$(mktemp -d .run/publish.XXXXXX)"
  trap 'find "$out" -depth -delete' EXIT
  dotnet publish -c Release --no-restore -p:UseSharedCompilation=false -p:UseAppHost=false -o "$out"
  docker build -t swappulse-v14:local -f Dockerfile "$out"
fi
bash ops/pki.sh
compose up -d --no-deps idp crl
bash ops/infra.sh "$action"
bash ops/redis.sh
compose run --rm --no-deps -T board1 probe
compose up -d backup
compose up -d board1 board2 board3 ingress0 ingress1 worker0a worker0c worker1b worker1c
compose up -d edge1 edge2 edge3
compose up -d access1 access2
bash ops/stations.sh
# 先让全部独立长连接就绪，避免监控冷启动与 TLS 握手同时达到内存峰值。
bash ops/monitor.sh "$action"
bash ops/monitor.sh index
echo "等待换电大屏启动…"
# 这里只等待大屏生成快照。要做全站压测还需等 MQTT 订阅与四个消费者就绪。
for ((i=0; i<120; i++)); do
  if curl --noproxy '*' -fsS --max-time 2 "$url/health" >/dev/null 2>&1; then
    echo "$url  四组共 9,873 座模拟站。"
    if [[ "$(uname)" == Darwin && "$action" == start ]]; then open "$url"; fi
    exit
  fi
  sleep 1
done
echo "请查看下方服务状态"
compose ps
exit 1
