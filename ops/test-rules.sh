#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
docker run --rm -i --network none --entrypoint /bin/sh swappulse-v14-prometheus:local -ec '
  cat > /tmp/test.yaml
  promtool check config /etc/prometheus/config.yaml
  promtool check config /etc/prometheus/local.yaml
  promtool test rules /tmp/test.yaml' <tests/rules.yaml
