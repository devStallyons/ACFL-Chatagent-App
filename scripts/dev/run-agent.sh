#!/usr/bin/env bash
# Runs the agent API in the dev container and restarts it when the web test
# client asks for that, with the model chosen there. Development only.
# start-dev.sh runs it with the container. After a change of the code:
#   docker compose exec dev bash scripts/dev/run-agent.sh
# builds the service and lets the running script restart it with the new build.
# With --no-build it only starts what was built before.
#
# The relay of the test client writes "<id> <model>" into .local/dev-agent/request;
# this script answers in .local/dev-agent/state with "<id> <phase> <model>". The phase
# is starting, running, stopping or stopped. The state is written again every few
# seconds, so an old file means that this script does not run.
set -uo pipefail

workspace="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
control="$workspace/.local/dev-agent"
app="$workspace/.local/dev-agent-build" # outside the folder that the relay can see
log=/tmp/colorfly-agent-run.log
product=claude-opus-5-5

is_model() { [[ "$1" == "$product" || "$1" == claude-haiku-5-5 ]]; }

mkdir -p "$control"
if [[ "${1:-}" != --no-build ]]; then
    rm -rf "$app.partial" "$app.new"
    dotnet publish "$workspace/src/Colorfly.Agent.Api" -c Release -o "$app.partial" -v q --nologo || exit 1
    mv "$app.partial" "$app.new" # taken by the next start, never under a running service
elif [[ ! -f "$app/Colorfly.Agent.Api.dll" && ! -d "$app.new" ]]; then
    echo "run-agent: the service was not built yet; run scripts/dev/run-agent.sh without --no-build" >&2
    exit 1
fi

# The last choice counts, then COLORFLY_DEV_MODEL of .env, then the model of the product.
model="$(tr -d '\r\n' 2>/dev/null <"$control/model")" || model=""
is_model "$model" || model="${Agent__Llm__DevelopmentModel:-}"
is_model "$model" || model="$product"

exec 9>/tmp/colorfly-agent-run.lock
if ! flock -n 9; then
    [[ "${1:-}" != --no-build ]] || { echo "run-agent: already running" >&2; exit 1; }
    printf '%s %s\n' "$(cat /proc/sys/kernel/random/uuid)" "$model" >"$control/request.new" && mv -f "$control/request.new" "$control/request"
    echo "run-agent: built; the running service restarts with it"
    exit 0
fi

request=none
phase=stopped
pid=

report() {
    printf '%s %s %s\n' "$request" "$phase" "$model" >"$control/state.new" && mv -f "$control/state.new" "$control/state"
}

start() {
    phase=starting
    report
    if [[ -d "$app.new" ]]; then
        rm -rf "$app" && mv "$app.new" "$app"
    fi
    local development="$model"
    [[ "$model" == "$product" ]] && development=""
    # Local settings that must not be committed, e.g. real user codes of a restored tenant: KEY=VALUE lines in
    # .local/agent.env (git ignores .local). Read at every start, so a restart picks up a change.
    local settings=() line
    if [[ -f "$workspace/.local/agent.env" ]]; then
        while IFS= read -r line || [[ -n "$line" ]]; do
            line="${line%$'\r'}"
            [[ "$line" =~ ^[A-Za-z_][A-Za-z0-9_]*= ]] && settings+=("$line")
        done <"$workspace/.local/agent.env"
    fi
    (cd "$app" && exec env "${settings[@]}" Agent__Llm__DevelopmentModel="$development" dotnet Colorfly.Agent.Api.dll) >>"$log" 2>&1 9>&- &
    pid=$!
    echo "run-agent: started with $model, log in $log"
}

# Another model, without a new build: the running service switches without a restart, which would throw away what it has
# read, such as the checked days of the data (Development only, POST /development/model on the admin listener). The same
# model asks for a restart.
switch_model() {
    curl -fs -m 5 -o /dev/null -X POST -H 'Content-Type: application/json' \
        -d "{\"model\":\"$1\"}" http://localhost:8081/development/model
}

# The service finishes its runs first, for at most 25 s.
stop() {
    [[ -n "$pid" ]] || return 0
    phase=stopping
    kill -TERM "$pid" 2>/dev/null
    for ((i = 0; i < 40; i++)); do
        kill -0 "$pid" 2>/dev/null || break
        ((i % 5)) || report
        sleep 1
    done
    kill -KILL "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null
    pid=
    phase=stopped
}

trap 'stop; report; exit 0' TERM INT

# A request from before this start is not carried out again.
seen="$(tr -d '\r\n' 2>/dev/null <"$control/request")" || seen=""
start
for ((tick = 0; ; tick++)); do
    sleep 1
    line="$(tr -d '\r\n' 2>/dev/null <"$control/request")" || line="$seen"
    if [[ "$line" != "$seen" ]]; then
        seen="$line"
        read -r id wanted _ <<<"$line"
        if [[ "$id" =~ ^[0-9a-f-]{36}$ ]] && is_model "$wanted"; then
            request="$id"
            if [[ "$wanted" != "$model" && ! -d "$app.new" && "$phase" == running ]] && switch_model "$wanted"; then
                model="$wanted"
                printf '%s\n' "$model" >"$control/model"
                report
                echo "run-agent: switched to $model without a restart"
                continue
            fi
            stop
            model="$wanted"
            printf '%s\n' "$model" >"$control/model"
            start
            continue
        fi
        echo "run-agent: a request that cannot be read was ignored" >&2
    fi

    if [[ -n "$pid" ]] && ! kill -0 "$pid" 2>/dev/null; then
        wait "$pid"
        echo "run-agent: the service ended with exit code $?; see $log" >&2
        pid=
        phase=stopped
        report
    elif [[ "$phase" == starting ]] && curl -fs -m 2 -o /dev/null http://localhost:8080/health/ready; then
        phase=running
        report
    elif ((tick % 5 == 0)); then
        report
    fi
done
