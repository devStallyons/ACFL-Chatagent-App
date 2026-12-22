import { randomUUID } from "@ag-ui/client";
import { useEffect, useReducer, useRef, useState } from "react";
import type { QuickPick } from "virtual:quick-picks";
import { Composer } from "./components/Composer";
import { DeveloperPanel } from "./components/DeveloperPanel";
import { IdentityBar } from "./components/IdentityBar";
import { ModelSwitch } from "./components/ModelSwitch";
import { QuickPicks } from "./components/QuickPicks";
import { TurnView } from "./components/TurnView";
import { useNow } from "./lib/hooks";
import {
  defaultIdentity,
  identityForRole,
  isAllowed,
  loadPresets,
  savePresets,
  threadOwner,
  type Preset,
} from "./lib/identity";
import { cancelRun } from "./lib/relay";
import { startRun } from "./lib/runAgent";
import { isRunning, threadReducer, type Turn } from "./lib/thread";
import type { ClarificationReply, Identity, RelayConfig } from "./lib/types";

interface AskOptions {
  clarification?: ClarificationReply;
  /** Set when a lost run is asked again: a THREAD_BUSY answer is then retried once (E03 section 5.6). */
  busyRetryOf?: Turn;
}

interface Conversation {
  identity: Identity;
  threadId: string;
}

export function ChatPage({ config }: { config: RelayConfig }) {
  const [conversation, setConversation] = useState<Conversation>(() => ({
    identity: defaultIdentity(config.tenants[0]!, config.clientTypes.includes("web") ? "web" : config.clientTypes[0]!),
    threadId: randomUUID(),
  }));
  const [turns, dispatch] = useReducer(threadReducer, []);
  const [presets, setPresets] = useState(loadPresets);
  const [draft, setDraft] = useState("");
  const [picked, setPicked] = useState<QuickPick | null>(null);
  const [blockedUntil, setBlockedUntil] = useState(0);
  const [reconnecting, setReconnecting] = useState(false);
  const [restarting, setRestarting] = useState(false);
  const [model, setModel] = useState(config.model);
  const [picksOpen, setPicksOpen] = useState(false);
  const [panelOpen, setPanelOpen] = useState(() => window.matchMedia("(min-width: 1100px)").matches);
  const [inspectedRun, setInspectedRun] = useState<string | null>(null);
  const dropConnection = useRef<(() => void) | null>(null);
  const messageBox = useRef<HTMLTextAreaElement>(null);

  const { identity, threadId } = conversation;
  const lastTurn = turns.at(-1);
  const busy = isRunning(lastTurn) || reconnecting || restarting;
  const now = useNow(blockedUntil > Date.now());
  const blockedSeconds = Math.max(0, Math.ceil((blockedUntil - now) / 1000));
  const allowed = isAllowed(config, identity);

  // Leaving the page ends the run on the server as well.
  useEffect(() => () => dropConnection.current?.(), []);

  function ask(question: string, target: Conversation, options: AskOptions = {}) {
    const runId = randomUUID();
    const { clarification, busyRetryOf } = options;
    dispatch({ type: "ask", turn: { runId, ...target, question, ...(clarification ? { clarification } : {}) } });
    setInspectedRun(null);

    dropConnection.current = startRun(
      { runId, ...target, message: question, ...(clarification ? { clarification } : {}) },
      {
        onSent: (request) => dispatch({ type: "sent", runId, request }),
        onFrame: (frame) => dispatch({ type: "frame", runId, frame }),
        onEvent: (event) => dispatch({ type: "event", runId, event }),
        onEnd: (problem) => {
          dispatch({ type: "end", runId, problem });
          if (problem?.status === 429 && problem.retryAfterSeconds) {
            setBlockedUntil(Date.now() + problem.retryAfterSeconds * 1000);
          }
          if (problem?.code === "THREAD_BUSY" && busyRetryOf) {
            void reconnect(busyRetryOf, 1000, () => {
              dispatch({ type: "remove", runId });
              ask(question, target, clarification ? { clarification } : {});
            });
          }
        },
      },
    );
  }

  /** Cancels a lost run, which is harmless if the server already did, waits, and goes on. */
  async function reconnect(lost: Turn, waitMs: number, then: () => void) {
    setReconnecting(true);
    try {
      await cancelRun(lost.identity, lost.runId).catch(() => undefined);
      await new Promise((resolve) => setTimeout(resolve, waitMs));
      then();
    } finally {
      setReconnecting(false);
    }
  }

  function askAgain(turn: Turn) {
    void reconnect(turn, 0, () =>
      ask(turn.question, conversation, {
        busyRetryOf: turn,
        ...(turn.clarification ? { clarification: turn.clarification } : {}),
      }),
    );
  }

  function send() {
    ask(draft.trim().normalize("NFC"), conversation);
    setDraft("");
    setPicked(null);
  }

  function stop(turn: Turn) {
    dispatch({ type: "stopping", runId: turn.runId });
    // If the agent cannot be told, closing the connection cancels the run too.
    cancelRun(turn.identity, turn.runId).catch(() => dropConnection.current?.());
  }

  function startConversation(next: Identity): Conversation {
    const fresh = { identity: next, threadId: randomUUID() };
    setConversation(fresh);
    dispatch({ type: "clear" });
    setInspectedRun(null);
    return fresh;
  }

  function changeIdentity(next: Identity): Conversation {
    if (threadOwner(next) !== threadOwner(identity)) {
      return startConversation(next);
    }

    const same = { identity: next, threadId };
    setConversation(same);
    return same;
  }

  function changePresets(next: Preset[]) {
    setPresets(next);
    savePresets(next);
  }

  function fillFromPick(pick: QuickPick) {
    setDraft(pick.question);
    setPicked(pick);
    setPicksOpen(false);
    messageBox.current?.focus();
  }

  function sendAsRole(pick: QuickPick, next: Identity) {
    setPicksOpen(false);
    ask(pick.question, changeIdentity(next));
  }

  const suggestion =
    picked && picked.role !== identity.role
      ? { role: picked.role, identity: identityForRole(picked.role, identity, config, presets) }
      : null;

  return (
    <div className={panelOpen ? "page with-panel" : "page"}>
      <header className="top">
        <div className="title-row">
          <h1>Colorfly Agent Test</h1>
          <EnvironmentBanner environment={config.environment} />
          <span className="muted version">v{config.version}</span>
          <ModelSwitch
            model={model}
            disabled={busy}
            restarting={restarting}
            onRestarting={setRestarting}
            onModel={setModel}
          />
          <button
            type="button"
            className="panel-toggle"
            aria-expanded={panelOpen}
            aria-controls="developer-panel"
            onClick={() => setPanelOpen(!panelOpen)}
          >
            Developer panel
          </button>
        </div>
        <IdentityBar
          config={config}
          identity={identity}
          threadId={threadId}
          presets={presets}
          disabled={busy}
          onChange={changeIdentity}
          onPresetsChange={changePresets}
          onNewThread={() => startConversation(identity)}
        />
      </header>

      <main className="chat">
        <Thread turns={turns}>
          {turns.length === 0 ? (
            <p className="empty">Pick an identity and ask a question, or open Quick picks.</p>
          ) : (
            turns.map((turn) => (
              <TurnView
                key={turn.runId}
                turn={turn}
                interactive={turn === lastTurn && !busy && blockedSeconds === 0 && allowed}
                blockedSeconds={turn === lastTurn ? blockedSeconds : 0}
                onAskAgain={() => askAgain(turn)}
                onClarify={(answer, clarification) => ask(answer, conversation, { clarification })}
                onInspect={() => {
                  setInspectedRun(turn.runId);
                  setPanelOpen(true);
                }}
              />
            ))
          )}
        </Thread>

        <p className="sr-only" role="status">
          {announce(lastTurn)}
        </p>

        <Composer
          ref={messageBox}
          draft={draft}
          onDraftChange={setDraft}
          running={isRunning(lastTurn)}
          stopping={lastTurn?.status === "stopping"}
          blockedReason={
            !allowed
              ? "Choose a valid USER_CODE and role first."
              : blockedSeconds > 0
                ? `Rate limit: you can send again in ${blockedSeconds} s.`
                : reconnecting
                  ? "Closing the lost run."
                  : restarting
                    ? "The agent is restarting."
                    : null
          }
          suggestion={suggestion}
          onSwitchIdentity={changeIdentity}
          onSend={send}
          onStop={() => lastTurn && stop(lastTurn)}
          onOpenPicks={() => setPicksOpen(true)}
        />
      </main>

      {panelOpen && (
        <DeveloperPanel
          turns={turns}
          inspected={turns.find((turn) => turn.runId === inspectedRun) ?? lastTurn}
          version={config.version}
          onInspect={setInspectedRun}
          onClose={() => setPanelOpen(false)}
        />
      )}

      <QuickPicks
        open={picksOpen}
        currentRole={identity.role}
        canSend={!busy && blockedSeconds === 0}
        identityFor={(role) => identityForRole(role, identity, config, presets)}
        onClose={() => setPicksOpen(false)}
        onFill={fillFromPick}
        onSendAs={sendAsRole}
      />
    </div>
  );
}

function EnvironmentBanner({ environment }: { environment: RelayConfig["environment"] }) {
  return environment === "Staging" ? (
    <strong className="environment staging">STAGING, not production</strong>
  ) : (
    <strong className="environment">DEV</strong>
  );
}

/** The scrolling message list. It follows new content unless the tester scrolled up. */
function Thread({ turns, children }: { turns: Turn[]; children: React.ReactNode }) {
  const list = useRef<HTMLDivElement>(null);
  const follow = useRef(true);

  useEffect(() => {
    if (follow.current && list.current) {
      list.current.scrollTop = list.current.scrollHeight;
    }
  }, [turns]);

  return (
    <div
      ref={list}
      className="thread"
      tabIndex={0}
      role="region"
      aria-label="Chat thread"
      onScroll={({ currentTarget: { scrollHeight, scrollTop, clientHeight } }) => {
        follow.current = scrollHeight - scrollTop - clientHeight < 80;
      }}
    >
      {children}
    </div>
  );
}

/** One short sentence for screen readers per state; the answer itself is read from the thread. */
function announce(turn: Turn | undefined): string {
  switch (turn?.status) {
    case "sending":
      return "Question sent.";
    case "streaming":
      return turn.step ? `Working: ${turn.step}.` : "Working.";
    case "stopping":
      return "Stopping.";
    case "finished":
      return "Answer complete.";
    default:
      // Errors are alerts of their own.
      return "";
  }
}
