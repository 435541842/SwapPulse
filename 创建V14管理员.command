#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
source ops/env.sh
echo "此命令只管理本地演示账号。输入已存在的账号会重置其密码和验证器。"
read -r -p "管理员账号（小写字母开头，3 至 40 个字符） " account
python3 ops/staff.py "$account" admin
read -r -p "请保存验证器设置，按回车退出。" _
