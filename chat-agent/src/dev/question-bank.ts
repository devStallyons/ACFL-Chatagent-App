// GET /questions.json on the dev server: the question bank of this machine (CHAT_AGENT_QUESTION_BANK, a file under
// .local mounted read-only by compose). It holds client questions, so it is never part of the source or a build: only
// the dev server reads it, and only for a caller whose relay session cookie is valid. The dev server may listen on a
// LAN address (CHAT_AGENT_BIND), so the check asks the relay with nothing but that cookie and the browser's host.
import { readFile as readFileFromDisk } from "node:fs/promises";
import { request as httpRequest } from "node:http";
import { questionBankUrl, toQuestions } from "../lib/questions";

/** Asks the relay whether the cookie belongs to a signed-in user; resolves with the status of GET /relay/session. */
export type SessionCheck = (cookie: string, host: string) => Promise<number>;

interface Request {
  url?: string;
  method?: string;
  headers: Record<string, string | string[] | undefined>;
}

interface Response {
  statusCode: number;
  setHeader(name: string, value: string): unknown;
  end(body?: string): unknown;
}

interface Options {
  /** Path of the bank file; undefined when this machine has none. */
  file: string | undefined;
  checkSession: SessionCheck;
  readFile?: (file: string) => Promise<string>;
}

function header(request: Request, name: string): string {
  const value = request.headers[name];
  return Array.isArray(value) ? value.join("; ") : (value ?? "");
}

function answer(response: Response, status: number, body?: unknown) {
  response.statusCode = status;
  response.setHeader("Cache-Control", "no-store");
  if (body === undefined) {
    response.end();
    return;
  }
  response.setHeader("Content-Type", "application/json; charset=utf-8");
  response.end(JSON.stringify(body));
}

/** The connect middleware of the route; every other path goes to next(). */
export function questionBankMiddleware({ file, checkSession, readFile = (path) => readFileFromDisk(path, "utf8") }: Options) {
  return async (request: Request, response: Response, next: () => void) => {
    if ((request.url ?? "").split("?", 1)[0] !== questionBankUrl) {
      next();
      return;
    }
    if (request.method !== "GET") {
      answer(response, 405);
      return;
    }

    let session: number;
    try {
      session = await checkSession(header(request, "cookie"), header(request, "host"));
    } catch {
      answer(response, 502);
      return;
    }
    if (session !== 200) {
      answer(response, 401);
      return;
    }

    if (!file) {
      answer(response, 404);
      return;
    }
    let text: string;
    try {
      text = await readFile(file);
    } catch (error) {
      answer(response, (error as { code?: string }).code === "ENOENT" ? 404 : 500);
      return;
    }
    try {
      answer(response, 200, { questions: toQuestions(JSON.parse(text)) });
    } catch {
      answer(response, 500);
    }
  };
}

/** Asks the relay at relayUrl, like the /relay proxy does: same host header, and no identity header at all. */
export function relaySessionCheck(relayUrl: string): SessionCheck {
  return (cookie, host) =>
    new Promise((resolve, reject) => {
      const call = httpRequest(
        new URL("/relay/session", relayUrl),
        { method: "GET", headers: { ...(cookie ? { cookie } : {}), ...(host ? { host } : {}) }, timeout: 5000 },
        (reply) => {
          reply.resume();
          resolve(reply.statusCode ?? 0);
        },
      );
      call.on("timeout", () => call.destroy(new Error("The relay did not answer in time.")));
      call.on("error", reject);
      call.end();
    });
}
