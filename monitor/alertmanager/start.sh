#!/bin/sh
set -eu
umask 077
printf '%s' "$HOOK_KEY" > /tmp/notify-key
unset HOOK_KEY
exec /bin/alertmanager "$@"
