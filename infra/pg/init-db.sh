#!/bin/sh
set -eu
# 仅首次引导时创建应用账户。密码从容器环境读取，业务进程不使用 postgres 超级用户。
psql -X -d postgres -U postgres -v ON_ERROR_STOP=1 <<'SQL'
\getenv app_password DB_PASSWORD
CREATE ROLE swaps LOGIN PASSWORD :'app_password';
CREATE DATABASE swaps OWNER swaps;
SQL
