#!/bin/bash
# 每个机房的数据机有一个 6379 主分片、一个 6380 跨机房副本。主机恢复后用正常主从切换归位，避免下次同时失去两个主分片。
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
ips="$(compose exec -T pg1 python3 -c 'import socket; print(" ".join(socket.gethostbyname(f"data{i}") for i in range(1,4)))')"
compose exec -T rc1 sh -se -- $ips <<'SH'
set -eu
query() { local host="$1" port="$2"; shift 2; redis-cli --raw -h "$host" -p "$port" "$@" | tr -d '\r'; }
for address in "$1" "$2" "$3"; do
  for port in 6379 6380; do
    retries=45
    until [ "$(query "$address" "$port" ping 2>/dev/null)" = PONG ]; do
      retries=$((retries-1)); [ "$retries" -gt 0 ] || exit 1; sleep 1
    done
  done
done
if query "$1" 6379 cluster info | grep -qx 'cluster_slots_assigned:0'; then
  for ip in "$1" "$2" "$3"; do
    for port in 6379 6380; do
      info=$(query "$ip" "$port" cluster info)
      echo "$info" | grep -qx 'cluster_known_nodes:1' && echo "$info" | grep -qx 'cluster_slots_assigned:0' || { echo "槽位已有数据，终止自动初始化";exit 1; }
    done
  done
  redis-cli --cluster create "$1:6379" "$2:6379" "$3:6379" --cluster-replicas 0 --cluster-yes
  for ip in "$1" "$2" "$3"; do query "$1" 6379 cluster meet "$ip" 6380; done
  place() {
    key=$(query "$1" 6379 cluster myid)
    for i in $(seq 1 60); do
      if query "$2" 6380 cluster nodes | grep -q "^$key .*master"; then
        query "$2" 6380 cluster replicate "$key" | grep -qx OK && return 0
      fi
      sleep 1
    done
    return 1
  }
  place "$1" "$2"; place "$2" "$3"; place "$3" "$1"
fi
# 虚拟机重启后 Docker 可能重排 IP。不能只看 cluster_state，noaddr 会使故障票不足。
# 只恢复当前 6 个已知 ID 的联系。发现陌生成员或丢卷时退出，禁止自动替换。
peers=""
for ip in "$1" "$2" "$3"; do
  for port in 6379 6380; do
    key=$(query "$ip" "$port" cluster myid)
    [ "${#key}" -eq 40 ] || exit 1
    peers="$peers $ip:$port:$key"
  done
done
mesh() {
  complete=1
  for src in $peers; do
    a=${src%%:*}; b=${src#*:}; b=${b%%:*}
    view=$(query "$a" "$b" cluster nodes)
    for dest in $peers; do
      ip2=${dest%%:*}; port2=${dest#*:}; port2=${port2%%:*}; id2=${dest##*:}
      line=$(echo "$view" | grep "^$id2 " || true)
      if [ -z "$line" ]; then
        complete=0
        continue
      fi
      case "$line" in
        "$id2 $ip2:$port2@"*) ;;
        *)
          complete=0
          if [ "$src" != "$dest" ];then query "$a" "$b" cluster meet "$ip2" "$port2" >/dev/null;fi
          ;;
      esac
      case "$line" in
        *noaddr*|*fail*|*disconnected*) complete=0;;
      esac
    done
    [ "$(echo "$view" | wc -l)" -eq 6 ] || complete=0
  done
  [ "$complete" = 1 ]
}
tries=0
until mesh; do
  tries=$((tries+1))
  [ "$tries" -lt 35 ] || { echo "Redis 地址未收敛，停止启动并保留全部卷";exit 1; }
  sleep 1
done
echo "Redis 六节点成员地址和连接状态一致"
# 只在所有副本追上且有主从连接时尝试归位，不强制接管，不清空数据。
for ip in "$1" "$2" "$3"; do
  applied=0
  for i in $(seq 1 100); do
    info=$(query "$ip" 6379 info replication)
    if query "$ip" 6379 cluster info | grep -qx 'cluster_state:ok'; then
      if echo "$info" | grep -qx 'role:master' && echo "$info" | grep -qx 'connected_slaves:1'; then break; fi
      if [ "$applied" = 0 ] && echo "$info" | grep -qx 'master_link_status:up'; then
        if query "$ip" 6379 cluster failover | grep -qx OK; then applied=1;fi
      fi
    fi
    sleep 1
  done
  [ "$i" -lt 100 ] || { echo "等待分片同步超时";exit 1; }
done
verify() {
  id=$(query "$1" 6379 cluster myid)
  query "$2" 6380 cluster nodes | grep 'myself' |grep -q " $id " || { echo "副本未位于预期主机，请检查集群";exit 1; }
}
verify "$1" "$2"; verify "$2" "$3";verify "$3" "$1"
echo "Redis 三组跨机复制已验证"
SH
