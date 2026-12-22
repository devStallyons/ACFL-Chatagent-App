import { useCallback, useEffect, useState, type ReactNode } from "react";
import { ChatPage } from "./ChatPage";
import { fetchConfig, toProblem } from "./lib/relay";
import type { HttpProblem, RelayConfig } from "./lib/types";

export function App() {
  const [config, setConfig] = useState<RelayConfig | null>(null);
  const [problem, setProblem] = useState<HttpProblem | null>(null);

  const load = useCallback(() => {
    setConfig(null);
    setProblem(null);
    fetchConfig().then(setConfig, (failure: unknown) => setProblem(toProblem(failure)));
  }, []);

  useEffect(load, [load]);

  if (problem) {
    return (
      <FullPage title="Test relay not reachable" onRetry={load}>
        <p>{problem.message}</p>
        <p className="muted">
          {problem.code}
          {problem.status > 0 && `, HTTP ${problem.status}`}
          {problem.relayRequestId && `, request ${problem.relayRequestId}`}
        </p>
      </FullPage>
    );
  }

  if (!config) {
    return (
      <FullPage title="Colorfly Agent Test">
        <p>Connecting to the test relay.</p>
      </FullPage>
    );
  }

  if (config.tenants.length === 0) {
    return (
      <FullPage title="No test tenant yet" onRetry={load}>
        <p>
          The test relay runs, but its tenants file is missing or empty. Seed the dev tenants, which writes{" "}
          <code>.secrets/dev-tenants.json</code>, then try again.
        </p>
      </FullPage>
    );
  }

  return <ChatPage config={config} />;
}

function FullPage({ title, onRetry, children }: { title: string; onRetry?: () => void; children: ReactNode }) {
  return (
    <main className="full-page" role={onRetry ? "alert" : "status"}>
      <h1>{title}</h1>
      {children}
      {onRetry && (
        <button type="button" className="primary" onClick={onRetry}>
          Try again
        </button>
      )}
    </main>
  );
}
