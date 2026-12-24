import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { devServerTls } from "./tls";

// Browsers allow the microphone only in a secure context. On this PC's network address (CHAT_AGENT_BIND) that means
// https, so the dev server serves the certificate of scripts/dev/chat-agent-cert.sh when compose mounts it.
describe("dev server certificate", () => {
  const dirs: string[] = [];
  const newDir = () => {
    const dir = mkdtempSync(join(tmpdir(), "chat-agent-tls-"));
    dirs.push(dir);
    return dir;
  };
  afterEach(() => dirs.splice(0).forEach((dir) => rmSync(dir, { recursive: true, force: true })));

  it("serves plain http when no certificate folder is set", () => {
    expect(devServerTls(undefined)).toBeUndefined();
    expect(devServerTls("")).toBeUndefined();
  });

  it("reads tls.crt and tls.key from the folder", () => {
    const dir = newDir();
    writeFileSync(join(dir, "tls.crt"), "CERT");
    writeFileSync(join(dir, "tls.key"), "KEY");

    const tls = devServerTls(dir);

    expect(tls?.cert.toString()).toBe("CERT");
    expect(tls?.key.toString()).toBe("KEY");
  });

  it("stops when the folder is set but a file is missing, instead of falling back to http", () => {
    const dir = newDir();
    writeFileSync(join(dir, "tls.crt"), "CERT");

    expect(() => devServerTls(dir)).toThrow(join(dir, "tls.key"));
  });
});
