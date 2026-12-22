#!/usr/bin/env bash
# Waits until SQL Server accepts a strict-TLS login as colorfly_migrator
# (devcontainer postStartCommand, before `db migrate`). Runs inside dev; reads
# server, database, login and password from ConnectionStrings__AgentDbMigrator
# and passes the password through SQLCMDPASSWORD. Prints no secret.
# Usage: bash scripts/dev/wait-for-sql.sh [timeout-seconds, default 120]
set -euo pipefail

timeout="${1:-120}"
cs=";${ConnectionStrings__AgentDbMigrator:?ConnectionStrings__AgentDbMigrator is not set};"
get() { local v="${cs#*;$1=}"; [[ "$v" == "$cs" ]] && return 1; printf '%s' "${v%%;*}"; }

server="$(get Server)"
database="$(get Database)"
login="$(get 'User ID')"
export SQLCMDPASSWORD
SQLCMDPASSWORD="$(get Password)"

deadline=$((SECONDS + timeout))
until /opt/mssql-tools18/bin/sqlcmd -S "$server" -d "$database" -U "$login" -N s -b -l 5 \
        -Q "SELECT 1" -o /dev/null 2>/dev/null; do
    if ((SECONDS >= deadline)); then
        echo "wait-for-sql: $login could not connect to $server/$database within ${timeout}s" >&2
        exit 1
    fi
    sleep 2
done
echo "wait-for-sql: $server/$database ready"
