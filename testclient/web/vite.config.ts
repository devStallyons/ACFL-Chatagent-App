import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import react from "@vitejs/plugin-react";
import type { Plugin } from "vite";
import { defineConfig } from "vitest/config";

const questionBank = fileURLToPath(new URL("../../eval/question-bank.json", import.meta.url));
const contracts = fileURLToPath(new URL("../../contracts", import.meta.url));

/**
 * Bundles only the fields the quick-pick drawer shows. Expected values or report details that are added to the
 * question bank later therefore never reach the browser.
 */
function quickPicks(): Plugin {
  const id = "virtual:quick-picks";
  return {
    name: "quick-picks",
    resolveId: (source) => (source === id ? `\0${id}` : undefined),
    load(resolved) {
      if (resolved !== `\0${id}`) {
        return undefined;
      }

      this.addWatchFile(questionBank);
      const bank = JSON.parse(readFileSync(questionBank, "utf8")) as { questions: Record<string, unknown>[] };
      const picks = bank.questions.map((entry) => ({
        id: entry.id,
        question: entry.question,
        language: entry.language,
        role: entry.role,
        intent: entry.intent,
        tier: /^T[123]/.exec(String(entry.tier))?.[0] ?? "other",
        golden: entry.goldenCandidate === true,
      }));
      return `export default ${JSON.stringify(picks)};`;
    },
  };
}

export default defineConfig({
  plugins: [react(), quickPicks()],
  build: {
    // Fonts stay files, so the content security policy needs no data: source.
    assetsInlineLimit: 0,
    // One file is fine for a test tool; about half of it is the AG-UI client.
    chunkSizeWarningLimit: 800,
  },
  server: {
    fs: { allow: [".", contracts] },
  },
  test: {
    environment: "jsdom",
    setupFiles: ["./src/test-setup.ts"],
  },
});
