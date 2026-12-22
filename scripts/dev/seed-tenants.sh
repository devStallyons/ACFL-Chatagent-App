#!/usr/bin/env bash
# Registers the two synthetic tenants colorfly_fake_a and colorfly_fake_b through
# colorfly-admin and writes .secrets/dev-tenants.json for the web test chat client
# (E03 3.8 and 7). Dev only.
#
#   docker compose exec -T dev bash scripts/dev/seed-tenants.sh
#
# Safe to run again. The agent shows a secret only once, so a tenant that is
# registered but has no entry in the file gets a new secret at once (grace 0).
# Other entries in the file are kept. Prints no password and no secret.
# Also makes ADMIN-T01 an administrator of the two tenants (files in .secrets/agent), and
# prepares them for the golden set eval/golden/synthetic-01: the id of their data and
# eval/identities.<id>.yaml, which git ignores (E14 7.2). It asks the model nothing.
#
# The test client lists exactly the tenants of .secrets/tenants.env (another file:
# COLORFLY_TENANTS_ENV), local or remote; see scripts/dev/tenants.env.example. Every other entry
# is removed from .secrets/dev-tenants.json. The two synthetic tenants are still registered for
# the evals, but are listed only with COLORFLY_SEED_SYNTHETIC=yes. Each tenant is registered once,
# with a connection test; a tenant that fails is reported, the others go on, and the
# script ends with exit code 1. Its database must already have the ai schema, views and
# read-only login (docker/sqlserver/ai/README.md).
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
file="$root/.secrets/dev-tenants.json"
tenants_env="${COLORFLY_TENANTS_ENV:-$root/.secrets/tenants.env}"
project="$root/src/Colorfly.Agent.Cli"
export COLORFLY_ADMIN="${COLORFLY_ADMIN:-seed-tenants}"

if [[ "${ASPNETCORE_ENVIRONMENT:-}" != Development || -z "${ConnectionStrings__FakeTenantAReader:-}" ]]; then
    echo "seed-tenants: run it in the dev container: docker compose exec -T dev bash scripts/dev/seed-tenants.sh" >&2
    exit 1
fi

umask 077
dotnet build "$project" --nologo -v quiet "-clp:ErrorsOnly;NoSummary" >&2
admin() { dotnet "$project/bin/Debug/net10.0/colorfly-admin.dll" "$@"; }

# The file exists with an empty list before the first seeding (compose service testclient-init).
content='{"tenants":[]}'
if [[ -s "$file" ]]; then
    if ! content="$(jq -ce 'select(.tenants | type == "array")' "$file" 2>/dev/null)"; then
        echo "seed-tenants: $file is not a tenants file; delete it and run again" >&2
        exit 1
    fi
fi

# Written in place and after every tenant: the file is mounted into the relay (a
# rename would leave it on the old file), and a new secret must not get lost.
# 0600: the relay runs as the same user as this container (uid 1654).
save() {
    content="$(jq -c --slurpfile entry <(printf '%s' "$1") \
        '.tenants = ([.tenants[] | select(.key != $entry[0].key)] + $entry | sort_by(.key))' <<<"$content")"
    jq . <<<"$content" >"$file"
    chmod 600 "$file" 2>/dev/null || true
}

# seed <key> <display name> <database> <login> <connection string with its password>
seed() {
    local key="$1" name="$2" database="$3" login="$4" connection="$5" id result password
    id="$(admin tenant list --output json | jq -r --arg db "$database" \
        '[.[] | select(.host == "sqlserver" and (.database | ascii_downcase) == $db)][0].identifier // empty')"

    if [[ -z "$id" ]]; then
        password="$(tr ';' '\n' <<<"$connection" | sed -n 's/^Password=//p')"
        result="$(printf '%s' "$password" | admin tenant add --name "$name" --host sqlserver --database "$database" \
            --username "$login" --encrypt Strict --password-stdin --output json)"
        echo "seed-tenants: registered $database as $(jq -r .identifier <<<"$result")"
        [[ "$show_synthetic" == yes ]] || return 0
    elif [[ "$show_synthetic" != yes ]]; then
        return
    elif jq -e --arg key "$key" --arg id "$id" \
        '.tenants | any(.key == $key and .identifier == $id and ((.secret // "") | test("^sk_[A-Za-z0-9_-]{43}$")))' <<<"$content" >/dev/null; then
        echo "seed-tenants: $database is registered as $id and its secret is in the file"
        return
    else
        result="$(admin tenant rotate-secret "$id" --grace-days 0 --output json)"
        echo "seed-tenants: $database is registered as $id; its secret was not in the file, so it has a new one"
    fi

    # The users of docker/sqlserver/init/02b_fixture_data.sql.
    save "$(jq -c --arg key "$key" --arg name "$name" '{
        key: $key, displayName: $name, identifier, secret,
        allowedIdentities: [
            ("SH-T01 SH", "BM-T01 BM", "ZM-T01 ZM", "ZSM-T01 ZSM", "ASM-T01 ASM", "ASM-T02 ASM", "ABM-T01 ABM", "SO-T01 SO",
             "TSE-T01 TSE", "TSE-T09 TSE", "MDD-T01 MDD", "SMD-T01 SMD", "DLR-T001 DEALER", "ADMIN-T01 ADMIN")
            | split(" ") | {userCode: .[0], role: .[1]}
        ]}' <<<"$result")"
}

# --- Tenants of $tenants_env -------------------------------------------------------------
# Lines TENANT_<KEY>_<FIELD>=value. KEY has letters and digits only, so it cannot run into
# a field name; its key in dev-tenants.json is KEY in lower case. No message quotes a value.
fields="NAME HOST PORT DATABASE USERNAME PASSWORD ENCRYPT HOST_NAME_IN_CERTIFICATE TRUST_SERVER_CERTIFICATE USERS SKIP_TEST SIGNIN_USERNAME SIGNIN_PASSWORD"
roles="SH BM ZM ZSM ASM ABM SO TSE MDD SMD DEALER ADMIN"
declare -A env_value=()
env_keys=()

read_tenants_env() {
    local line number=0 key field value
    while IFS= read -r line || [[ -n "$line" ]]; do
        number=$((number + 1))
        line="${line%$'\r'}"
        [[ "$line" =~ ^[[:space:]]*(#.*)?$ ]] && continue
        if [[ ! "$line" =~ ^TENANT_([A-Za-z0-9-]+)_([A-Z_]+)=(.*)$ ]]; then
            echo "seed-tenants: $tenants_env line $number is not TENANT_<KEY>_<FIELD>=value (KEY: letters, digits and -)" >&2
            return 1
        fi
        key="${BASH_REMATCH[1]^^}" field="${BASH_REMATCH[2]}" value="${BASH_REMATCH[3]}"
        if [[ " $fields " != *" $field "* ]]; then
            echo "seed-tenants: $tenants_env line $number: unknown field $field (known: $fields)" >&2
            return 1
        fi
        if [[ -v "env_value[$key.$field]" ]]; then
            echo "seed-tenants: $tenants_env line $number: TENANT_${key}_$field is set twice" >&2
            return 1
        fi
        # One pair of surrounding quotes is removed; nothing else is interpreted ($, \ and # are kept).
        if [[ ${#value} -ge 2 && ("${value:0:1}${value: -1}" == '""' || "${value:0:1}${value: -1}" == "''") ]]; then
            value="${value:1:${#value}-2}"
        fi
        env_value[$key.$field]="$value"
        [[ " ${env_keys[*]} " == *" $key "* ]] || env_keys+=("$key")
    done <"$tenants_env"
}

# users_json <KEY> <"CODE ROLE, CODE ROLE"> prints allowedIdentities as JSON.
users_json() {
    local key="$1" item code role extra out='[]'
    local -a items
    IFS=',' read -ra items <<<"$2"
    for item in "${items[@]}"; do
        read -r code role extra <<<"$item" || true
        [[ -z "$code" ]] && continue
        role="${role^^}"
        if [[ -z "$role" || -n "$extra" || " $roles " != *" $role "* ]]; then
            echo "seed-tenants: TENANT_${key}_USERS: write CODE ROLE pairs separated by commas; ROLE is one of $roles" >&2
            return 1
        fi
        out="$(jq -c --arg code "$code" --arg role "$role" '. + [{userCode: $code, role: $role}]' <<<"$out")" || return 1
    done
    printf '%s' "$out"
}

# seed_remote <KEY>. Called in a condition, so set -e is off here: every step is checked.
seed_remote() {
    local key="$1" json_key="${1,,}" name host port database certificate identities list id candidate result trust skip signin
    name="${env_value[$key.NAME]:-}" host="${env_value[$key.HOST]:-}" database="${env_value[$key.DATABASE]:-}"
    port="${env_value[$key.PORT]:-1433}" certificate="${env_value[$key.HOST_NAME_IN_CERTIFICATE]:-}"
    if [[ -z "$name" || -z "$host" || -z "$database" ]]; then
        echo "seed-tenants: tenant $key needs TENANT_${key}_NAME, _HOST and _DATABASE" >&2
        return 1
    fi
    if [[ ! "$port" =~ ^[0-9]{1,5}$ ]]; then
        echo "seed-tenants: TENANT_${key}_PORT must be a number" >&2
        return 1
    fi
    trust="$(yes_no "$key" TRUST_SERVER_CERTIFICATE)" || return 1
    skip="$(yes_no "$key" SKIP_TEST)" || return 1

    if [[ -v "env_value[$key.USERS]" ]]; then
        identities="$(users_json "$key" "${env_value[$key.USERS]}")" || return 1
    else # keep the users already in the file
        identities="$(jq -c --arg key "$json_key" '[.tenants[] | select(.key == $key) | .allowedIdentities // []][0] // []' <<<"$content")" || return 1
    fi

    # Registered already? The registry allows one tenant per host, port and database.
    list="$(admin tenant list --output json)" || return 1
    id=""
    for candidate in $(jq -r --arg host "${host,,}" --arg db "${database,,}" \
        '.[] | select((.host | ascii_downcase) == $host and (.database | ascii_downcase) == $db) | .identifier' <<<"$list"); do
        if [[ "$(admin tenant show "$candidate" --output json | jq -r .port)" == "$port" ]]; then
            id="$candidate"
        fi
    done

    if [[ -z "$id" ]]; then
        local -a options=(--name "$name" --host "$host" --port "$port" --database "$database"
            --username "${env_value[$key.USERNAME]:-}" --encrypt "${env_value[$key.ENCRYPT]:-Strict}")
        [[ -n "$certificate" ]] && options+=(--host-name-in-certificate "$certificate")
        [[ "$trust" == true ]] && options+=(--trust-server-certificate true)
        # Registered untested and therefore Disabled, e.g. while its ai views are missing; tenant enable tests it later.
        [[ "$skip" == true ]] && options+=(--skip-test)
        # The CLI checks the fields and tests the connection; its errors name the field or the check that failed.
        if ! result="$(printf '%s' "${env_value[$key.PASSWORD]:-}" | admin tenant add "${options[@]}" --password-stdin --output json)"; then
            echo "seed-tenants: tenant $key ($database on $host) was not registered; see the errors above" >&2
            return 1
        fi
        echo "seed-tenants: registered $database on $host as $(jq -r .identifier <<<"$result")"
    elif jq -e --arg key "$json_key" --arg id "$id" \
        '.tenants | any(.key == $key and .identifier == $id and ((.secret // "") | test("^sk_[A-Za-z0-9_-]{43}$")))' <<<"$content" >/dev/null; then
        result="$(jq -c --arg key "$json_key" '.tenants[] | select(.key == $key) | {identifier, secret}' <<<"$content")" || return 1
        echo "seed-tenants: $database on $host is registered as $id and its secret is in the file" \
            "(a changed password or login: colorfly-admin tenant update $id)"
    else
        result="$(admin tenant rotate-secret "$id" --grace-days 0 --output json)" || return 1
        echo "seed-tenants: $database on $host is registered as $id; its secret was not in the file, so it has a new one"
    fi

    if [[ "$(jq -r --arg id "$id" '.[] | select(.identifier == $id) | .status' <<<"$list")" == Disabled ]]; then
        echo "seed-tenants: $id is Disabled: colorfly-admin tenant enable $id" >&2
    fi
    [[ "$identities" == "[]" ]] && echo "seed-tenants: tenant $key has no TENANT_${key}_USERS, so nobody can use it in the test client" >&2
    # The test client signs users in against this database's TBL_USER_MAS (Development only), with the
    # SIGNIN_ login if one is given, otherwise with the agent's. A tenant in our own SQL Server (HOST sqlserver)
    # without a SIGNIN_ login signs in through TestClient__Login__Databases__<key> of compose.yaml instead.
    signin=null
    if [[ "${host,,}" != sqlserver || -n "${env_value[$key.SIGNIN_USERNAME]:-}" ]]; then
        signin="$(jq -cn --arg host "$host" --argjson port "$port" --arg database "$database" \
            --arg username "${env_value[$key.SIGNIN_USERNAME]:-${env_value[$key.USERNAME]:-}}" \
            --arg password "${env_value[$key.SIGNIN_PASSWORD]:-${env_value[$key.PASSWORD]:-}}" \
            --arg encrypt "${env_value[$key.ENCRYPT]:-Strict}" --argjson trust "$trust" \
            '{host: $host, port: $port, database: $database, username: $username, password: $password, encrypt: $encrypt, trustServerCertificate: $trust}')" || return 1
    fi
    save "$(jq -c --arg key "$json_key" --arg name "$name" --argjson users "$identities" --argjson signin "$signin" \
        '{key: $key, displayName: $name, identifier, secret, allowedIdentities: $users}
         + (if $signin == null then {} else {signIn: $signin} end)' <<<"$result")"
}

# yes_no <KEY> <FIELD> prints true or false; empty is no.
yes_no() {
    case "${env_value[$1.$2]:-no}" in
        yes | true) echo true ;;
        no | false) echo false ;;
        *)
            echo "seed-tenants: TENANT_$1_$2 must be yes or no" >&2
            return 1
            ;;
    esac
}

# A wrong line stops the script before any tenant is touched.
[[ -f "$tenants_env" ]] && read_tenants_env

show_synthetic="${COLORFLY_SEED_SYNTHETIC:-no}"
seed fake-a "Synthetic tenant A" colorfly_fake_a ai_reader_fake_a "$ConnectionStrings__FakeTenantAReader"
seed fake-b "Synthetic tenant B" colorfly_fake_b ai_reader_fake_b "$ConnectionStrings__FakeTenantBReader"

remote_failed=0
if [[ ${#env_keys[@]} -gt 0 ]]; then
    for key in "${env_keys[@]}"; do
        seed_remote "$key" || remote_failed=1
    done
fi

# The test client lists exactly the tenants of $tenants_env (and the synthetic ones when asked for): drop the rest.
listed="$(printf '%s\n' "${env_keys[@],,}" | jq -Rsc 'split("\n") | map(select(. != ""))')"
[[ "$show_synthetic" == yes ]] && listed="$(jq -c '. + ["fake-a", "fake-b"]' <<<"$listed")"
for dropped in $(jq -r --argjson listed "$listed" '.tenants[] | select(.key as $k | $listed | index($k) | not) | .key' <<<"$content"); do
    echo "seed-tenants: $dropped is not in $tenants_env, so the test client no longer lists it (it stays registered)"
done
content="$(jq -c --argjson listed "$listed" '.tenants |= map(select(.key as $k | $listed | index($k)))' <<<"$content")"
jq . <<<"$content" >"$file"
if [[ "$(jq '.tenants | length' <<<"$content")" -gt 10 ]]; then
    echo "seed-tenants: the test client reads at most 10 tenants; remove some from $tenants_env" >&2
fi

# The synthetic tenants, from the registry (the test client file may not list them).
synthetic_ids="$(admin tenant list --output json | jq -r '.[] | select(.host == "sqlserver"
    and ((.database | ascii_downcase) == "colorfly_fake_a" or (.database | ascii_downcase) == "colorfly_fake_b")) | .identifier')"

# ADMIN-T01 may be an administrator of these two tenants (DR-0234). The service reads each file of .secrets/agent as a
# setting; there is no default, so everywhere else nobody is an administrator until somebody sets it.
allow="$root/.secrets/agent/Colorfly__Security__Scope__AdminAllowList__"
for id in $synthetic_ids; do
    printf 'ADMIN-T01' >"$allow${id}__0"
    chmod 644 "$allow${id}__0" 2>/dev/null || true
done

# The data of docker/sqlserver/init ends on 2026-12-10; the questions are asked on the day after it.
snapshot=synthetic-2026-12-11
for id in $synthetic_ids; do
    if [[ "$(admin tenant show "$id" --output json | jq -r '.settings.evalSnapshotId // empty')" != "$snapshot" ]]; then
        admin tenant update "$id" --eval-snapshot "$snapshot" >/dev/null
        echo "seed-tenants: $id has the data $snapshot"
    fi
done
cat >"$root/eval/identities.$snapshot.yaml" <<YAML
# Made by scripts/dev/seed-tenants.sh. The users of the golden questions, by the names the set has for them.
snapshotId: $snapshot
identities:
  SH-REF-01: { userCode: SH-T01, role: SH }
  ZSM-REF-01: { userCode: ZSM-T01, role: ZSM }
  ASM-REF-01: { userCode: ASM-T01, role: ASM }
  SO-REF-01: { userCode: SO-T01, role: SO }
  TSE-REF-01: { userCode: TSE-T01, role: TSE }
  MDD-REF-01: { userCode: MDD-T01, role: MDD }
  DEALER-REF-01: { userCode: DLR-T001, role: DEALER }
  ADMIN-REF-01: { userCode: ADMIN-T01, role: ADMIN }
YAML

echo "seed-tenants: .secrets/dev-tenants.json and the administrators are up to date; restart the agent to use them"
if [[ "$remote_failed" != 0 ]]; then
    echo "seed-tenants: some tenants of $tenants_env were not registered (see above)" >&2
    exit 1
fi
