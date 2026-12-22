import { afterEach, describe, expect, it, vi } from "vitest";
import { categoryOf, loadQuestions, starterQuestions, toQuestions, type BankQuestion } from "./questions";

function q(id: string, role: string, golden = true, question = `Question ${id}`): BankQuestion {
  return { id, question, language: "en", role, intent: "", golden };
}

describe("toQuestions", () => {
  it("keeps only the fields the screen shows", () => {
    const bank = {
      questions: [
        {
          id: "QB-T01",
          question: "is hafte kitna activation hua?",
          language: "hinglish",
          role: "SH",
          intent: "Weekly activation",
          tier: "T1",
          report: "RPT-T1",
          kpis: ["K-T1"],
          goldenCandidate: true,
        },
      ],
    };
    expect(toQuestions(bank)).toEqual([
      { id: "QB-T01", question: "is hafte kitna activation hua?", language: "hinglish", role: "SH", intent: "Weekly activation", golden: true },
    ]);
  });

  it("drops entries without a text id or question, and files that are not a bank", () => {
    expect(toQuestions({ questions: [{ id: 1, question: "x" }, { id: "a" }, null, "text"] })).toEqual([]);
    expect(toQuestions(null)).toEqual([]);
    expect(toQuestions({ questions: "none" })).toEqual([]);
  });
});

describe("starterQuestions", () => {
  it("takes the golden questions of the role first, in file order, at most four", () => {
    const all = [q("1", "SH"), q("2", "ASM", false), q("3", "ASM"), q("4", "ASM"), q("5", "ASM", false), q("6", "ASM"), q("7", "ASM"), q("8", "ASM")];
    expect(starterQuestions(all, "ASM").map((x) => x.id)).toEqual(["3", "4", "6", "7"]);
  });

  it("fills up with the other questions of the role", () => {
    const all = [q("1", "TSE", false), q("2", "TSE"), q("3", "SH")];
    expect(starterQuestions(all, "TSE").map((x) => x.id)).toEqual(["2", "1"]);
  });

  it("is empty for a role without questions", () => {
    expect(starterQuestions([q("1", "SH")], "SMD")).toEqual([]);
  });
});

describe("categoryOf", () => {
  it.each([
    ["Which dealers have zero activation this month?", "Dealers"],
    ["Stock of model A15 with each MDD", "Products"],
    ["Top 5 models by activation", "Products"],
    ["Activation growth vs last month", "Trends"],
    ["pichle saal se kitna badha?", "Trends"],
    ["is hafte kitna activation hua?", "Sales"],
  ] as const)("%s → %s", (text, category) => {
    expect(categoryOf(q("1", "SH", true, text))).toBe(category);
  });
});

describe("loadQuestions", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("reads the question bank of the dev server", async () => {
    const fetch = vi.fn(async () => Response.json({ questions: [{ id: "QB-T01", question: "Hi", language: "en", role: "SH", goldenCandidate: true }] }));
    vi.stubGlobal("fetch", fetch);
    expect(await loadQuestions()).toEqual([{ id: "QB-T01", question: "Hi", language: "en", role: "SH", intent: "", golden: true }]);
    expect(fetch).toHaveBeenCalledWith("/questions.json", expect.objectContaining({ cache: "no-store" }));
  });

  it("gives no questions when there is no bank, or the dev server cannot be reached", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(null, { status: 404 })));
    expect(await loadQuestions()).toEqual([]);
    vi.stubGlobal("fetch", vi.fn(async () => Promise.reject(new TypeError("Failed to fetch"))));
    expect(await loadQuestions()).toEqual([]);
  });
});
