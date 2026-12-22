#!/usr/bin/env bash
# sqlinit entrypoint: runs /init/[0-9][0-9]_*.sql in name order as SA.
# Include files (e.g. 02a_*.sql) do not match and run only through sqlcmd :r
# (path $(InitDir)/<file>).
# SA connects with -C (trust server certificate): the only trust-cert
# connection in the stack, local to this one-shot container. Every client
# elsewhere uses Encrypt=Strict with the dev CA.
# Passwords reach sqlcmd as -v scripting variables (single quotes doubled for
# T-SQL string literals); the SA password goes through SQLCMDPASSWORD. No
# secret is printed. Stops at the first script that exits non-zero, except
# 03_*.sql (optional dev backup restore): its failure is reported, a
# half-restored colorfly_dev_tenant (not ONLINE, or set SINGLE_USER by 03) is dropped,
# a healthy one is kept, and init goes on.
set -euo pipefail

sqlcmd=/opt/mssql-tools18/bin/sqlcmd
init_dir=/init

: "${MSSQL_SA_PASSWORD:?MSSQL_SA_PASSWORD is not set}"
: "${COLORFLY_DEV_SQL_APP_PASSWORD:?COLORFLY_DEV_SQL_APP_PASSWORD is not set}"
: "${COLORFLY_DEV_SQL_MIGRATOR_PASSWORD:?COLORFLY_DEV_SQL_MIGRATOR_PASSWORD is not set}"
: "${COLORFLY_DEV_SQL_TENANT_PASSWORD:?COLORFLY_DEV_SQL_TENANT_PASSWORD is not set}"

sql_literal() { printf '%s' "${1//\'/\'\'}"; }

export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"
vars=(
    -v "AppPassword=$(sql_literal "$COLORFLY_DEV_SQL_APP_PASSWORD")"
    -v "MigratorPassword=$(sql_literal "$COLORFLY_DEV_SQL_MIGRATOR_PASSWORD")"
    -v "TenantPassword=$(sql_literal "$COLORFLY_DEV_SQL_TENANT_PASSWORD")"
    -v "InitDir=$init_dir"
)

# Backstop for 03: RESTORE errors can end the batch before its CATCH runs.
# Drops colorfly_dev_tenant only when it is not ONLINE (RESTORING, ...), or when
# 03 itself put it into SINGLE_USER: $(WasSingleUser) is 0 when the database was
# not SINGLE_USER before 03 ran. Anything else was not touched and stays.
single_user_before="SET NOCOUNT ON;
SELECT COUNT(*) FROM sys.databases
WHERE name = N'colorfly_dev_tenant' AND user_access_desc = N'SINGLE_USER';"
drop_dev_tenant="SET NOCOUNT ON;
IF DB_ID(N'colorfly_dev_tenant') IS NULL
    PRINT 'colorfly_dev_tenant: no database present';
ELSE IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'colorfly_dev_tenant'
                AND state_desc = N'ONLINE'
                AND (user_access_desc <> N'SINGLE_USER' OR N'\$(WasSingleUser)' <> N'0'))
    PRINT 'colorfly_dev_tenant: existing database left unchanged';
ELSE
BEGIN
    IF DATABASEPROPERTYEX(N'colorfly_dev_tenant', 'Status') = 'ONLINE'
        ALTER DATABASE colorfly_dev_tenant SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE colorfly_dev_tenant;
    PRINT 'colorfly_dev_tenant: incomplete database dropped';
END"

shopt -s nullglob
scripts=("$init_dir"/[0-9][0-9]_*.sql)
if ((${#scripts[@]} == 0)); then
    echo "sqlinit: no scripts in $init_dir" >&2
    exit 1
fi

for script in "${scripts[@]}"; do
    name="$(basename "$script")"
    echo "sqlinit: running $name"
    if [[ "$name" == 03_* ]]; then
        # Unreadable state counts as "was SINGLE_USER", so the backstop keeps the database.
        was_single="$("$sqlcmd" -S sqlserver -U sa -C -b -h -1 -W -Q "$single_user_before" | tr -d '[:space:]')" || was_single=unknown
    fi
    if "$sqlcmd" -S sqlserver -U sa -C -b -I "${vars[@]}" -i "$script"; then
        continue
    fi
    if [[ "$name" == 03_* ]]; then
        echo "sqlinit: $name failed (non-fatal)" >&2
        "$sqlcmd" -S sqlserver -U sa -C -b -I -v "WasSingleUser=$was_single" -Q "$drop_dev_tenant" ||
            echo "sqlinit: could not drop colorfly_dev_tenant" >&2
        echo "colorfly_dev_tenant restore failed, skipped"
        continue
    fi
    echo "sqlinit: $name failed, stopping" >&2
    exit 1
done
echo "sqlinit: done (${#scripts[@]} script(s))"
