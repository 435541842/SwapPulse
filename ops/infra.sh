#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
source ops/env.sh
for image in pg mq cache lb edge broker; do
  folder="$image"
  if [[ "$image" == cache ]]; then folder=redis; fi
  if [[ "${1:-}" == build ]] || ! docker image inspect "swappulse-v14-$image:local" >/dev/null 2>&1; then
    docker build -t "swappulse-v14-$image:local" "infra/$folder"
  fi
done
# 顺序建立三个数据机网络命名空间，减少冷启动时的地址重排。
for server in data1 data2 data3; do compose up -d "$server"; done
compose up -d mqtt1 mqtt2 mqtt3 server1 server2 server3
compose up -d etcd1 etcd2 etcd3
compose up -d pg1 pg2 pg3
compose up -d mq1 broker1 rc1 rc2 rc3 rc4 rc5 rc6
compose up -d mq2 mq3 broker2 broker3
