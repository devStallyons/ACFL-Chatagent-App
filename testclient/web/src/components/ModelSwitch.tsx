import { useEffect, useState } from "react";
import { fetchAgentState, fetchConfig, restartAgent, toProblem } from "../lib/relay";
import type { AgentControlState } from "../lib/types";

const LABELS: Record<string, string> = {
  "claude-haiku-5-5": "Haiku 5.5 (low cost)",
  "claude-opus-5-5": "Opus 5.5 (product, about 40x the price)",
};

const RESTART_LIMIT_MS = 120_000;

interface Props {
  model: string | null;
  /** True while a question is being answered: a restart would end it. */
  disabled: boolean;
  restarting: boolean;
  onRestarting: (restarting: boolean) => void;
  onModel: (model: string | null) => void;
}

/**
 * Shows the model that answers. In Development it also switches the model, without a restart of the agent, or restarts
 * the agent with the same model.
 */
export function ModelSwitch({ model, disabled, restarting, onRestarting, onModel }: Props) {
  const [control, setControl] = useState<AgentControlState | null>(null);
  const [choice, setChoice] = useState<string | null>(null);
  const [message, setMessage] = useState<{ text: string; failed: boolean } | null>(null);

  useEffect(() => {
    fetchAgentState().then(setControl, () => setControl(null));
  }, []);

  if (!control?.available) {
    return model ? <span className="muted">Model: {model}</span> : null;
  }

  const current = model ?? control.state?.model ?? control.models[0]!;
  const wanted = choice ?? current;

  async function restart() {
    onRestarting(true);
    setMessage({ text: wanted === current ? "Restarting the agent." : `Switching to ${wanted}.`, failed: false });
    try {
      const request = await restartAgent(wanted);
      await untilRunning(request);
      const active = (await fetchConfig()).model;
      onModel(active);
      setChoice(null);
      setMessage(
        active === wanted
          ? { text: `Ready with ${active}.`, failed: false }
          : { text: `The agent runs with ${active ?? "an unknown model"}, not with ${wanted}.`, failed: true },
      );
    } catch (failure) {
      setMessage({ text: failure instanceof RestartFailed ? failure.message : toProblem(failure).message, failed: true });
    } finally {
      onRestarting(false);
    }
  }

  return (
    <div className="model-switch">
      <label>
        <span>Model</span>
        <select value={wanted} disabled={disabled || restarting} onChange={(event) => setChoice(event.target.value)}>
          {control.models.map((id) => (
            <option key={id} value={id}>
              {LABELS[id] ?? id}
            </option>
          ))}
        </select>
      </label>
      <button type="button" disabled={disabled || restarting} onClick={() => void restart()}>
        {wanted === current ? "Restart agent" : "Switch model"}
      </button>
      <span role="status" className={message?.failed ? "field-error" : "muted"}>
        {message?.text}
      </span>
    </div>
  );
}

class RestartFailed extends Error {}

async function untilRunning(request: string): Promise<void> {
  const end = Date.now() + RESTART_LIMIT_MS;
  while (Date.now() < end) {
    await new Promise((resolve) => setTimeout(resolve, 1000));
    const state = (await fetchAgentState().catch(() => null))?.state;
    if (state?.request === request && state.phase === "running") {
      return;
    }

    if (state?.request === request && state.phase === "stopped") {
      throw new RestartFailed("The agent stopped while it was starting. See /tmp/colorfly-agent-run.log in the dev container.");
    }
  }

  throw new RestartFailed("The agent did not come back within 2 minutes. See /tmp/colorfly-agent-run.log in the dev container.");
}
