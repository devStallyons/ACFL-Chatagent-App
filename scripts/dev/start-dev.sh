#!/usr/bin/env bash
# Main process of the dev container: keeps it alive and starts the agent API with
# it, so that the web test client also works after a restart of the stack. When the
# service cannot start, the container stays usable; the reason is in /tmp/run-agent.log.
# It uses the last build of run-agent.sh; without one, for example on a new machine, it
# starts nothing.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."

(bash scripts/dev/wait-for-sql.sh 300 && exec bash scripts/dev/run-agent.sh --no-build) >/tmp/run-agent.log 2>&1 &
agent=$!

trap 'kill -TERM "$agent" 2>/dev/null; wait "$agent"; exit 0' TERM INT
while :; do
    sleep infinity &
    wait $!
done
