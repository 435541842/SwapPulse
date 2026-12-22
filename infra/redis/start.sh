#!/bin/sh
# Redis 节点 ID、槽位和复制角色由 nodes.conf 持久化。保留文件让集群自行处理重启和主从互换。
set -eu
umask 077
cd /data
cat > /data/redis.conf <<EOF
bind 0.0.0.0
port $CACHE_PORT
cluster-allow-replica-migration no
requirepass $CACHE_PASSWORD
masterauth $CACHE_PASSWORD
cluster-enabled yes
cluster-config-file /data/nodes.conf
cluster-announce-hostname $CACHE_NODE
cluster-node-timeout 7000
cluster-require-full-coverage yes
maxmemory 64mb
maxmemory-policy allkeys-lru
save ""
EOF
chown redis:redis /data /data/redis.conf
exec docker-entrypoint.sh redis-server /data/redis.conf
