import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { App } from "./App";
import { fakeTranscript, installFakeMicrophone, installFakeRelay, knownUser, storedThread, textAnswer, type FakeRelay } from "./test-relay";

let relay: FakeRelay;

beforeEach(() => {
  relay = installFakeRelay();
  // These tests check what an answer contains, so answers appear at once instead of being typed out (MessageView.test).
  vi.stubGlobal("matchMedia", (query: string) => ({ matches: query === "(prefers-reduced-motion: reduce)" }));
});

async function openLogin() {
  render(<App />);
  await screen.findByRole("heading", { name: "Sign in to Colorfly Assistant" });
  // The tenant list arrives from the relay.
  await screen.findByRole("option", { name: "Synthetic tenant A" });
}

async function signIn(user: ReturnType<typeof userEvent.setup>) {
  await openLogin();
  await user.type(screen.getByLabelText("Email"), knownUser.email);
  await user.type(screen.getByLabelText("Password"), knownUser.password);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await screen.findByRole("button", { name: "New chat" });
}

describe("login screen", () => {
  it("is shown when nobody is signed in", async () => {
    await openLogin();
    expect(relay.calls).toContain("GET /relay/session");
  });

  it("offers only the companies that can sign in", async () => {
    await openLogin();
    const company = screen.getByLabelText("Company");
    expect(within(company).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Synthetic tenant A",
      "Synthetic tenant B",
    ]);
  });

  it("asks for both fields when they are empty", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(screen.getByText("Enter your email address.")).toBeInTheDocument();
    expect(screen.getByText("Enter your password.")).toBeInTheDocument();
    expect(screen.getByLabelText("Email")).toHaveAttribute("aria-invalid", "true");
    expect(relay.calls).not.toContain("POST /relay/login");
  });

  it("rejects an email address without a domain", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.type(screen.getByLabelText("Email"), "priya");
    await user.type(screen.getByLabelText("Password"), "secret123");
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(screen.getByText("Enter a valid email address, like name@company.com.")).toBeInTheDocument();
  });

  it("shows the relay's answer to a wrong password and keeps the email", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.type(screen.getByLabelText("Email"), knownUser.email);
    await user.type(screen.getByLabelText("Password"), "wrong");
    await user.click(screen.getByRole("button", { name: "Sign in" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The email address or password is wrong.");
    expect(screen.getByLabelText("Email")).toHaveValue(knownUser.email);
    expect(screen.getByLabelText("Password")).toHaveValue("");
  });

  it("shows why a role cannot sign in", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.type(screen.getByLabelText("Email"), "fake-acc@example.invalid");
    await user.type(screen.getByLabelText("Password"), "whatever");
    await user.click(screen.getByRole("button", { name: "Sign in" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The portal role 'Accountant' cannot use the agent yet.");
  });

  it("says so when the sign-in service cannot be reached", async () => {
    relay.down = true;
    render(<App />);
    expect(await screen.findByRole("alert")).toHaveTextContent(/cannot reach the sign-in service/i);
  });

  it("shows and hides the password", async () => {
    const user = userEvent.setup();
    await openLogin();
    const password = screen.getByLabelText("Password");
    expect(password).toHaveAttribute("type", "password");
    await user.click(screen.getByRole("button", { name: "Show password" }));
    expect(password).toHaveAttribute("type", "text");
  });

  it("warns when Caps Lock is on in the password field", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.click(screen.getByLabelText("Password"));
    await user.keyboard("{CapsLock}A");
    expect(screen.getByText("Caps Lock is on.")).toBeInTheDocument();
  });

  it("switches the theme and remembers it", async () => {
    const user = userEvent.setup();
    await openLogin();
    await user.click(screen.getByRole("radio", { name: "Dark theme" }));
    expect(document.documentElement.style.colorScheme).toBe("dark");
    expect(localStorage.getItem("colorfly-chat-theme")).toBe("dark");
  });
});

describe("chat screen", () => {
  it("opens after signing in with the user's name, role and company", async () => {
    const user = userEvent.setup();
    await signIn(user);
    expect(screen.getByRole("heading", { name: /Priya/ })).toBeInTheDocument();
    expect(screen.getByText("ASM · Synthetic tenant A")).toBeInTheDocument();
    expect(relay.calls).toContain("POST /relay/login");
  });

  it("opens straight away when a session is still valid", async () => {
    relay.signedIn = true;
    render(<App />);
    expect(await screen.findByRole("button", { name: "New chat" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Sign in to Colorfly Assistant" })).not.toBeInTheDocument();
  });

  it("asks the agent and shows its streamed answer", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push(textAnswer("Net sales were ₹4.82 Cr last month."));

    await user.type(screen.getByLabelText("Message"), "Total sales last month?");
    await user.click(screen.getByRole("button", { name: "Send message" }));

    const log = screen.getByRole("log");
    expect(within(log).getByText("Total sales last month?")).toBeInTheDocument();
    expect(await within(log).findByText("Net sales were ₹4.82 Cr last month.")).toBeInTheDocument();
    expect(within(log).getByText("Net sales of your area")).toBeInTheDocument();
    expect(screen.getByText("Data as of 14-Dec-2026")).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Send message" })).toBeInTheDocument();
    expect(screen.getByLabelText("Message")).toHaveValue("");

    const body = relay.runs[0]!;
    expect(body.threadId).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(body.runId).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(body.messages).toEqual([expect.objectContaining({ role: "user", content: "Total sales last month?" })]);
    expect(body.forwardedProps).toEqual({ colorfly: { inputMode: "text" } });
  });

  it("keeps one thread per chat and starts a new one for a new chat", async () => {
    const user = userEvent.setup();
    await signIn(user);

    await user.type(screen.getByLabelText("Message"), "First{Enter}");
    await screen.findByRole("button", { name: "Send message" });
    await user.type(screen.getByLabelText("Message"), "Second{Enter}");
    await screen.findByRole("button", { name: "Send message" });
    await user.click(screen.getByRole("button", { name: "New chat" }));
    await user.type(screen.getByLabelText("Message"), "Third{Enter}");
    await screen.findByRole("button", { name: "Send message" });

    const [first, second, third] = relay.runs;
    expect(second!.threadId).toBe(first!.threadId);
    expect(third!.threadId).not.toBe(first!.threadId);
    expect(new Set(relay.runs.map((r) => r.runId)).size).toBe(3);
    expect(screen.getByRole("button", { name: "First" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Third" })).toBeInTheDocument();
  });

  it("shows tables and charts of the answer", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push([
      { type: "RUN_STARTED" },
      {
        type: "CUSTOM",
        name: "colorfly.table",
        value: {
          title: "Net sales by region",
          columns: [
            { name: "region", label: "Region", type: "string", format: "text", unit: null, masked: false, role: "dimension" },
            { name: "net", label: "Net sales", type: "decimal", format: "currency_inr", unit: "INR", displayScale: "Cr", masked: false, role: "measure" },
          ],
          rows: [
            ["North", 16_400_000],
            ["West", 13_100_000],
          ],
          totalRows: 2,
          truncated: false,
          page: { offset: 0, size: 2, hasMore: false },
        },
      },
      {
        type: "CUSTOM",
        name: "colorfly.chart",
        value: {
          kind: "bar",
          title: "Share by region",
          x: { field: "region", label: "Region", type: "category", values: ["North", "West"] },
          y: [{ field: "share", label: "Share", format: "percent", unit: null }],
          series: [{ key: "s", label: "Share", yField: "share", data: [0.34, 0.27] }],
          altText: "North has the largest share.",
        },
      },
      { type: "RUN_FINISHED" },
    ]);

    await user.type(screen.getByLabelText("Message"), "Sales by region{Enter}");

    expect(await screen.findByRole("table")).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Net sales (₹ Cr)" })).toBeInTheDocument();
    expect(screen.getByRole("cell", { name: "1.64" })).toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Share by region" })).toBeInTheDocument();
    expect(screen.getByText("34.0%")).toBeInTheDocument();
  });

  it("stops an answer and asks the agent to cancel the run", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push([{ type: "RUN_STARTED" }, { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "Working on" }]);

    await user.type(screen.getByLabelText("Message"), "Sales today{Enter}");
    expect(await screen.findByText("Working on")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Stop answer" }));

    expect(within(screen.getByRole("log")).getByText("You stopped this answer.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Send message" })).toBeInTheDocument();
    expect(relay.calls).toContain(`POST /relay/v1/agent/runs/${String(relay.runs[0]!.runId)}/cancel`);
  });

  it("shows the agent's error", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push([{ type: "RUN_STARTED" }, { type: "RUN_ERROR", code: "SCOPE_EMPTY", message: "No dealers are assigned to you." }]);

    await user.type(screen.getByLabelText("Message"), "Sales{Enter}");

    expect(await within(screen.getByRole("log")).findByRole("alert")).toHaveTextContent("No dealers are assigned to you.");
  });

  it("shows why the agent refused the question", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.refuseNextRun = { status: 409, code: "THREAD_BUSY", message: "This chat is still answering another question." };

    await user.type(screen.getByLabelText("Message"), "Sales{Enter}");

    expect(await within(screen.getByRole("log")).findByRole("alert")).toHaveTextContent(
      "This chat is still answering another question.",
    );
    expect(await screen.findByRole("button", { name: "Send message" })).toBeInTheDocument();
  });

  it("answers a clarification with an option", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push([
      { type: "RUN_STARTED" },
      {
        type: "CUSTOM",
        name: "colorfly.clarification",
        value: {
          clarificationId: "clar-1",
          messageId: "m1",
          question: "Which month do you mean?",
          options: [
            { id: "nov", label: "November 2026" },
            { id: "dec", label: "December 2026" },
          ],
          allowFreeText: true,
        },
      },
      { type: "RUN_FINISHED" },
    ]);

    await user.type(screen.getByLabelText("Message"), "Sales last month{Enter}");
    await user.click(await screen.findByRole("button", { name: "November 2026" }));

    expect(relay.runs[1]).toMatchObject({
      threadId: relay.runs[0]!.threadId,
      messages: [expect.objectContaining({ content: "November 2026" })],
      forwardedProps: { colorfly: { inputMode: "text", clarification: { clarificationId: "clar-1", optionId: "nov" } } },
    });
    expect(screen.getByRole("button", { name: "December 2026" })).toBeDisabled();
  });

  it("sends typed text as the answer to an open clarification", async () => {
    const user = userEvent.setup();
    await signIn(user);
    relay.answers.push([
      { type: "RUN_STARTED" },
      {
        type: "CUSTOM",
        name: "colorfly.clarification",
        value: { clarificationId: "clar-2", messageId: "m1", question: "Which dealer?", options: [], allowFreeText: true },
      },
      { type: "RUN_FINISHED" },
    ]);

    await user.type(screen.getByLabelText("Message"), "Stock of my dealer{Enter}");
    await screen.findByText("Which dealer?");
    await screen.findByRole("button", { name: "Send message" });
    await user.type(screen.getByLabelText("Message"), "Shree Colour House{Enter}");

    expect(relay.runs[1]).toMatchObject({
      forwardedProps: { colorfly: { clarification: { clarificationId: "clar-2", optionId: null } } },
    });
  });

  it("sends feedback for the run of the answer", async () => {
    const user = userEvent.setup();
    await signIn(user);

    await user.type(screen.getByLabelText("Message"), "Sales{Enter}");
    await user.click(await screen.findByRole("button", { name: "Good answer" }));

    expect(await screen.findByText("Thanks for the feedback")).toBeInTheDocument();
    expect(relay.feedback).toEqual([{ runId: relay.runs[0]!.runId, rating: "up" }]);
  });

  it("sends a suggested question", async () => {
    const user = userEvent.setup();
    await signIn(user);

    const list = screen.getByRole("list", { name: "Suggested questions" });
    await user.click(within(list).getByRole("button", { name: /What were total sales last month\?/ }));

    expect(within(screen.getByRole("log")).getByText("What were total sales last month?")).toBeInTheDocument();
    expect(relay.runs[0]!.messages).toEqual([expect.objectContaining({ content: "What were total sales last month?" })]);
  });

  describe("with a question bank on this machine", () => {
    // Made-up entries: the real bank holds client questions and stays in .local.
    const bank = [
      { id: "QB-T01", question: "Activation of my area this month?", language: "en", role: "ASM", intent: "MTD", goldenCandidate: true },
      { id: "QB-T02", question: "Which dealers sold nothing this week?", language: "en", role: "ASM", intent: "Inactive", goldenCandidate: true },
      { id: "QB-T03", question: "mere area ka stock kitna hai?", language: "hinglish", role: "ASM", intent: "Stock", goldenCandidate: false },
      { id: "QB-T04", question: "Branch activation vs last month", language: "en", role: "SH", intent: "Growth", goldenCandidate: true },
      { id: "QB-T05", question: "मेरी बिक्री कितनी हुई?", language: "hi", role: "DEALER", intent: "Own sales", goldenCandidate: true },
    ];

    beforeEach(() => {
      relay.questions = bank;
    });

    it("suggests the bank's questions for the user's role and sends one", async () => {
      const user = userEvent.setup();
      await signIn(user);

      const list = screen.getByRole("list", { name: "Suggested questions" });
      await within(list).findByRole("button", { name: /Activation of my area this month\?/ });
      expect(within(list).getAllByRole("button").map((b) => b.textContent)).toEqual([
        expect.stringContaining("Activation of my area this month?"),
        expect.stringContaining("Which dealers sold nothing this week?"),
        expect.stringContaining("mere area ka stock kitna hai?"),
      ]);
      expect(within(list).queryByText("What were total sales last month?")).not.toBeInTheDocument();

      await user.click(within(list).getByRole("button", { name: /Which dealers sold nothing this week\?/ }));
      expect(relay.runs[0]!.messages).toEqual([expect.objectContaining({ content: "Which dealers sold nothing this week?" })]);
    });

    it("finds a question in the panel and puts it in the box without sending it", async () => {
      const user = userEvent.setup();
      await signIn(user);

      await user.click(await screen.findByRole("button", { name: "Questions" }));
      const panel = screen.getByRole("dialog", { name: "Question bank" });
      // The user's role and golden candidates by default.
      expect(within(panel).getByLabelText("Role")).toHaveValue("ASM");
      expect(within(panel).getByRole("status")).toHaveTextContent("2 questions");

      await user.click(within(panel).getByLabelText("Golden candidates only"));
      expect(within(panel).getByRole("status")).toHaveTextContent("3 questions");

      await user.selectOptions(within(panel).getByLabelText("Role"), "");
      await user.selectOptions(within(panel).getByLabelText("Language"), "hi");
      expect(within(panel).getByRole("status")).toHaveTextContent("1 question");
      const hindi = within(panel).getByRole("button", { name: /मेरी बिक्री कितनी हुई\?/ });
      expect(hindi).toHaveTextContent("DEALER");

      await user.selectOptions(within(panel).getByLabelText("Language"), "");
      await user.type(within(panel).getByLabelText("Search"), "branch");
      await user.click(within(panel).getByRole("button", { name: /Branch activation vs last month/ }));

      expect(screen.getByLabelText("Message")).toHaveValue("Branch activation vs last month");
      expect(screen.getByLabelText("Message")).toHaveFocus();
      expect(relay.runs).toEqual([]);
      expect(screen.queryByRole("dialog", { name: "Question bank" })).not.toBeInTheDocument();
    });

    it("says so when no question matches", async () => {
      const user = userEvent.setup();
      await signIn(user);
      await user.click(await screen.findByRole("button", { name: "Questions" }));
      const panel = screen.getByRole("dialog", { name: "Question bank" });
      await user.type(within(panel).getByLabelText("Search"), "zzz");
      expect(within(panel).getByRole("status")).toHaveTextContent("No question matches the filters.");
      await user.click(within(panel).getByRole("button", { name: "Close" }));
      expect(screen.queryByRole("dialog", { name: "Question bank" })).not.toBeInTheDocument();
    });
  });

  it("keeps the example questions and offers no panel when there is no question bank", async () => {
    const user = userEvent.setup();
    await signIn(user);
    expect(within(screen.getByRole("list", { name: "Suggested questions" })).getByText("What were total sales last month?")).toBeInTheDocument();
    expect(relay.calls).toContain("GET /questions.json");
    expect(screen.queryByRole("button", { name: "Questions" })).not.toBeInTheDocument();
  });

  it("hides and shows the sidebar", async () => {
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Hide sidebar" }));
    expect(screen.getByRole("button", { name: "Show sidebar" })).toBeInTheDocument();
  });

  it("signs out at the relay and returns to the login screen", async () => {
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Sign out" }));
    expect(await screen.findByRole("heading", { name: "Sign in to Colorfly Assistant" })).toBeInTheDocument();
    expect(relay.calls).toContain("POST /relay/logout");
    expect(relay.signedIn).toBe(false);
  });
});

describe("chat history", () => {
  beforeEach(() => {
    relay.threads = [
      storedThread("t-new", "Stock of my dealers", "2026-12-16T09:00:00Z", "Stock is 420 units."),
      storedThread("t-old", "Activation this month", "2026-12-10T09:00:00Z", "Activation was 1,240 units."),
    ];
  });

  const titles = () =>
    within(screen.getByRole("navigation", { name: "Conversations" }))
      .getAllByRole("button", { name: /^(Stock of my dealers|Activation this month|And last month\?)$/ })
      .map((b) => b.textContent);

  it("lists the user's earlier chats after signing in, latest first", async () => {
    const user = userEvent.setup();
    await signIn(user);
    await screen.findByRole("button", { name: "Activation this month" });
    expect(titles()).toEqual(["Stock of my dealers", "Activation this month"]);
    expect(relay.calls).toContain("GET /relay/v1/threads?limit=50");
  });

  it("opens an earlier chat and continues it on the same thread", async () => {
    const user = userEvent.setup();
    await signIn(user);
    await user.click(await screen.findByRole("button", { name: "Activation this month" }));

    const log = screen.getByRole("log");
    expect(await within(log).findByText("Activation was 1,240 units.")).toBeInTheDocument();
    expect(within(log).getByText("Activation this month")).toBeInTheDocument();

    relay.answers.push(textAnswer("Last month it was 1,100 units."));
    await user.type(screen.getByLabelText("Message"), "And last month?{Enter}");
    expect(await within(log).findByText("Last month it was 1,100 units.")).toBeInTheDocument();
    expect(relay.runs[0]!.threadId).toBe("t-old");
    expect(titles()).toEqual(["Activation this month", "Stock of my dealers"]);
  });

  it("loads a chat only once", async () => {
    const user = userEvent.setup();
    await signIn(user);
    await user.click(await screen.findByRole("button", { name: "Activation this month" }));
    await screen.findByText("Activation was 1,240 units.");
    await user.click(screen.getByRole("button", { name: "Stock of my dealers" }));
    await screen.findByText("Stock is 420 units.");
    await user.click(screen.getByRole("button", { name: "Activation this month" }));
    await screen.findByText("Activation was 1,240 units.");
    expect(relay.calls.filter((c) => c.startsWith("GET /relay/v1/threads/t-old/messages"))).toHaveLength(1);
  });

  it("deletes a chat after asking, and leaves it when the user cancels", async () => {
    const user = userEvent.setup();
    await signIn(user);
    await user.click(await screen.findByRole("button", { name: "Activation this month" }));
    await screen.findByText("Activation was 1,240 units.");

    await user.click(screen.getByRole("button", { name: "Delete chat Activation this month" }));
    expect(screen.getByText("Delete this chat?")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Cancel" }));
    expect(relay.deleted).toEqual([]);

    await user.click(screen.getByRole("button", { name: "Delete chat Activation this month" }));
    await user.click(screen.getByRole("button", { name: "Delete" }));
    expect(relay.deleted).toEqual(["t-old"]);
    expect(screen.queryByRole("button", { name: "Activation this month" })).not.toBeInTheDocument();
    // The open chat was the deleted one: back to an empty chat.
    expect(screen.getByRole("heading", { name: /Priya/ })).toBeInTheDocument();
  });

  it("shows older chats on request", async () => {
    relay.threadPageSize = 1;
    const user = userEvent.setup();
    await signIn(user);
    await screen.findByRole("button", { name: "Stock of my dealers" });
    expect(screen.queryByRole("button", { name: "Activation this month" })).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Show older chats" }));
    expect(await screen.findByRole("button", { name: "Activation this month" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Show older chats" })).not.toBeInTheDocument();
  });

  it("says so when the list cannot be loaded, and tries again", async () => {
    relay.threadsDown = true;
    const user = userEvent.setup();
    await signIn(user);
    expect(await screen.findByText("Could not load your earlier chats.")).toBeInTheDocument();

    relay.threadsDown = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("button", { name: "Activation this month" })).toBeInTheDocument();
  });

  describe("after a reload", () => {
    const chatTitle = () => document.querySelector(".chat-title")?.textContent;

    it("keeps the open chat in the address, and a new chat clears it", async () => {
      const user = userEvent.setup();
      await signIn(user);
      await user.click(await screen.findByRole("button", { name: "Activation this month" }));
      await screen.findByText("Activation was 1,240 units.");
      expect(location.search).toBe("?chat=t-old");

      await user.click(screen.getByRole("button", { name: "New chat" }));
      expect(location.search).toBe("");
    });

    it("puts a new chat in the address once it is asked", async () => {
      const user = userEvent.setup();
      await signIn(user);
      relay.answers.push(textAnswer("Sales were 3.2 crore."));
      await user.type(screen.getByLabelText("Message"), "Sales this month?{Enter}");
      await screen.findByText("Sales were 3.2 crore.");
      expect(location.search).toBe(`?chat=${String(relay.runs[0]!.threadId)}`);
    });

    it("opens the chat of the address again", async () => {
      history.replaceState(null, "", "/?chat=t-old");
      relay.signedIn = true;
      render(<App />);

      const log = await screen.findByRole("log");
      expect(await within(log).findByText("Activation was 1,240 units.")).toBeInTheDocument();
      expect(chatTitle()).toBe("Activation this month");
      expect(await screen.findByRole("button", { name: "Stock of my dealers" })).toBeInTheDocument();
      expect(titles()).toEqual(["Stock of my dealers", "Activation this month"]);
      expect(relay.calls.filter((c) => c.startsWith("GET /relay/v1/threads/t-old/messages"))).toHaveLength(1);

      relay.answers.push(textAnswer("Last month it was 1,100 units."));
      const user = userEvent.setup();
      await user.type(screen.getByLabelText("Message"), "And last month?{Enter}");
      await screen.findByText("Last month it was 1,100 units.");
      expect(relay.runs[0]!.threadId).toBe("t-old");
    });

    it("opens a chat of the address that is older than the first page of the list", async () => {
      relay.threadPageSize = 1;
      history.replaceState(null, "", "/?chat=t-old");
      relay.signedIn = true;
      render(<App />);

      expect(await screen.findByText("Activation was 1,240 units.")).toBeInTheDocument();
      expect(chatTitle()).toBe("Activation this month");
      await screen.findByRole("button", { name: "Show older chats" });
      expect(titles()).toEqual(["Stock of my dealers", "Activation this month"]);
    });

    it("starts a new chat when the chat of the address is gone", async () => {
      history.replaceState(null, "", "/?chat=t-gone");
      relay.signedIn = true;
      render(<App />);

      expect(await screen.findByText("This chat is no longer available.")).toBeInTheDocument();
      expect(location.search).toBe("");
      expect(chatTitle()).toBe("New chat");
      expect(screen.getByRole("heading", { name: /Priya/ })).toBeInTheDocument();
    });

    it("ignores a chat id that is not one", async () => {
      history.replaceState(null, "", `/?chat=${encodeURIComponent("../../v1/admin")}`);
      relay.signedIn = true;
      render(<App />);

      expect(await screen.findByRole("heading", { name: /Priya/ })).toBeInTheDocument();
      expect(relay.calls.some((c) => c.includes("/messages"))).toBe(false);
    });

    it("forgets the open chat when signing out", async () => {
      const user = userEvent.setup();
      await signIn(user);
      await user.click(await screen.findByRole("button", { name: "Activation this month" }));
      await screen.findByText("Activation was 1,240 units.");

      await user.click(screen.getByRole("button", { name: "Sign out" }));
      await screen.findByRole("heading", { name: "Sign in to Colorfly Assistant" });
      expect(location.search).toBe("");
    });
  });

  it("drops a chat that is gone at the agent", async () => {
    const user = userEvent.setup();
    await signIn(user);
    const item = await screen.findByRole("button", { name: "Activation this month" });
    relay.threads = relay.threads.filter((t) => t.threadId !== "t-old");

    await user.click(item);
    expect(await screen.findByText("This chat is no longer available.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Activation this month" })).not.toBeInTheDocument();
  });
});

describe("voice input", () => {
  it("puts the spoken question in the box, sends nothing by itself, and sends it as voice", async () => {
    const mic = installFakeMicrophone();
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Start voice input" }));
    expect(mic.recorders[0]!.mimeType).toBe("audio/webm;codecs=opus");
    expect(screen.getByText("Listening…")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Stop voice input" }));

    expect(await screen.findByDisplayValue(fakeTranscript.text)).toBeInTheDocument();
    expect(mic.stoppedTracks).toBe(1);
    expect(relay.voice).toHaveLength(1);
    expect((relay.voice[0]!.get("audio") as File).name).toBe("question.webm");
    expect(relay.runs).toHaveLength(0);

    // The user may correct the text before sending; it still came from voice.
    await user.type(screen.getByLabelText("Message"), " please");
    await user.click(screen.getByRole("button", { name: "Send message" }));
    await within(screen.getByRole("log")).findByText("No answer was scripted.");
    expect(relay.runs[0]!.messages).toEqual([expect.objectContaining({ content: `${fakeTranscript.text} please` })]);
    expect(relay.runs[0]!.forwardedProps).toEqual({ colorfly: { inputMode: "voice" } });

    // The next question is typed again.
    await user.type(screen.getByLabelText("Message"), "And last month?{Enter}");
    await within(screen.getByRole("log")).findByText("And last month?");
    expect(relay.runs[1]!.forwardedProps).toEqual({ colorfly: { inputMode: "text" } });
  });

  it("asks the user to check a transcript of low confidence", async () => {
    installFakeMicrophone();
    relay.transcript = { ...fakeTranscript, confidence: 0.41, lowConfidence: true };
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Start voice input" }));
    await user.click(screen.getByRole("button", { name: "Stop voice input" }));

    expect(await screen.findByText("Check the text before sending: it may not be what you said.")).toBeInTheDocument();
  });

  it("shows the agent's reason when it cannot transcribe, and keeps what was typed", async () => {
    installFakeMicrophone();
    relay.refuseNextVoice = { status: 503, code: "STT_UNAVAILABLE", message: "Voice is not available right now. Please type your question." };
    const user = userEvent.setup();
    await signIn(user);
    await user.type(screen.getByLabelText("Message"), "Sales");

    await user.click(screen.getByRole("button", { name: "Start voice input" }));
    await user.click(screen.getByRole("button", { name: "Stop voice input" }));

    expect(await screen.findByText("Voice is not available right now. Please type your question.")).toBeInTheDocument();
    expect(screen.getByLabelText("Message")).toHaveValue("Sales");
    expect(screen.getByRole("button", { name: "Start voice input" })).toBeEnabled();
  });

  it("says so when the microphone is refused", async () => {
    const mic = installFakeMicrophone();
    mic.deny = true;
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Start voice input" }));

    expect(await screen.findByText("The microphone is blocked. Allow it in the browser to speak a question.")).toBeInTheDocument();
    expect(relay.voice).toHaveLength(0);
  });

  it("does not record when the permission is given after the chat was left", async () => {
    const mic = installFakeMicrophone();
    mic.hold = true;
    const user = userEvent.setup();
    await signIn(user);

    await user.click(screen.getByRole("button", { name: "Start voice input" }));
    await user.click(screen.getByRole("button", { name: "Sign out" }));
    await screen.findByRole("heading", { name: "Sign in to Colorfly Assistant" });
    mic.allow();

    await vi.waitFor(() => expect(mic.stoppedTracks).toBe(1));
    expect(mic.recorders.every((r) => r.state === "inactive")).toBe(true);
    expect(relay.voice).toHaveLength(0);
  });

  it("explains why the microphone cannot be used on a plain http address", async () => {
    installFakeMicrophone();
    vi.stubGlobal("isSecureContext", false);
    const user = userEvent.setup();
    await signIn(user);

    const button = screen.getByRole("button", { name: "Start voice input" });
    expect(button).toBeDisabled();
    expect(button).toHaveAttribute("title", `The browser allows the microphone only on https or localhost. To speak here, add ${location.origin} in chrome://flags/#unsafely-treat-insecure-origin-as-secure.`);
  });

  it("stops by itself before the 30 second limit of the agent", async () => {
    installFakeMicrophone();
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
      await signIn(user);

      await user.click(screen.getByRole("button", { name: "Start voice input" }));
      await vi.advanceTimersByTimeAsync(29_000);

      expect(await screen.findByDisplayValue(fakeTranscript.text)).toBeInTheDocument();
      expect(relay.voice).toHaveLength(1);
    } finally {
      vi.useRealTimers();
    }
  });
});
