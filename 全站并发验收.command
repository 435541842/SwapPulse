#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
echo "V14 9,873 站独立连接、重复投递、千站补传与三副本对账"
exec bash ops/pressure.sh bash -ec 'bash ops/manage.sh test --functional --outage --report reports/check.json; python3 -u tests/audit.py'
