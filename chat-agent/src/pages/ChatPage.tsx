import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { Composer, type ComposerHandle } from "../components/Composer";
import {
  ArrowRightIcon,
  BoxIcon,
  ClockIcon,
  LogoMark,
  MenuIcon,
  RupeeIcon,
  SearchIcon,
  SidebarIcon,
  StoreIcon,
  TrendUpIcon,
} from "../components/Icons";
import { MessageView, type ClarifyHandler } from "../components/MessageView";
import { QuestionPanel } from "../components/QuestionPanel";
import { Sidebar } from "../components/Sidebar";
import { suggestions, type Suggestion } from "../data/mock";
import { categoryOf, loadQuestions, starterQuestions, type BankQuestion } from "../lib/questions";
import type { Block, Conversation, Message, Theme, User } from "../data/types";
import { chatInAddress, showChatInAddress } from "../lib/address";
import { cancelRun, newId, runAgent, type ClarificationReply } from "../lib/agent";
import { applyEvent, clock, endAnswer, newAnswer } from "../lib/answer";
import { formatWhen } from "../lib/format";
import { RelayError } from "../lib/relay";
import { deleteThread, listThreads, loadThread, type ThreadSummary } from "../lib/threads";

const categoryIcons: Record<Suggestion["category"], typeof RupeeIcon> = {
  Sales: RupeeIcon,
  Dealers: StoreIcon,
  Trends: TrendUpIcon,
  Products: BoxIcon,
};

/** The run that is on its way. */
interface Run {
  conversationId: string;
  answerId: string;
  runId: string;
  controller: AbortController;
}

function greeting(): string {
  const hour = new Date().getHours();
  if (hour < 12) return "Good morning";
  if (hour < 17) return "Good afternoon";
  return "Good evening";
}

/** The state of the list of earlier chats (GET /relay/v1/threads). */
export interface HistoryState {
  status: "loading" | "ready" | "failed";
  /** Cursor of the next page of older chats; null when all are shown. */
  nextCursor: string | null;
  loadingMore: boolean;
}

/** Adds earlier chats that the list does not hold yet; their messages are fetched when they are opened. */
function withThreads(all: Conversation[], threads: ThreadSummary[]): Conversation[] {
  const byId = new Map(threads.map((t) => [t.id, t]));
  // A chat reopened from the address has no title or time until the list names it.
  const named = all.map((c) => {
    const summary = byId.get(c.id);
    return summary && !c.title ? { ...c, title: summary.title, lastActivityAt: summary.lastActivityAt } : c;
  });
  const known = new Set(all.map((c) => c.id));
  const added = threads
    .filter((t) => !known.has(t.id))
    .map((t): Conversation => ({ id: t.id, title: t.title, messages: [], lastActivityAt: t.lastActivityAt, loaded: false }));
  return [...named, ...added];
}

/** The chat named in the address, to be opened again after a reload; its messages and title are fetched. */
function reopened(id: string | null): Conversation[] {
  return id ? [{ id, title: "", messages: [], lastActivityAt: "", loaded: false }] : [];
}

/** The first question of a chat, as its title when the list has not named it. */
function firstQuestion(messages: Message[]): string {
  const block = messages.find((m) => m.role === "user")?.blocks.find((b) => b.kind === "text");
  return block?.kind === "text" ? block.text : "";
}

const latestFirst = (a: Conversation, b: Conversation) => (Date.parse(b.lastActivityAt) || 0) - (Date.parse(a.lastActivityAt) || 0);

function titleFrom(text: string): string {
  return text.length > 40 ? `${text.slice(0, 40).trimEnd()}…` : text;
}

function question(text: string): Message {
  return { id: `q-${newId()}`, role: "user", time: clock(), blocks: [{ kind: "text", text }] };
}

/** The open question of the last answer, which a typed reply answers. */
function openClarification(messages: Message[]): Extract<Block, { kind: "clarification" }> | null {
  const last = messages.at(-1);
  const block = last?.role === "assistant" ? last.blocks.findLast((b) => b.kind === "clarification") : undefined;
  return block?.kind === "clarification" && !block.answered && block.allowFreeText ? block : null;
}

/** The newest data date that an answer of this chat named. */
function dataAsOf(messages: Message[]): string | null {
  for (const message of [...messages].reverse()) {
    const block = message.blocks.findLast((b) => b.kind === "interpretation" && b.asOf);
    if (block?.kind === "interpretation" && block.asOf) {
      return block.asOf;
    }
  }
  return null;
}

interface ChatPageProps {
  user: User;
  theme: Theme;
  onThemeChange: (theme: Theme) => void;
  onSignOut: () => void;
}

export function ChatPage({ user, theme, onThemeChange, onSignOut }: ChatPageProps) {
  // After a reload the chat of the address opens again (lib/address.ts).
  const [initialChat] = useState(chatInAddress);
  const [conversations, setConversations] = useState<Conversation[]>(() => reopened(initialChat));
  const [activeId, setActiveId] = useState<string | null>(initialChat);
  const [busy, setBusy] = useState(false);
  const [draft, setDraft] = useState("");
  // True while the draft holds a transcript: the run is then sent with inputMode "voice" (FR-VOX-005).
  const [draftFromVoice, setDraftFromVoice] = useState(false);
  const [menuOpen, setMenuOpen] = useState(false);
  const [collapsed, setCollapsed] = useState(false);
  const [atBottom, setAtBottom] = useState(true);
  // The question bank of this machine, when it has one (lib/questions.ts).
  const [bank, setBank] = useState<BankQuestion[]>([]);
  const [panelOpen, setPanelOpen] = useState(false);
  const [history, setHistory] = useState<HistoryState>({ status: "loading", nextCursor: null, loadingMore: false });
  // The earlier chat whose messages are on their way, and a note about a chat that could not be opened.
  const [opening, setOpening] = useState<string | null>(initialChat);
  const [chatNote, setChatNote] = useState<string | null>(null);
  const run = useRef<Run | null>(null);
  const toReopen = useRef(initialChat);
  const scroller = useRef<HTMLDivElement>(null);
  const composer = useRef<ComposerHandle>(null);

  const active = conversations.find((c) => c.id === activeId) ?? null;
  const messages = active?.messages ?? [];
  const asOf = dataAsOf(messages);
  const firstName = user.name.split(" ")[0];
  const starters = starterQuestions(bank, user.role);
  const cards: Suggestion[] = starters.length > 0 ? starters.map((q) => ({ category: categoryOf(q), text: q.question })) : suggestions;

  // Leaving the chat (sign out) drops the stream; the agent then cancels the run itself.
  useEffect(() => () => run.current?.controller.abort(), []);

  useEffect(() => {
    let live = true;
    void loadQuestions().then((questions) => live && setBank(questions));
    return () => {
      live = false;
    };
  }, []);

  // The user's earlier chats, kept by the agent.
  useEffect(() => {
    void loadHistory(null);
  }, []);

  // Once only, also when React runs this effect twice in development.
  useEffect(() => {
    const id = toReopen.current;
    toReopen.current = null;
    if (id) {
      void openThread(id);
    }
  }, []);

  useEffect(() => showChatInAddress(activeId), [activeId]);

  async function loadHistory(cursor: string | null) {
    setHistory((h) => (cursor ? { ...h, loadingMore: true } : { status: "loading", nextCursor: null, loadingMore: false }));
    try {
      const page = await listThreads(cursor);
      setConversations((all) => withThreads(all, page.threads));
      setHistory({ status: "ready", nextCursor: page.nextCursor, loadingMore: false });
    } catch {
      setHistory((h) => (cursor ? { ...h, loadingMore: false } : { status: "failed", nextCursor: null, loadingMore: false }));
    }
  }

  async function openThread(id: string) {
    setOpening(id);
    try {
      const loaded = await loadThread(id);
      setConversations((all) =>
        all.map((c) => (c.id === id ? { ...c, title: c.title || titleFrom(firstQuestion(loaded)) || "Untitled chat", messages: loaded, loaded: true } : c)),
      );
    } catch (error) {
      if (error instanceof RelayError && error.status === 404) {
        // Deleted elsewhere, or expired.
        setConversations((all) => all.filter((c) => c.id !== id));
        setActiveId((current) => (current === id ? null : current));
        setChatNote("This chat is no longer available.");
      } else {
        setChatNote(error instanceof RelayError ? error.message : "Could not load this chat. Try again.");
      }
    } finally {
      setOpening((current) => (current === id ? null : current));
    }
  }

  async function removeConversation(id: string) {
    await deleteThread(id);
    if (run.current?.conversationId === id) {
      // The agent cancels the run itself; stop reading it here.
      run.current.controller.abort();
      run.current = null;
      setBusy(false);
    }
    setConversations((all) => all.filter((c) => c.id !== id));
    if (activeId === id) {
      select(null);
    }
  }

  // Follows new text while the reader is at the bottom; leaves them alone once they scroll up.
  useLayoutEffect(() => {
    const el = scroller.current;
    if (el && atBottom) {
      el.scrollTop = el.scrollHeight;
    }
  }, [messages, atBottom]);

  // An answer that types itself out grows without a new message, so follow every change to the page as well.
  useEffect(() => {
    const el = scroller.current;
    if (!el || !atBottom || typeof MutationObserver === "undefined") {
      return undefined;
    }
    const follow = new MutationObserver(() => {
      el.scrollTop = el.scrollHeight;
    });
    follow.observe(el, { childList: true, subtree: true, characterData: true });
    return () => follow.disconnect();
  }, [atBottom]);

  function handleScroll() {
    const el = scroller.current;
    if (el) {
      setAtBottom(el.scrollHeight - el.scrollTop - el.clientHeight < 80);
    }
  }

  function jumpToLatest() {
    const el = scroller.current;
    el?.scrollTo({ top: el.scrollHeight, behavior: "smooth" });
    setAtBottom(true);
  }

  function updateConversation(id: string, change: (messages: Message[]) => Message[]) {
    setConversations((all) => all.map((c) => (c.id === id ? { ...c, messages: change(c.messages) } : c)));
  }

  function updateAnswer(conversationId: string, answerId: string, change: (answer: Message) => Message) {
    updateConversation(conversationId, (list) => list.map((m) => (m.id === answerId ? change(m) : m)));
  }

  function select(id: string | null) {
    setActiveId(id);
    setMenuOpen(false);
    setAtBottom(true);
    setChatNote(null);
    const chosen = conversations.find((c) => c.id === id);
    if (chosen && !chosen.loaded && opening !== chosen.id) {
      void openThread(chosen.id);
    }
  }

  function editDraft(text: string) {
    setDraft(text);
    if (text.trim().length === 0) {
      setDraftFromVoice(false);
    }
  }

  /** A question of the bank goes into the box, to be read or changed before it is sent. */
  function pickQuestion(picked: BankQuestion) {
    setDraft(picked.question);
    setDraftFromVoice(false);
    setPanelOpen(false);
    composer.current?.focus();
  }

  function putTranscript(text: string) {
    setDraft((current) => (current.trim().length > 0 ? `${current.trimEnd()} ${text}` : text));
    setDraftFromVoice(true);
  }

  function send(text: string, clarification?: ClarificationReply, inputMode: "text" | "voice" = "text") {
    // An earlier chat is sent to only once its messages are shown.
    if (busy || (activeId !== null && opening === activeId)) {
      return;
    }

    setChatNote(null);
    const runId = newId();
    const answer = newAnswer(runId);
    const now = new Date().toISOString();
    let conversationId = activeId;
    if (conversationId === null) {
      conversationId = newId();
      const created: Conversation = { id: conversationId, title: titleFrom(text), messages: [question(text), answer], lastActivityAt: now, loaded: true };
      setConversations((all) => [created, ...all]);
      setActiveId(conversationId);
    } else {
      const touched = conversationId;
      setConversations((all) => all.map((c) => (c.id === touched ? { ...c, lastActivityAt: now } : c)));
      // A typed reply answers the open question, if the agent asked one.
      const open = clarification ? null : openClarification(messages);
      if (open) {
        clarification = { clarificationId: open.clarificationId, optionId: null };
      }
      const answered = clarification?.clarificationId;
      updateConversation(conversationId, (list) => [
        ...list.map((m) =>
          answered
            ? {
                ...m,
                blocks: m.blocks.map((b) => (b.kind === "clarification" && b.clarificationId === answered ? { ...b, answered: true } : b)),
              }
            : m,
        ),
        question(text),
        answer,
      ]);
    }

    setDraft("");
    setDraftFromVoice(false);
    setBusy(true);
    setAtBottom(true);
    composer.current?.focus();

    const current: Run = { conversationId, answerId: answer.id, runId, controller: new AbortController() };
    run.current = current;
    const target = conversationId;

    runAgent(
      { threadId: target, runId, text, inputMode, ...(clarification ? { clarification } : {}), signal: current.controller.signal },
      (event) => updateAnswer(target, answer.id, (a) => applyEvent(a, event)),
    )
      .then(() => updateAnswer(target, answer.id, (a) => endAnswer(a, "The connection closed before the answer was complete. Ask again.")))
      .catch((error: unknown) => {
        if (current.controller.signal.aborted) {
          return; // stop() has already ended the answer
        }
        const message = error instanceof RelayError ? error.message : "The answer failed. Try again.";
        updateAnswer(target, answer.id, (a) => ({
          ...a,
          streaming: false,
          step: null,
          blocks: [...a.blocks, { kind: "error", text: message }],
        }));
      })
      .finally(() => {
        if (run.current === current) {
          run.current = null;
          setBusy(false);
        }
      });
  }

  function stop() {
    const current = run.current;
    if (!current) {
      return;
    }
    run.current = null;
    current.controller.abort();
    void cancelRun(current.runId);
    updateAnswer(current.conversationId, current.answerId, (a) => endAnswer(a, "You stopped this answer."));
    setBusy(false);
    composer.current?.focus();
  }

  /** The title of a reopened chat until it is known. */
  const placeholderTitle = (id: string) => (opening === id ? "Loading chat…" : "Untitled chat");

  const clarify: ClarifyHandler = (clarificationId, option) =>
    send(option.label, { clarificationId, optionId: option.id });

  return (
    <div className={`chat-layout${collapsed ? " sidebar-collapsed" : ""}`}>
      <Sidebar
        user={user}
        conversations={[...conversations].sort(latestFirst).map((c) => (c.title ? c : { ...c, title: placeholderTitle(c.id) }))}
        activeId={activeId}
        open={menuOpen}
        collapsed={collapsed}
        theme={theme}
        onThemeChange={onThemeChange}
        onSelect={select}
        onNewChat={() => {
          select(null);
          composer.current?.focus();
        }}
        onClose={() => setMenuOpen(false)}
        onSignOut={onSignOut}
        history={history}
        onLoadMore={() => void loadHistory(history.nextCursor)}
        onRetry={() => void loadHistory(null)}
        onDelete={removeConversation}
      />
      {menuOpen && <div className="scrim" onClick={() => setMenuOpen(false)} aria-hidden="true" />}

      <main className="chat-main">
        <header className="chat-header">
          <button type="button" className="icon-button menu-button" onClick={() => setMenuOpen(true)} aria-label="Open menu">
            <MenuIcon />
          </button>
          <button
            type="button"
            className="icon-button collapse-button"
            onClick={() => setCollapsed((c) => !c)}
            aria-label={collapsed ? "Show sidebar" : "Hide sidebar"}
            title={collapsed ? "Show sidebar" : "Hide sidebar"}
          >
            <SidebarIcon />
          </button>
          <p className="chat-title">{active ? active.title || placeholderTitle(active.id) : "New chat"}</p>
          {asOf && (
            <span className="chip" title="When the figures were last refreshed">
              <ClockIcon width={15} height={15} />
              <span className="chip-text">Data as of {formatWhen(asOf)}</span>
            </span>
          )}
          {bank.length > 0 && (
            <button
              type="button"
              className="header-button"
              onClick={() => setPanelOpen((open) => !open)}
              aria-expanded={panelOpen}
              title="Example questions for each role"
            >
              <SearchIcon width={16} height={16} />
              <span>Questions</span>
            </button>
          )}
        </header>

        {panelOpen && (
          <QuestionPanel
            questions={bank}
            role={user.role}
            onPick={pickQuestion}
            onClose={() => {
              setPanelOpen(false);
              composer.current?.focus();
            }}
          />
        )}

        <div className="chat-scroll" ref={scroller} onScroll={handleScroll}>
          {chatNote && (
            <p className="chat-note" role="status">
              {chatNote}
            </p>
          )}
          {active && !active.loaded && (
            <div className="chat-loading">
              {opening === active.id ? (
                <p className="muted" role="status">
                  Loading chat…
                </p>
              ) : (
                <button type="button" className="button" onClick={() => void openThread(active.id)}>
                  Try again
                </button>
              )}
            </div>
          )}
          {messages.length === 0 && (!active || active.loaded) && (
            <section className="empty">
              <div className="empty-logo">
                <LogoMark width={56} height={56} />
              </div>
              <h1>
                {greeting()}, <span className="accent-text">{firstName}</span>
              </h1>
              <p className="muted">What would you like to know about your business today?</p>
              <ul className="suggestions" aria-label="Suggested questions">
                {cards.map((s) => {
                  const Icon = categoryIcons[s.category];
                  return (
                    <li key={s.text}>
                      <button type="button" className="suggestion" onClick={() => send(s.text)} disabled={busy}>
                        <span className="suggestion-icon">
                          <Icon />
                        </span>
                        <span className="suggestion-body">
                          <span className="suggestion-category">{s.category}</span>
                          <span className="suggestion-text">{s.text}</span>
                        </span>
                        <ArrowRightIcon className="suggestion-arrow" />
                      </button>
                    </li>
                  );
                })}
              </ul>
            </section>
          )}

          <div className="messages" role="log" aria-live="polite" aria-label="Messages">
            {messages.map((m) => (
              <MessageView key={m.id} message={m} onClarify={busy ? undefined : clarify} />
            ))}
          </div>
        </div>

        <div className="composer-dock">
          {!atBottom && messages.length > 0 && (
            <button type="button" className="jump" onClick={jumpToLatest}>
              Jump to latest
            </button>
          )}
          <Composer
            ref={composer}
            value={draft}
            busy={busy}
            threadId={activeId}
            onChange={editDraft}
            onTranscript={putTranscript}
            onSend={(text) => send(text, undefined, draftFromVoice ? "voice" : "text")}
            onStop={stop}
          />
        </div>
      </main>
    </div>
  );
}
