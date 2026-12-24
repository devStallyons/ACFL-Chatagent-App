// HTTPS for the dev server. Browsers allow the microphone only in a secure context: https, or http on localhost.
// chat-agent is also opened by this PC's network address (CHAT_AGENT_BIND), so compose mounts a certificate from
// scripts/dev/chat-agent-cert.sh (signed by the dev CA) and names its folder in CHAT_AGENT_TLS_DIR.
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";

export interface DevServerTls {
  cert: Buffer;
  key: Buffer;
}

/** tls.crt and tls.key of dir, or undefined (plain http) when no folder is set. A set folder must hold both files. */
export function devServerTls(dir: string | undefined): DevServerTls | undefined {
  if (!dir) {
    return undefined;
  }
  const [cert, key] = [join(dir, "tls.crt"), join(dir, "tls.key")];
  for (const file of [cert, key]) {
    if (!existsSync(file)) {
      throw new Error(`No ${file}: run docker compose --profile chat-agent run --rm chat-agent-cert`);
    }
  }
  return { cert: readFileSync(cert), key: readFileSync(key) };
}
