#!/bin/bash
# 在项目根目录中加载。仅使用专用 Docker socket，避免影响已有 Docker 上下文。
export PATH="$HOME/.dotnet:/opt/homebrew/bin:/usr/local/bin:$PATH"
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
unset DOCKER_CONTEXT
if [[ "$(uname)" == Darwin ]]; then
    export DOCKER_HOST="unix://$HOME/.colima/swappulse/docker.sock"
fi
# 凭据仅在首次运行时生成，已初始化的数据卷后续仍需要同一份密码。
if [[ ! -e .env ]]; then
    (umask 077; for key in NODE_COOKIE ADMIN_PASSWORD MQ_PASSWORD DB_PASSWORD PG_ADMIN REPL_PASSWORD MQ_COOKIE CACHE_PASSWORD; do
        printf '%s=%s\n' "$key" "$(openssl rand -hex 20)"
    done > .env)
fi
if ! grep -q '^GRAFANA_PASSWORD=' .env; then
    (umask 077; printf 'GRAFANA_PASSWORD=%s\n' "$(openssl rand -hex 24)" >> .env)
fi
for key in HOOK_KEY INTERNAL_KEY; do
    if ! grep -q "^$key=" .env; then
        (umask 077; printf '%s=%s\n' "$key" "$(openssl rand -hex 24)" >>.env)
    fi
done
# 可通过 SWAP_MONITOR_MODE=ha 显式使用完整双副本配置。
if [[ -z "${SWAP_MONITOR_MODE:-}" && -f .run/monitor-mode ]];then
    SWAP_MONITOR_MODE=$(cat .run/monitor-mode)
fi
export SWAP_MONITOR_MODE="${SWAP_MONITOR_MODE:-local}"
case "$SWAP_MONITOR_MODE" in
  local) export COMPOSE_FILE=compose.yaml:compose.local.yaml;;
  ha) export COMPOSE_FILE=compose.yaml;;
  *) echo "unknown SWAP_MONITOR_MODE" >&2;exit 2;;
esac
compose() {
    if command -v docker-compose >/dev/null; then docker-compose -p swappulse-v14 "$@"; else docker compose -p swappulse-v14 "$@"; fi
}
