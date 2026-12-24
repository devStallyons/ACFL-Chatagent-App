import react from "@vitejs/plugin-react";
import type { Plugin } from "vite";
import { defineConfig } from "vitest/config";
import { questionBankMiddleware, relaySessionCheck } from "./src/dev/question-bank";
import { keepsPath, stripIdentityHeaders } from "./src/dev/relay-proxy";
import { devServerTls } from "./src/dev/tls";

const relayUrl = process.env.RELAY_URL ?? "http://testclient-relay:8080";

/** GET /questions.json: the question bank of this machine, on the dev server only (src/dev/question-bank.ts). */
function questionBank(): Plugin {
  return {
    name: "question-bank",
    configureServer(server) {
      server.middlewares.use(
        questionBankMiddleware({ file: process.env.CHAT_AGENT_QUESTION_BANK, checkSession: relaySessionCheck(relayUrl) }),
      );
    },
  };
}

export default defineConfig({
  plugins: [react(), questionBank()],
  server: {
    host: true,
    port: 5173,
    strictPort: true,
    // https when compose mounts a certificate: the microphone needs a secure context on a network address (src/dev/tls.ts).
    https: devServerTls(process.env.CHAT_AGENT_TLS_DIR),
    // Files changed on a Windows host do not raise events inside a Linux container: poll there instead.
    watch: process.env.CHAT_AGENT_POLL === "1" ? { usePolling: true, interval: 300 } : undefined,
    // Sign-in and agent calls go to testclient-relay (dev only), which holds the tenant secrets. Same origin, so its
    // HttpOnly session cookie works. The Host header stays localhost: the relay only accepts that host.
    proxy: {
      "/relay": {
        target: relayUrl,
        changeOrigin: false,
        // Reachable from the LAN: only this app's paths, and never an identity header (src/dev/relay-proxy.ts).
        bypass: (request) => (keepsPath(request.url ?? "") ? undefined : false),
        configure: (proxy) => stripIdentityHeaders(proxy),
        // Answers stream for up to the relay's run timeout.
        timeout: 660_000,
        proxyTimeout: 660_000,
      },
    },
  },
  test: {
    environment: "jsdom",
    setupFiles: ["./src/test-setup.ts"],
  },
});
