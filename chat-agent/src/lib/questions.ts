// The question bank of this machine: example questions written for each portal role. The dev server serves it to
// signed-in users (src/dev/question-bank.ts); without a bank the chat keeps its few built-in examples.
import type { Suggestion } from "../data/mock";

/** One question of the bank, with only the fields the screen shows. */
export interface BankQuestion {
  id: string;
  question: string;
  /** en, hi or hinglish. */
  language: string;
  /** The portal role the question was written for. */
  role: string;
  intent: string;
  /** Marked as a candidate for the golden set. */
  golden: boolean;
}

export const questionBankUrl = "/questions.json";

/** Reads a question bank ({ questions: [...] }); entries without a text id and question are left out. */
export function toQuestions(bank: unknown): BankQuestion[] {
  const entries = typeof bank === "object" && bank !== null ? (bank as { questions?: unknown }).questions : undefined;
  if (!Array.isArray(entries)) {
    return [];
  }

  return entries.flatMap((entry: unknown) => {
    if (typeof entry !== "object" || entry === null) {
      return [];
    }
    const fields = entry as Record<string, unknown>;
    if (typeof fields.id !== "string" || typeof fields.question !== "string") {
      return [];
    }
    return [
      {
        id: fields.id,
        question: fields.question,
        language: typeof fields.language === "string" ? fields.language : "",
        role: typeof fields.role === "string" ? fields.role : "",
        intent: typeof fields.intent === "string" ? fields.intent : "",
        golden: fields.goldenCandidate === true || fields.golden === true,
      },
    ];
  });
}

/** The questions of the dev server's bank; none when there is no bank or it cannot be read. */
export async function loadQuestions(): Promise<BankQuestion[]> {
  try {
    const response = await fetch(questionBankUrl, { cache: "no-store" });
    return response.ok ? toQuestions(await response.json()) : [];
  } catch {
    return [];
  }
}

/** The questions for an empty chat: those of the role, golden candidates first, in file order. */
export function starterQuestions(all: readonly BankQuestion[], role: string, count = 4): BankQuestion[] {
  const own = all.filter((q) => q.role === role);
  return [...own.filter((q) => q.golden), ...own.filter((q) => !q.golden)].slice(0, count);
}

const dealers = /\b(dealers?|outlets?|counters?|retailers?|shops?|dukaan|wod)\b|डीलर|काउंटर/i;
const products = /\b(stock|models?|products?|price|rate|dp|mop|segment|godown|inventory)\b|स्टॉक|मॉडल|दाम/i;
const trends = /\b(growth|grow|trend|vs|compare|compared|last month|last year|pichle|badha|ghata|month wise|lmtd|lymtd|ytd)\b|पिछले|मुकाबले/i;

/** The card heading of a question, guessed from its words. */
export function categoryOf(question: BankQuestion): Suggestion["category"] {
  const text = question.question;
  if (dealers.test(text)) return "Dealers";
  if (products.test(text)) return "Products";
  if (trends.test(text)) return "Trends";
  return "Sales";
}
