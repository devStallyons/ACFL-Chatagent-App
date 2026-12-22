#!/usr/bin/env bash
# Dev-only secrets for the local stack: a dev CA and a SQL Server server
# certificate signed by it, so every client can use Encrypt=Strict with
# TrustServerCertificate=false (DR-0160), and the agent's own secrets (E02 7.2).
# Writes only under the git-ignored .secrets/.
# Idempotent: existing certificates and keys are never regenerated; ownership
# and modes are (re)applied on every run.
#
#   .secrets/ca/dev-ca.crt            CA certificate (+ openssl rehash links), root 0644;
#                                     mounted read-only at /run/colorfly-ca
#   .secrets/ca-key/dev-ca.key        CA private key, root 0600 in a 0700 folder kept
#                                     out of ca/ so it is never mounted into a container
#   .secrets/sqlserver/sqlserver.crt  server certificate, SAN DNS:sqlserver,DNS:localhost, root 0644
#   .secrets/sqlserver/sqlserver.key  server private key, owned by the SQL Server
#                                     container user (mssql, uid 10001), 0600
#   .secrets/agent/                   mounted read-only at /run/secrets of the agent; files
#                                     owned by its user (app, uid 1654), 0400. A file named
#                                     like a setting holds the value of that setting:
#     dp-dev.pfx                      certificate that encrypts the Data Protection keys
#     Colorfly__DataProtection__CertificatePassword   its password
#     Colorfly__Security__SecretPeppers__1            key of the tenant secret hashes, 32 bytes base64
#     Admin__KeyPepper                                key of the admin API key hashes, 32 bytes base64
#   Without dp-dev.pfx the stored SQL passwords are lost, without the pepper no
#   tenant secret is valid any more, without the admin pepper no admin key: do not
#   delete them while a registry exists.
#
# Runs as root in the `certs` compose service (dev image, user "0"): on Linux
# the daemon creates missing bind sources as root:root before any container
# starts, and only root can hand the server key to uid 10001.
# Prints no key material. Usage: bash scripts/dev/init-secrets.sh [secrets-dir]
set -euo pipefail

readonly MSSQL_UID=10001
readonly APP_UID=1654

secrets_dir="${1:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/.secrets}"
ca_dir="$secrets_dir/ca"
ca_key_dir="$secrets_dir/ca-key"
sql_dir="$secrets_dir/sqlserver"
ca_crt="$ca_dir/dev-ca.crt"
ca_key="$ca_key_dir/dev-ca.key"
sql_crt="$sql_dir/sqlserver.crt"
sql_key="$sql_dir/sqlserver.key"
agent_dir="$secrets_dir/agent"
dp_pfx="$agent_dir/dp-dev.pfx"
dp_password="$agent_dir/Colorfly__DataProtection__CertificatePassword"
pepper="$agent_dir/Colorfly__Security__SecretPeppers__1"
admin_pepper="$agent_dir/Admin__KeyPepper"

if [[ "$(id -u)" != 0 ]]; then
    echo "init-secrets: must run as root (compose service certs has user \"0\")" >&2
    exit 1
fi

# set_owner_mode <uid> <mode> <path>: chown + chmod. A failure is tolerated only
# on the file systems Docker Desktop uses to share host folders (9p/v9fs on
# Windows, virtiofs/fakeowner/fuse on macOS), where ownership and modes may be
# synthetic and the change can be a no-op; anywhere else it is fatal.
set_owner_mode() {
    local uid="$1" mode="$2" path="$3" fstype
    if chown "$uid:$uid" "$path" 2>/dev/null && chmod "$mode" "$path" 2>/dev/null; then
        return 0
    fi
    fstype="$(stat -f -c %T "$path" 2>/dev/null || echo unknown)"
    case "$fstype" in
        v9fs | 9p | virtiofs | fakeowner | fuse | fuseblk)
            echo "init-secrets: note: cannot set $uid/$mode on $path ($fstype host share; permissions are synthetic there)" >&2
            ;;
        *)
            echo "init-secrets: cannot set owner $uid and mode $mode on $path ($fstype)" >&2
            exit 1
            ;;
    esac
}

mkdir -p "$ca_dir" "$ca_key_dir" "$sql_dir" "$agent_dir"
set_owner_mode 0 700 "$ca_key_dir"

if [[ -f "$ca_crt" && -f "$ca_key" && -f "$sql_crt" && -f "$sql_key" ]]; then
    echo "init-secrets: dev CA and SQL Server certificate exist, not regenerated"
else
    work="$(mktemp -d "$ca_key_dir/.init.XXXXXX")"
    trap 'rm -rf "$work"' EXIT
    umask 077

    new_ca=false
    if [[ ! -f "$ca_crt" || ! -f "$ca_key" ]]; then
        openssl req -x509 -new -nodes -newkey rsa:3072 -sha256 -days 3650 \
            -subj "/CN=Colorfly Dev CA (local only)" \
            -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
            -addext "keyUsage=critical,keyCertSign,cRLSign" \
            -addext "subjectKeyIdentifier=hash" \
            -keyout "$work/dev-ca.key" -out "$work/dev-ca.crt" 2>/dev/null
        mv "$work/dev-ca.key" "$ca_key"
        mv "$work/dev-ca.crt" "$ca_crt"
        new_ca=true
        echo "init-secrets: created dev CA"
    fi

    if [[ "$new_ca" == true || ! -f "$sql_crt" || ! -f "$sql_key" ]]; then
        cat >"$work/server.ext" <<'EOF'
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature, keyEncipherment
extendedKeyUsage = serverAuth
subjectAltName = DNS:sqlserver, DNS:localhost
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
EOF
        openssl req -new -nodes -newkey rsa:2048 -sha256 -subj "/CN=sqlserver" \
            -keyout "$work/sqlserver.key" -out "$work/sqlserver.csr" 2>/dev/null
        openssl x509 -req -in "$work/sqlserver.csr" -CA "$ca_crt" -CAkey "$ca_key" \
            -set_serial "0x$(openssl rand -hex 16)" -days 825 -sha256 \
            -extfile "$work/server.ext" -out "$work/sqlserver.crt" 2>/dev/null
        mv "$work/sqlserver.key" "$sql_key"
        mv "$work/sqlserver.crt" "$sql_crt"
        echo "init-secrets: created SQL Server certificate (SAN sqlserver, localhost)"
    fi
    umask 022
fi

if [[ -f "$dp_pfx" && -f "$dp_password" ]]; then
    echo "init-secrets: Data Protection certificate exists, not regenerated"
elif [[ -f "$dp_pfx" || -f "$dp_password" ]]; then
    echo "init-secrets: only one of dp-dev.pfx and its password file exists in .secrets/agent; restore the other one" >&2
    exit 1
else
    dp_work="$(mktemp -d "$agent_dir/.init.XXXXXX")"
    trap 'rm -rf "${work:-}" "$dp_work"' EXIT
    umask 077
    openssl rand -hex 32 | tr -d '\n' >"$dp_work/password"
    openssl req -x509 -new -nodes -newkey rsa:3072 -sha256 -days 3650 \
        -subj "/CN=colorfly-aiagent dev data protection" \
        -addext "basicConstraints=critical,CA:FALSE" \
        -addext "keyUsage=critical,keyEncipherment,dataEncipherment" \
        -keyout "$dp_work/dp.key" -out "$dp_work/dp.crt" 2>/dev/null
    openssl pkcs12 -export -inkey "$dp_work/dp.key" -in "$dp_work/dp.crt" \
        -passout "file:$dp_work/password" -out "$dp_work/dp.pfx"
    mv "$dp_work/password" "$dp_password"
    mv "$dp_work/dp.pfx" "$dp_pfx"
    umask 022
    echo "init-secrets: created Data Protection certificate"
fi

if [[ -f "$pepper" ]]; then
    echo "init-secrets: secret pepper exists, not regenerated"
else
    (umask 077 && openssl rand -base64 32 | tr -d '\n' >"$pepper")
    echo "init-secrets: created secret pepper, version 1"
fi

if [[ -f "$admin_pepper" ]]; then
    echo "init-secrets: admin key pepper exists, not regenerated"
else
    (umask 077 && openssl rand -base64 32 | tr -d '\n' >"$admin_pepper")
    echo "init-secrets: created admin key pepper"
fi

set_owner_mode 0 755 "$ca_dir"
set_owner_mode 0 755 "$sql_dir"
set_owner_mode 0 644 "$ca_crt"
set_owner_mode 0 600 "$ca_key"
set_owner_mode 0 644 "$sql_crt"
set_owner_mode "$MSSQL_UID" 600 "$sql_key"
set_owner_mode "$APP_UID" 700 "$agent_dir"
set_owner_mode "$APP_UID" 400 "$dp_pfx"
set_owner_mode "$APP_UID" 400 "$dp_password"
set_owner_mode "$APP_UID" 400 "$pepper"
set_owner_mode "$APP_UID" 400 "$admin_pepper"

openssl rehash "$ca_dir"
openssl verify -CAfile "$ca_crt" "$sql_crt" >/dev/null
echo "init-secrets: done"
