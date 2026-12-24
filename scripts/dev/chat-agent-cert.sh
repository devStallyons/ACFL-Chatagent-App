#!/usr/bin/env bash
# Dev-only HTTPS certificate for the chat-agent dev server, signed by the dev CA of init-secrets.sh.
# Browsers allow the microphone only in a secure context: https, or http on localhost. chat-agent is also opened by
# this PC's network address (CHAT_AGENT_BIND), so it is served over https with this certificate.
#
#   .secrets/chat-agent/tls.crt   SAN localhost, 127.0.0.1 and the bind address, 0644
#   .secrets/chat-agent/tls.key   private key, 0600 (the chat-agent container runs as root)
#
# Issued again only when missing, when it names other addresses, when the dev CA no longer signs it, or when it
# expires within 30 days. Runs in the one-shot compose service chat-agent-cert. Prints no key material.
# Usage: bash scripts/dev/chat-agent-cert.sh <secrets-dir> [bind-address]
set -euo pipefail

secrets_dir="${1:?usage: chat-agent-cert.sh <secrets-dir> [bind-address]}"
bind="${2:-}"
ca_crt="$secrets_dir/ca/dev-ca.crt"
ca_key="$secrets_dir/ca-key/dev-ca.key"
out_dir="$secrets_dir/chat-agent"
crt="$out_dir/tls.crt"
key="$out_dir/tls.key"

if [[ ! -f "$ca_crt" || ! -f "$ca_key" ]]; then
    echo "chat-agent-cert: no dev CA in $secrets_dir; create it first: docker compose run --rm certs" >&2
    exit 1
fi

# The names the certificate must hold, as openssl's config wants them and as it prints them.
san_config="DNS:localhost,IP:127.0.0.1"
san_printed="DNS:localhost, IP Address:127.0.0.1"
ipv4='^([0-9]{1,3}\.){3}[0-9]{1,3}$'
hostname='^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$'
case "$bind" in
    "" | 127.0.0.1 | 0.0.0.0 | localhost) ;; # this PC only, or every address: the localhost names cover what can be named
    *)
        if [[ "$bind" =~ $ipv4 ]]; then
            san_config+=",IP:$bind"
            san_printed+=", IP Address:$bind"
        elif [[ "$bind" =~ $hostname ]]; then
            san_config+=",DNS:$bind"
            san_printed+=", DNS:$bind"
        else
            echo "chat-agent-cert: '$bind' is neither an IPv4 address nor a host name; check CHAT_AGENT_BIND in .env" >&2
            exit 1
        fi
        ;;
esac

current() {
    [[ -f "$crt" && -f "$key" ]] &&
        openssl verify -CAfile "$ca_crt" -purpose sslserver "$crt" >/dev/null 2>&1 &&
        openssl x509 -checkend $((30 * 24 * 3600)) -noout -in "$crt" >/dev/null &&
        [[ "$(openssl x509 -noout -ext subjectAltName -in "$crt" 2>/dev/null | tail -n +2 | sed 's/^ *//')" == "$san_printed" ]] &&
        [[ "$(openssl x509 -noout -pubkey -in "$crt")" == "$(openssl pkey -pubout -in "$key" 2>/dev/null)" ]]
}

if current; then
    echo "chat-agent-cert: certificate for $san_printed exists, not re-issued"
    exit 0
fi

mkdir -p "$out_dir"
work="$(mktemp -d "$out_dir/.issue.XXXXXX")"
trap 'rm -rf "$work"' EXIT
umask 077

cat >"$work/server.ext" <<EOF
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature, keyEncipherment
extendedKeyUsage = serverAuth
subjectAltName = $san_config
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
EOF
openssl req -new -nodes -newkey rsa:2048 -sha256 -subj "/CN=chat-agent (Colorfly dev)" \
    -keyout "$work/tls.key" -out "$work/tls.csr" 2>/dev/null
# 397 days: under the limit browsers put on server certificates.
openssl x509 -req -in "$work/tls.csr" -CA "$ca_crt" -CAkey "$ca_key" \
    -set_serial "0x$(openssl rand -hex 16)" -days 397 -sha256 \
    -extfile "$work/server.ext" -out "$work/tls.crt" 2>/dev/null
chmod 600 "$work/tls.key"
chmod 644 "$work/tls.crt"
mv "$work/tls.key" "$key"
mv "$work/tls.crt" "$crt"
echo "chat-agent-cert: issued certificate for $san_printed"
