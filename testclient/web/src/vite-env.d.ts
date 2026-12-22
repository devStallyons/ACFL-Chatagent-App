/** Filled at build time from eval/question-bank.json by the plugin in vite.config.ts. */
declare module "virtual:quick-picks" {
  export interface QuickPick {
    id: string;
    question: string;
    language: string;
    role: string;
    intent: string;
    tier: string;
    golden: boolean;
  }

  const quickPicks: QuickPick[];
  export default quickPicks;
}
