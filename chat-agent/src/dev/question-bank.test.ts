import { describe, expect, it, vi } from "vitest";
import { questionBankMiddleware, type SessionCheck } from "./question-bank";

const bankFile = JSON.stringify({
  questions: [{ id: "QB-T01", question: "is hafte kitna activation hua?", language: "hinglish", role: "SH", report: "RPT-T1", goldenCandidate: true }],
});

interface Answer {
  status: number;
  headers: Record<string, string>;
  body: string;
}

async function call(
  options: { file?: string; session?: SessionCheck; read?: (file: string) => Promise<string> },
  request: { url: string; method?: string; headers?: Record<string, string> },
) {
  const session = options.session ?? vi.fn<SessionCheck>(async () => 200);
  const read = options.read ?? vi.fn(async () => bankFile);
  const handler = questionBankMiddleware({ file: "file" in options ? options.file : "/question-bank/question-bank.json", checkSession: session, readFile: read });
  const answer: Answer = { status: 0, headers: {}, body: "" };
  let passed = false;
  await new Promise<void>((resolve) => {
    const response = {
      set statusCode(value: number) {
        answer.status = value;
      },
      setHeader(name: string, value: string) {
        answer.headers[name.toLowerCase()] = value;
      },
      end(body?: string) {
        answer.body = body ?? "";
        resolve();
      },
    };
    void handler({ method: "GET", headers: {}, ...request }, response, () => {
      passed = true;
      resolve();
    });
  });
  return { answer, passed, session, read };
}

describe("question bank route of the dev server", () => {
  it("leaves every other path to the next handler", async () => {
    const { passed, session } = await call({}, { url: "/relay/session" });
    expect(passed).toBe(true);
    expect(session).not.toHaveBeenCalled();
  });

  it("serves the questions of a signed-in user, with only the fields the screen shows", async () => {
    const { answer } = await call({}, { url: "/questions.json?x=1", headers: { cookie: "relay=abc", host: "localhost:5173" } });
    expect(answer.status).toBe(200);
    expect(answer.headers["content-type"]).toBe("application/json; charset=utf-8");
    expect(answer.headers["cache-control"]).toBe("no-store");
    expect(JSON.parse(answer.body)).toEqual({
      questions: [{ id: "QB-T01", question: "is hafte kitna activation hua?", language: "hinglish", role: "SH", intent: "", golden: true }],
    });
  });

  it("asks the relay with the session cookie and the browser's host only", async () => {
    const { session } = await call(
      {},
      { url: "/questions.json", headers: { cookie: "relay=abc", host: "192.168.1.5:5173", "x-relay-user": "ADMIN-1", "x-relay-role": "ADMIN" } },
    );
    expect(session).toHaveBeenCalledWith("relay=abc", "192.168.1.5:5173");
  });

  it("refuses a caller who is not signed in, without reading the file", async () => {
    const { answer, read } = await call({ session: vi.fn<SessionCheck>(async () => 401) }, { url: "/questions.json" });
    expect(answer.status).toBe(401);
    expect(read).not.toHaveBeenCalled();
  });

  it("answers 502 when the relay cannot be reached", async () => {
    const { answer } = await call({ session: vi.fn<SessionCheck>(async () => Promise.reject(new Error("ECONNREFUSED"))) }, { url: "/questions.json" });
    expect(answer.status).toBe(502);
  });

  it("answers 404 when no bank is configured or the file is missing", async () => {
    expect((await call({ file: undefined }, { url: "/questions.json" })).answer.status).toBe(404);
    const missing = Object.assign(new Error("missing"), { code: "ENOENT" });
    expect((await call({ read: vi.fn(async () => Promise.reject(missing)) }, { url: "/questions.json" })).answer.status).toBe(404);
  });

  it("answers 500 when the file is not JSON", async () => {
    expect((await call({ read: vi.fn(async () => "{not json") }, { url: "/questions.json" })).answer.status).toBe(500);
  });

  it("only answers GET", async () => {
    expect((await call({}, { url: "/questions.json", method: "POST" })).answer.status).toBe(405);
  });
});
