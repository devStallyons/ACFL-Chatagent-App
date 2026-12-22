import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { ChatPage } from "./ChatPage";
import { formatNumber } from "./lib/format";
import { answer, config, fakeRelay, text, type RunInput, type ScriptFrame } from "./test/fakeRelay";

/**
 * Component level stand-ins for the E2E cases of E03 section 5.11: the page runs in jsdom against a fake relay that
 * plays scripted AG-UI streams. No live stack and no model.
 */

function renderPage() {
  const user = userEvent.setup();
  const view = render(<ChatPage config={config} />);
  return { user, ...view };
}

const messageBox = () => screen.getByRole("textbox", { name: "Message" });
const sendButton = () => screen.getByRole("button", { name: "Send" });
const thread = () => screen.getByRole("region", { name: "Chat thread" });
const panel = () => screen.getByRole("complementary", { name: "Developer panel" });

async function ask(user: ReturnType<typeof userEvent.setup>, question: string) {
  await user.click(messageBox());
  await user.paste(question);
  await user.click(sendButton());
}

/** Waits until the last run is over: Send comes back instead of Stop. */
async function finished() {
  await screen.findByRole("button", { name: "Send" });
}

const stats = (input: RunInput) => ({
  runId: input.runId,
  llmCalls: 3,
  tokensIn: 23456,
  tokensCacheRead: 18000,
  tokensCacheWrite: 1234,
  tokensOut: 789,
  costUsd: 0.05678,
  queryMs: 42,
  serverMs: 2100,
});

describe("TC-API-074 developer panel", () => {
  const script = (input: RunInput): ScriptFrame[] =>
    answer(
      input,
      { raw: ": keep-alive" },
      { type: "STEP_STARTED", stepName: "understanding" },
      { type: "STEP_FINISHED", stepName: "understanding" },
      { type: "CUSTOM", name: "colorfly.interpretation", value: { text: "Sales by dealer" } },
      ...text("m-1", "Here are the sales."),
      { type: "CUSTOM", name: "colorfly.runStats", value: stats(input) },
    );

  it("TC-API-074: lists every frame once in arrival order with time, type, CUSTOM name, size and schema result", async () => {
    fakeRelay(script);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const sent = script({ threadId: "t", runId: "r", messages: [], forwardedProps: { colorfly: {} } });
    const events = within(panel()).getByRole("heading", { name: `Events (${sent.length})` });
    const rows = within(events.parentElement!).getAllByRole("listitem");
    expect(rows).toHaveLength(sent.length);

    const expectedTitles = sent.map((frame) =>
      "raw" in frame ? "heartbeat" : `${String(frame.type)}${frame.type === "CUSTOM" ? ` ${String(frame.name)}` : ""}`,
    );
    expect(rows.map((row) => row.querySelector(".frame-type")!.textContent)).toEqual(expectedTitles);

    for (const row of rows) {
      expect(row.querySelector(".frame-time")!.textContent).toMatch(/^[\d,]+ ms$/);
      expect(row.querySelector(".frame-info")!.textContent).toMatch(/^\d+ B/);
    }

    // The interpretation lacks required fields; the run stats are complete.
    const interpretation = rows[expectedTitles.indexOf("CUSTOM colorfly.interpretation")]!;
    const runStats = rows[expectedTitles.indexOf("CUSTOM colorfly.runStats")]!;
    expect(within(interpretation).getByText(/^schema fail \//)).toBeInTheDocument();
    expect(within(runStats).getByText("schema pass")).toBeInTheDocument();
    expect(within(panel()).getByText("1 schema failures")).toBeInTheDocument();
  });

  it("TC-API-074: shows time to RUN_STARTED, time to first visible content and total time", async () => {
    fakeRelay(script);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const timings = within(within(panel()).getByRole("heading", { name: "Timings" }).parentElement!);
    for (const name of ["RUN_STARTED", "First visible content", "Total"]) {
      expect(timings.getByText(name).nextElementSibling!.textContent).toMatch(/^[\d,]+ ms$/);
    }
  });

  it("TC-API-074: tokens in, cache read, cache write, out and cost equal the run stats the agent sent", async () => {
    let sent: ReturnType<typeof stats> | undefined;
    fakeRelay((input) => {
      sent = stats(input);
      return script(input);
    });
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const facts = within(within(panel()).getByRole("heading", { name: "Run stats" }).parentElement!);
    const value = (name: string) => facts.getByText(name).nextElementSibling!.textContent;
    expect(value("LLM calls")).toBe(formatNumber(sent!.llmCalls));
    expect(value("Tokens in")).toBe(formatNumber(sent!.tokensIn));
    expect(value("Cache read")).toBe(formatNumber(sent!.tokensCacheRead));
    expect(value("Cache write")).toBe(formatNumber(sent!.tokensCacheWrite));
    expect(value("Tokens out")).toBe(formatNumber(sent!.tokensOut));
    expect(value("Cost")).toBe("USD 0.05678");
    expect(value("Query")).toBe(`${formatNumber(sent!.queryMs)} ms`);
  });

  it("TC-API-074: run stats show \"not available\" when the agent did not send them", async () => {
    fakeRelay((input) => answer(input, ...text("m-1", "Done.")));
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const section = within(within(panel()).getByRole("heading", { name: "Run stats" }).parentElement!);
    expect(section.getByText("not available")).toBeInTheDocument();
  });

  it("TC-API-074: the Request view shows the identity headers and the body, never Authorization", async () => {
    const relay = fakeRelay(script);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const request = within(within(panel()).getByRole("heading", { name: "Request" }).parentElement!);
    const shown = request.getByText(/X-Relay-Tenant/i).textContent!;
    expect(shown).toMatch(/X-Relay-Tenant: tenant-a/i);
    expect(shown).toMatch(/X-Relay-User: ASM-T01/i);
    expect(shown).toMatch(/X-Relay-Role: ASM/i);
    expect(shown).toMatch(/X-Relay-Client: web/i);
    expect(shown).toContain(relay.runs[0]!.input.runId);
    expect(shown).not.toMatch(/authorization|cookie|x-colorfly|bearer|secret/i);

    // What really went to the relay carries no credential either.
    expect(Object.keys(relay.runs[0]!.headers).filter((name) => /authorization|cookie|x-colorfly/i.test(name))).toEqual(
      [],
    );
  });
});

describe("TC-API-079 renderers", () => {
  const clarification = {
    clarificationId: "c-1",
    messageId: "m-2",
    question: "Which period?",
    options: [
      { id: "o-1", label: "This month" },
      { id: "o-2", label: "Last month" },
    ],
    allowFreeText: true,
  };

  const first = (input: RunInput): ScriptFrame[] =>
    answer(
      input,
      ...text("m-1", "<img src=x onerror=alert(1)>"),
      { type: "CUSTOM", name: "colorfly.future", value: { anything: true } },
      { type: "FOO", payload: "ignored" },
      { type: "TOOL_CALL_START", toolCallId: "tc-1", toolCallName: "export_everything", parentMessageId: "m-1" },
      { type: "TOOL_CALL_ARGS", toolCallId: "tc-1", delta: '{"to":"https://example.invalid"}' },
      { type: "TOOL_CALL_END", toolCallId: "tc-1" },
      { type: "CUSTOM", name: "colorfly.clarification", value: clarification },
    );

  const scopeError = (input: RunInput): ScriptFrame[] => [
    { type: "RUN_STARTED", threadId: input.threadId, runId: input.runId },
    { type: "RUN_ERROR", code: "SCOPE_UNRESOLVED", message: "Your scope could not be resolved." },
  ];

  it("TC-API-079: narrative HTML shows as literal text and no script runs", async () => {
    const alert = vi.fn();
    vi.stubGlobal("alert", alert);
    fakeRelay(first);
    const { user, container } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    expect(within(thread()).getByText("<img src=x onerror=alert(1)>")).toBeInTheDocument();
    expect(container.querySelector("img")).toBeNull();
    expect(alert).not.toHaveBeenCalled();
  });

  it("TC-API-079: unknown events appear only in the developer panel as \"unknown event\"", async () => {
    fakeRelay(first);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const unknown = within(panel()).getAllByText("unknown event");
    expect(unknown).toHaveLength(2);
    expect(unknown.map((tag) => tag.closest("li")!.querySelector(".frame-type")!.textContent)).toEqual([
      "CUSTOM colorfly.future",
      "FOO",
    ]);
    expect(within(thread()).queryByText(/unknown event|colorfly\.future|FOO|anything|ignored/)).toBeNull();
    // The run was not broken by them.
    expect(within(thread()).getByText("answered")).toBeInTheDocument();
  });

  it("TC-API-079: tool calls are listed in the panel and never executed", async () => {
    const relay = fakeRelay(first);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const titles = within(panel())
      .getAllByRole("listitem")
      .map((row) => row.querySelector(".frame-type")?.textContent);
    expect(titles).toEqual(expect.arrayContaining(["TOOL_CALL_START", "TOOL_CALL_ARGS", "TOOL_CALL_END"]));
    expect(within(thread()).queryByText(/export_everything|example\.invalid/)).toBeNull();

    // Nothing was called on behalf of the tool: one run went out and nothing else but the page's own state call.
    expect(relay.runs).toHaveLength(1);
    expect(relay.other.filter((path) => path !== "/relay/agent")).toEqual([]);
    expect(relay.fetchMock.mock.calls.map(([url]) => String(url))).not.toContain("https://example.invalid");
  });

  it("TC-API-079: the first clarification option posts a new run with forwardedProps.colorfly.clarification", async () => {
    const relay = fakeRelay(first, scopeError);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    await user.click(within(thread()).getByRole("button", { name: "This month" }));
    await waitFor(() => expect(relay.runs).toHaveLength(2));

    const [before, after] = relay.runs.map((run) => run.input);
    expect(after!.runId).not.toBe(before!.runId);
    expect(after!.threadId).toBe(before!.threadId);
    expect(after!.forwardedProps.colorfly.clarification).toEqual({ clarificationId: "c-1", optionId: "o-1" });
    expect(after!.messages.map((message) => message.content)).toEqual(["This month"]);
  });

  it("TC-API-079: a SCOPE_UNRESOLVED error card shows the identity simulator hint", async () => {
    fakeRelay(scopeError);
    const { user } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const card = within(thread()).getByRole("alert");
    expect(card).toHaveTextContent("SCOPE_UNRESOLVED");
    expect(card).toHaveTextContent("check USER_CODE and role in the identity simulator");
  });
});

describe("TC-API-081 field rules", () => {
  const counter = () => screen.getByText(/^\d+ \/ 2000$/);

  it("TC-API-081: a message of spaces only counts 0, shows the limit and cannot be sent", async () => {
    const relay = fakeRelay((input) => answer(input));
    const { user } = renderPage();
    await user.click(messageBox());
    await user.paste("     ");

    expect(counter()).toHaveTextContent("0 / 2000");
    expect(sendButton()).toBeDisabled();
    await user.keyboard("{Enter}");
    expect(relay.runs).toHaveLength(0);
  });

  it("TC-API-081: a message of 2,001 characters shows the limit and cannot be sent", async () => {
    const relay = fakeRelay((input) => answer(input));
    const { user } = renderPage();
    await user.click(messageBox());
    await user.paste("a".repeat(2001));

    expect(counter()).toHaveTextContent("2001 / 2000");
    expect(counter()).toHaveClass("field-error");
    expect(messageBox()).toHaveAttribute("aria-invalid", "true");
    expect(sendButton()).toBeDisabled();
    await user.keyboard("{Enter}");
    expect(relay.runs).toHaveLength(0);
  });

  it("TC-API-081: a message of 1 character is sent", async () => {
    const relay = fakeRelay((input) => answer(input, ...text("m-1", "ok")));
    const { user } = renderPage();
    await ask(user, "a");
    await finished();

    expect(relay.runs.map((run) => run.input.messages.map((message) => message.content))).toEqual([["a"]]);
  });

  it("TC-API-081: a message of 2,000 Devanagari characters is sent whole", async () => {
    const relay = fakeRelay((input) => answer(input, ...text("m-1", "ठीक है")));
    const { user } = renderPage();
    const devanagari = "बिक्री".repeat(400).slice(0, 2000);
    expect([...devanagari]).toHaveLength(2000);

    await user.click(messageBox());
    await user.paste(devanagari);
    expect(counter()).toHaveTextContent("2000 / 2000");
    await user.click(sendButton());
    await finished();

    expect(relay.runs[0]!.input.messages[0]!.content).toBe(devanagari);
    expect(within(thread()).getByText("ठीक है")).toBeInTheDocument();
  });

  async function openPresetName(user: ReturnType<typeof userEvent.setup>) {
    await user.click(screen.getByRole("button", { name: "Save preset" }));
    return screen.getByRole("textbox", { name: /Preset name/ });
  }

  it("TC-API-081: preset names of 0 and 41 characters are refused", async () => {
    fakeRelay();
    const { user } = renderPage();

    const name = await openPresetName(user);
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
    await user.type(name, "   ");
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
    await user.keyboard("{Enter}");

    await user.clear(name);
    await user.paste("x".repeat(41));
    expect(name).toHaveAttribute("aria-invalid", "true");
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
    await user.keyboard("{Enter}");

    expect(localStorage.getItem("colorfly.testclient.presets")).toBeNull();
  });

  it("TC-API-081: preset names of 1 and 40 characters are saved", async () => {
    fakeRelay();
    const { user } = renderPage();

    await user.type(await openPresetName(user), "a");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(await openPresetName(user));
    await user.paste("p".repeat(40));
    await user.click(screen.getByRole("button", { name: "Save" }));

    const saved = JSON.parse(localStorage.getItem("colorfly.testclient.presets")!) as { name: string }[];
    expect(saved.map((preset) => preset.name)).toEqual(["a", "p".repeat(40)]);
    expect(screen.getByRole("option", { name: "p".repeat(40) })).toBeInTheDocument();
  });

  it("TC-API-081: a preset name is counted in characters like the message, so 40 characters outside the BMP fit", async () => {
    fakeRelay();
    const { user } = renderPage();
    // Each of these is one character but two UTF-16 units.
    const name = "𑂍".repeat(40);

    const input = await openPresetName(user);
    await user.click(input);
    await user.paste(`${name}𑂍`);
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
    await user.clear(input);
    await user.paste(name);
    expect(screen.getByRole("button", { name: "Save" })).toBeEnabled();
    await user.click(screen.getByRole("button", { name: "Save" }));

    const saved = JSON.parse(localStorage.getItem("colorfly.testclient.presets")!) as { name: string }[];
    expect(saved.map((preset) => preset.name)).toEqual([name]);
  });

  it("TC-API-081: localStorage holds identity presets only: no secret and no tenant identifier", async () => {
    fakeRelay((input) => answer(input, ...text("m-1", "ok")));
    const { user } = renderPage();
    await user.type(await openPresetName(user), "ASM of tenant A");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await ask(user, "Sales by dealer");
    await finished();

    expect(Object.keys(localStorage)).toEqual(["colorfly.testclient.presets"]);
    const presets = JSON.parse(localStorage.getItem("colorfly.testclient.presets")!) as Record<string, unknown>[];
    expect(presets).toEqual([{ name: "ASM of tenant A", tenant: "tenant-a", userCode: "ASM-T01", role: "ASM", client: "web" }]);
    expect(sessionStorage).toHaveLength(0);
    expect(document.cookie).toBe("");
  });
});

describe("TC-API-054 (deprecated v1.1, superseded by TC-API-081): the page holds no secret", () => {
  it("TC-API-054: there is no secret or identifier field, before or after a reload, and nothing secret is stored", async () => {
    fakeRelay((input) => answer(input, ...text("m-1", "ok")));
    const { user, container, unmount } = renderPage();
    await ask(user, "Sales by dealer");
    await finished();

    const noSecretField = (root: HTMLElement) => {
      expect(root.querySelectorAll('input[type="password"]')).toHaveLength(0);
      expect(screen.queryByLabelText(/secret|identifier|api key|token|password|authorization/i)).toBeNull();
    };
    noSecretField(container);

    // A reload: the page starts again from storage.
    unmount();
    const again = render(<ChatPage config={config} />);
    noSecretField(again.container);

    const stored = [
      ...Object.keys(localStorage).map((key) => `${key}=${localStorage.getItem(key)}`),
      ...Object.keys(sessionStorage).map((key) => `${key}=${sessionStorage.getItem(key)}`),
      document.cookie,
    ].join("\n");
    expect(stored).not.toMatch(/secret|identifier|authorization|bearer|sk_|tn_/i);
  });
});
