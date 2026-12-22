// Rules of the dev server's /relay proxy. The dev server listens on CHAT_AGENT_BIND, which may be a LAN address.
// In Development the relay takes the caller from X-Relay-* headers when there is no session cookie (that is how the
// localhost test client picks a user), so these headers must never come through here: on this proxy the session
// cookie of /relay/login is the only way in. The relay's control routes (/relay/agent/...) are not offered either.

export const identityHeaders = ["x-relay-tenant", "x-relay-user", "x-relay-role", "x-relay-client"];

const signIn = /^\/relay\/(config|session|login|logout)$/;
const agent = /^\/relay\/v1(\/[A-Za-z0-9_-]+)+$/;

/** True for the paths this app calls; false for the rest, which the dev server then answers with 404. */
export function keepsPath(url: string): boolean {
  const path = url.split("?", 1)[0] ?? "";
  return signIn.test(path) || agent.test(path);
}

interface ProxyEvents {
  on(event: "proxyReq", listener: (request: { removeHeader(name: string): void }) => void): unknown;
}

/** Takes the identity headers off every request before it leaves for the relay. */
export function stripIdentityHeaders(proxy: ProxyEvents): void {
  proxy.on("proxyReq", (request) => identityHeaders.forEach((name) => request.removeHeader(name)));
}
