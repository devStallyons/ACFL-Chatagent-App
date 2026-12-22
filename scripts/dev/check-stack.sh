#!/usr/bin/env bash
# Dev stack check (AC-E01-02 plus strict TLS to SQL Server, AC-E01-03 fake
# tenants and optional dev backup restore).
# Runs on the host against the running compose project; every check runs and
# each failure is reported before the script exits non-zero.
# Section 7 re-runs sqlinit twice (once with a 1 KB junk .local/backups/colorfly_dev.bak,
# removed afterwards); it is skipped when that file already exists, and the
# junk-file run is skipped when colorfly_dev_tenant already exists.
# Never prints secret values: sqlcmd reads passwords from SQLCMDPASSWORD inside
# the dev container, `docker compose config` output is never echoed, and only
# sqlinit progress lines are shown from a sqlinit run.
# Usage: bash scripts/dev/check-stack.sh   (exit 0 = pass, 1 = fail)
set -uo pipefail
# Git Bash on Windows would rewrite container paths in docker arguments.
export MSYS_NO_PATHCONV=1

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

failures=0
fail() {
    echo "FAIL: $*" >&2
    failures=$((failures + 1))
}
pass() {
    echo "ok:   $*"
}

# --- 1. Service states (docker compose ps -a, includes exited one-shots) -------
declare -A state health exitcode
while IFS='|' read -r svc st hl ec; do
    [[ -z "$svc" ]] && continue
    state[$svc]="$st"
    health[$svc]="$hl"
    exitcode[$svc]="$ec"
done < <(docker compose ps -a --format '{{.Service}}|{{.State}}|{{.Health}}|{{.ExitCode}}')

for svc in certs sqlinit; do
    if [[ -z "${state[$svc]:-}" ]]; then
        fail "service '$svc' does not exist"
    elif [[ "${state[$svc]}" != "exited" || "${exitcode[$svc]}" != "0" ]]; then
        fail "service '$svc' is '${state[$svc]}' with exit code '${exitcode[$svc]}' (want exited 0)"
    else
        pass "$svc exited 0"
    fi
done

if [[ "${state[sqlserver]:-}" == "running" && "${health[sqlserver]:-}" == "healthy" ]]; then
    pass "sqlserver running and healthy"
else
    fail "sqlserver is '${state[sqlserver]:-missing}' / health '${health[sqlserver]:-none}' (want running, healthy)"
fi

for svc in dev mailpit aspire-dashboard; do
    if [[ "${state[$svc]:-}" == "running" ]]; then
        pass "$svc running"
    else
        fail "service '$svc' is '${state[$svc]:-missing}' (want running)"
    fi
done

# --- 2. Published ports bound to 127.0.0.1 only (BR-OPS-E01-17) -------------
# Same data as `docker compose ps --format json` (.Publishers[].URL), read with
# a Go template so the host needs no jq.
port_count=0
while read -r svc url published target; do
    [[ -z "$svc" || "$published" == "0" ]] && continue
    port_count=$((port_count + 1))
    if [[ "$url" != "127.0.0.1" ]]; then
        fail "$svc publishes $target on '$url:$published' (want 127.0.0.1)"
    fi
done < <(docker compose ps --format '{{$s := .Service}}{{range .Publishers}}{{$s}} {{.URL}} {{.PublishedPort}} {{.TargetPort}}{{println}}{{end}}')
if ((port_count == 0)); then
    fail "no published ports found"
else
    pass "$port_count published port(s), all on 127.0.0.1"
fi

# --- 3. SQL Server loaded the dev-CA certificate and TLS 1.2 only ----------
sql_log="$(docker compose logs --no-log-prefix sqlserver 2>/dev/null)"
cert_line="$(grep 'successfully loaded for encryption' <<<"$sql_log" | tail -n 1)"
if [[ -z "$cert_line" ]]; then
    fail "sqlserver log has no 'loaded for encryption' line"
elif [[ "$cert_line" == *self-generated* ]]; then
    fail "sqlserver uses its self-generated certificate, not .secrets/sqlserver"
else
    pass "sqlserver loaded the configured TLS certificate"
fi
tls_line="$(grep 'Allowed TLS protocol versions' <<<"$sql_log" | tail -n 1)"
if [[ "$tls_line" == *"versions are ['1.2']"* ]]; then
    pass "sqlserver allows TLS 1.2 only"
else
    fail "sqlserver TLS protocol versions are not ['1.2'] (mssql.conf not applied?)"
fi

# --- 4. Connection strings in dev: strict TLS everywhere ---------------------
cs_names=(ConnectionStrings__AgentDb ConnectionStrings__AgentDbMigrator
          ConnectionStrings__FakeTenantAReader ConnectionStrings__FakeTenantBReader
          ConnectionStrings__FakeTenantAWriter)
for name in "${cs_names[@]}"; do
    if docker compose exec -T -e CS_NAME="$name" dev bash -c '
        cs="${!CS_NAME:-}"
        [[ "$cs" == Server=sqlserver,1433\;* && "$cs" == *";Encrypt=Strict;TrustServerCertificate=false"* ]] \
            && [[ "$cs" != *TrustServerCertificate=true* && "$cs" != *TrustServerCertificate=True* ]]' >/dev/null 2>&1; then
        pass "$name is set with Encrypt=Strict;TrustServerCertificate=false"
    else
        fail "$name in dev is missing or not 'Server=sqlserver,1433;…;Encrypt=Strict;TrustServerCertificate=false'"
    fi
done

# --- 5. Strict TLS (TDS 8.0, no -C) from dev with the dev CA -----------------
# dev_sql <connection-string var> <cert dir> <query>: runs sqlcmd in dev with
# server, database, login and password taken from the composed connection string.
dev_sql() {
    docker compose exec -T -e CS_NAME="$1" -e CERT_DIR="$2" -e QUERY="$3" dev bash -c '
        cs=";${!CS_NAME:-};"
        get() { local v="${cs#*;$1=}"; [[ "$v" == "$cs" ]] && return 1; printf "%s" "${v%%;*}"; }
        SSL_CERT_DIR="$CERT_DIR" SQLCMDPASSWORD="$(get Password)" \
            /opt/mssql-tools18/bin/sqlcmd -S "$(get Server)" -d "$(get Database)" -U "$(get "User ID")" \
            -N s -b -h -1 -W -l 15 -Q "SET NOCOUNT ON; $QUERY"' 2>&1
}

dev_cert_dir="$(docker compose exec -T dev bash -c 'printf "%s" "${SSL_CERT_DIR:-}"' 2>/dev/null)"
if [[ "$dev_cert_dir" == "/etc/ssl/certs:/run/colorfly-ca" ]]; then
    pass "dev SSL_CERT_DIR=/etc/ssl/certs:/run/colorfly-ca"
else
    fail "dev SSL_CERT_DIR is '$dev_cert_dir' (want /etc/ssl/certs:/run/colorfly-ca)"
fi

out="$(dev_sql ConnectionStrings__AgentDbMigrator "$dev_cert_dir" \
    "SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id=@@SPID")"
if [[ "$(tr -d '\r' <<<"$out" | head -n 1)" == "TRUE" ]]; then
    pass "colorfly_migrator connects with strict TLS (encrypt_option TRUE)"
else
    fail "colorfly_migrator strict-TLS query did not print TRUE: $(head -n 3 <<<"$out")"
fi

out="$(dev_sql ConnectionStrings__AgentDbMigrator "$dev_cert_dir" \
    "SELECT CONCAT(DB_NAME(), ',', IS_ROLEMEMBER('db_owner'), ',', IS_SRVROLEMEMBER('dbcreator'))")"
if [[ "$(tr -d '\r' <<<"$out" | head -n 1)" == "colorfly_agent,1,1" ]]; then
    pass "colorfly_migrator is db_owner on colorfly_agent and dbcreator"
else
    fail "colorfly_migrator rights: want 'colorfly_agent,1,1', got: $(head -n 3 <<<"$out")"
fi

out="$(dev_sql ConnectionStrings__AgentDb "$dev_cert_dir" \
    "SELECT CONCAT(DB_NAME(), ',', SUSER_SNAME(), ',', IS_ROLEMEMBER('db_owner'))")"
if [[ "$(tr -d '\r' <<<"$out" | head -n 1)" == "colorfly_agent,colorfly_app,0" ]]; then
    pass "colorfly_app connects to colorfly_agent with strict TLS, not db_owner"
else
    fail "colorfly_app check: want 'colorfly_agent,colorfly_app,0', got: $(head -n 3 <<<"$out")"
fi

# Negative: without the dev CA the strict handshake must be rejected.
if out="$(dev_sql ConnectionStrings__AgentDbMigrator /etc/ssl/certs "SELECT 1")"; then
    fail "strict TLS succeeded without the dev CA (certificate not verified?)"
elif [[ "$out" == *"certificate verify failed"* ]]; then
    pass "strict TLS without the dev CA is rejected (certificate verify failed)"
else
    fail "strict TLS without the dev CA failed for another reason: $(head -n 3 <<<"$out")"
fi

# --- 6. Compose files parse; a missing secret names itself (Review Focus 5) ----
if docker compose config -q >/dev/null 2>&1; then
    pass "docker compose config parses"
else
    fail "docker compose config does not parse"
fi
if docker compose --profile runtime config -q >/dev/null 2>&1; then
    pass "docker compose --profile runtime config parses"
else
    fail "docker compose --profile runtime config does not parse"
fi

# compose reads .env by itself, so unsetting the shell variable is not enough:
# point --env-file at a private copy of .env without that one line.
mkdir -p .local
tmp_env="$(umask 077 && mktemp .local/check-stack.env.XXXXXX)"
trap 'rm -f "$tmp_env"' EXIT
chmod 600 "$tmp_env"
if [[ -f .env ]]; then
    grep -v '^COLORFLY_DEV_SQL_APP_PASSWORD=' .env >"$tmp_env" || true
fi
if out="$(env -u COLORFLY_DEV_SQL_APP_PASSWORD docker compose --env-file "$tmp_env" config -q 2>&1)"; then
    fail "docker compose config succeeded without COLORFLY_DEV_SQL_APP_PASSWORD"
elif [[ "$out" == *COLORFLY_DEV_SQL_APP_PASSWORD* ]]; then
    pass "missing COLORFLY_DEV_SQL_APP_PASSWORD fails compose config and is named"
else
    fail "compose config failed without naming COLORFLY_DEV_SQL_APP_PASSWORD"
fi
rm -f "$tmp_env"

# --- 7. Fake tenants: sqlinit re-run is idempotent; dev backup restore is optional
# Row counts of the 15 portal-shaped tables in both fake tenants, read as the
# migrator (db_datareader there in dev/CI). One line "db.table=count" per table.
fake_tables=(TBL_DEALER_MAPPING TBL_DEALER_MAS TBL_MDD_MAS TBL_USER_MAS TBL_SKU_MAS
             TBL_ACTIVATION_DUMP TBL_TERTIARY_DUMP TBL_SECONDARY_DUMP TBL_DEALER_STOCK_DUMP
             TBL_MDD_STOCK_DUMP TBL_MARKET_OS TBL_MDD_TARGET TBL_DYNAMIC_REPORT TBL_DSR
             DTBL_TSE_SPP_Order_Summary)
fake_counts() {
    local q="" db t
    for db in colorfly_fake_a colorfly_fake_b; do
        for t in "${fake_tables[@]}"; do
            [[ -n "$q" ]] && q+=" UNION ALL "
            q+="SELECT '$db.$t=' + CAST(COUNT(*) AS varchar(20)) FROM $db.dbo.$t"
        done
    done
    dev_sql ConnectionStrings__AgentDbMigrator "$dev_cert_dir" "$q" | tr -d '\r'
}
# Prints only sqlinit progress lines and the restore outcome, never script text.
sqlinit_summary() { grep -E '^sqlinit:|colorfly_dev_tenant' <<<"$1" | head -n 20; }

counts_before="$(fake_counts)"
counts_valid=0
if [[ "$(grep -c '^colorfly_fake_[ab]\.[A-Za-z_]*=[0-9][0-9]*$' <<<"$counts_before")" == "$((2 * ${#fake_tables[@]}))" ]] \
    && grep -q '^colorfly_fake_a\.TBL_DEALER_MAPPING=[1-9]' <<<"$counts_before" \
    && grep -q '^colorfly_fake_b\.TBL_DEALER_MAPPING=[1-9]' <<<"$counts_before"; then
    counts_valid=1
    pass "fake tenants hold the ${#fake_tables[@]} portal tables with fixture rows"
else
    fail "fake tenant row counts unreadable or empty: $(head -n 3 <<<"$counts_before")"
fi

backup=.local/backups/colorfly_dev.bak
if [[ -e "$backup" ]]; then
    echo "skip: $backup exists (real dev backup?); sqlinit re-run and restore checks left out so it is not touched"
else
    # Re-run without a backup file: exit 0, restore skipped, row counts unchanged (Review Focus 2).
    rerun_out="$(docker compose run --rm sqlinit 2>&1)"
    rerun_code=$?
    if ((rerun_code == 0)); then
        pass "sqlinit re-run exits 0"
    else
        fail "sqlinit re-run exited $rerun_code: $(sqlinit_summary "$rerun_out")"
    fi
    if [[ "$rerun_out" == *skipped* && "$rerun_out" != *"restore failed"* ]]; then
        pass "no dev backup: restore prints 'skipped'"
    else
        fail "no dev backup: want 'skipped' without 'restore failed': $(sqlinit_summary "$rerun_out")"
    fi
    counts_after="$(fake_counts)"
    if ((counts_valid == 1)) && [[ "$counts_after" == "$counts_before" ]]; then
        pass "fake tenant row counts unchanged after the re-run"
    else
        fail "fake tenant row counts changed after the re-run: $(diff <(echo "$counts_before") <(echo "$counts_after") | head -n 5)"
    fi

    # Corrupt backup: restore fails, is skipped, sqlinit still exits 0 (AC-E01-03, Review Focus 3).
    # Only without an existing colorfly_dev_tenant, so a developer's restored
    # snapshot is never put at risk by this check.
    dev_tenant_sql="SELECT COUNT(*) FROM sys.databases WHERE name = 'colorfly_dev_tenant'"
    dev_tenant_before="$(dev_sql ConnectionStrings__AgentDbMigrator "$dev_cert_dir" "$dev_tenant_sql" | tr -d '\r' | head -n 1)"
    if [[ "$dev_tenant_before" != "0" && "$dev_tenant_before" != "1" ]]; then
        fail "could not check for an existing colorfly_dev_tenant: $dev_tenant_before"
    elif [[ "$dev_tenant_before" == "1" ]]; then
        echo "skip: colorfly_dev_tenant exists (restored dev snapshot?); corrupt-backup check left out so it is not touched"
    else
        mkdir -p .local/backups
        trap 'rm -f "$tmp_env" "$backup"' EXIT
        head -c 1024 /dev/urandom >"$backup"
        junk_out="$(docker compose run --rm sqlinit 2>&1)"
        junk_code=$?
        rm -f "$backup"
        if ((junk_code == 0)) && [[ "$junk_out" == *"colorfly_dev_tenant restore failed, skipped"* ]]; then
            pass "corrupt dev backup: 'colorfly_dev_tenant restore failed, skipped' and sqlinit exits 0"
        else
            fail "corrupt dev backup: want exit 0 and 'restore failed, skipped', got exit $junk_code: $(sqlinit_summary "$junk_out")"
        fi
        out="$(dev_sql ConnectionStrings__AgentDbMigrator "$dev_cert_dir" "$dev_tenant_sql")"
        if [[ "$(tr -d '\r' <<<"$out" | head -n 1)" == "0" ]]; then
            pass "no half-restored colorfly_dev_tenant left behind"
        else
            fail "colorfly_dev_tenant exists after a failed restore: $(head -n 3 <<<"$out")"
        fi
        if [[ ! -e "$backup" ]]; then
            pass "junk backup file removed"
        else
            fail "junk backup file $backup still present"
        fi
    fi
fi

if ((failures > 0)); then
    echo "check-stack: $failures check(s) failed" >&2
    exit 1
fi
echo "check-stack: OK"
