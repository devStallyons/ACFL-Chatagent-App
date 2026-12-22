import { EventEmitter } from "node:events";
import { describe, expect, it, vi } from "vitest";
import { identityHeaders, keepsPath, stripIdentityHeaders } from "./relay-proxy";

// The dev server is reachable from the LAN (CHAT_AGENT_BIND). Without a session cookie the relay in Development takes
// the caller from X-Relay-* headers, so the proxy must never pass them on, nor reach the relay's own control routes.
describe("relay proxy of the dev server", () => {
  it.each(["/relay/config", "/relay/session", "/relay/login", "/relay/logout", "/relay/v1/agent/runs", "/relay/v1/files/f1", "/relay/v1/voice/transcriptions", "/relay/v1/agent/runs?x=1"])(
    "forwards %s",
    (path) => expect(keepsPath(path)).toBe(true),
  );

  it.each(["/relay/agent/restart", "/relay/agent", "/relay/loginx", "/relay/v2/agent/runs", "/relay/", "/relay/config/../agent/restart", "/relay/v1/../agent/restart", "/relay/%2e%2e/agent/restart"])(
    "refuses %s",
    (path) => expect(keepsPath(path)).toBe(false),
  );

  it("removes every identity header before the request leaves for the relay", () => {
    const proxy = new EventEmitter();
    stripIdentityHeaders(proxy);
    const removeHeader = vi.fn();

    proxy.emit("proxyReq", { removeHeader });

    expect(removeHeader.mock.calls.map((c) => c[0])).toEqual(identityHeaders);
    expect(identityHeaders).toEqual(["x-relay-tenant", "x-relay-user", "x-relay-role", "x-relay-client"]);
  });
});
