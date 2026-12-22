#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
compose run --rm --no-deps -T walinit
compose run --rm --no-deps -T pki
mkdir -p .run
compose run --rm --no-deps -T --entrypoint cat pki /keys/web/ca.crt >.run/ca.crt
openssl x509 -in .run/ca.crt -noout -dates
python3 ops/rotate.py
