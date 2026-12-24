#!/usr/bin/env bash
# Tests of chat-agent-cert.sh against a throwaway CA. Run in the dev container:
#   docker compose exec dev bash scripts/dev/chat-agent-cert.test.sh
set -euo pipefail

script="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/chat-agent-cert.sh"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0

fail() { echo "FAIL: $*" >&2; failures=$((failures + 1)); }
sans() { openssl x509 -noout -ext subjectAltName -in "$1/chat-agent/tls.crt" | tail -n +2 | sed 's/^ *//'; }
serial() { openssl x509 -noout -serial -in "$1/chat-agent/tls.crt"; }

new_ca() {
    local dir="$1"
    mkdir -p "$dir/ca" "$dir/ca-key"
    openssl req -x509 -new -nodes -newkey rsa:2048 -sha256 -days 30 -subj "/CN=Test CA" \
        -addext "basicConstraints=critical,CA:TRUE,pathlen:0" -addext "keyUsage=critical,keyCertSign,cRLSign" \
        -keyout "$dir/ca-key/dev-ca.key" -out "$dir/ca/dev-ca.crt" 2>/dev/null
}

# No CA: stops with a hint, writes nothing.
if bash "$script" "$root/none" 192.168.1.5 2>/dev/null; then fail "ran without a CA"; fi
[[ ! -e "$root/none/chat-agent/tls.crt" ]] || fail "wrote a certificate without a CA"

s="$root/s"
new_ca "$s"

# First run: a server certificate for localhost, 127.0.0.1 and the bind address, signed by the CA, key matching.
bash "$script" "$s" 192.168.1.5 >/dev/null
[[ "$(sans "$s")" == "DNS:localhost, IP Address:127.0.0.1, IP Address:192.168.1.5" ]] || fail "SANs: $(sans "$s")"
openssl verify -CAfile "$s/ca/dev-ca.crt" -purpose sslserver "$s/chat-agent/tls.crt" >/dev/null || fail "not signed by the CA"
[[ "$(openssl x509 -noout -pubkey -in "$s/chat-agent/tls.crt")" == "$(openssl pkey -pubout -in "$s/chat-agent/tls.key")" ]] \
    || fail "key does not match the certificate"
first="$(serial "$s")"

# Same address again: kept.
bash "$script" "$s" 192.168.1.5 >/dev/null
[[ "$(serial "$s")" == "$first" ]] || fail "re-issued although nothing changed"

# New address (DHCP): re-issued for it.
bash "$script" "$s" 10.0.0.7 >/dev/null
[[ "$(sans "$s")" == "DNS:localhost, IP Address:127.0.0.1, IP Address:10.0.0.7" ]] || fail "not re-issued for a new address: $(sans "$s")"

# Default bind (this PC only) and 0.0.0.0: localhost names only.
for bind in 127.0.0.1 0.0.0.0 ""; do
    bash "$script" "$s" "$bind" >/dev/null
    [[ "$(sans "$s")" == "DNS:localhost, IP Address:127.0.0.1" ]] || fail "bind '$bind': $(sans "$s")"
done

# A host name goes in as DNS.
bash "$script" "$s" devbox.lan >/dev/null
[[ "$(sans "$s")" == "DNS:localhost, IP Address:127.0.0.1, DNS:devbox.lan" ]] || fail "host name: $(sans "$s")"

# Anything else is refused, so it can never reach the extensions file.
if bash "$script" "$s" 'x, DNS:evil.com' 2>/dev/null; then fail "accepted a bad bind address"; fi

# New CA (certs re-run): re-issued and signed by the new one.
new_ca "$s"
bash "$script" "$s" devbox.lan >/dev/null
openssl verify -CAfile "$s/ca/dev-ca.crt" "$s/chat-agent/tls.crt" >/dev/null || fail "not re-issued for a new CA"

if ((failures > 0)); then
    echo "chat-agent-cert.test: $failures failed" >&2
    exit 1
fi
echo "chat-agent-cert.test: all passed"
