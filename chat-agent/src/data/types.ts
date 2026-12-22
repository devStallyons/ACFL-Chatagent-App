/** The signed-in user, as the relay describes it after a sign-in against TBL_USER_MAS. */
export interface User {
  userCode: string;
  name: string;
  /** Agent role, e.g. ASM or ADMIN. */
  role: string;
  /** Portal USER_ROLE; only known right after signing in. */
  portalRole: string | null;
  tenant: string;
  tenantName: string;
}

/** A company (tenant) whose users can sign in. */
export interface Tenant {
  key: string;
  name: string;
}

export interface Figure {
  label: string;
  value: string;
}

export interface Bar {
  label: string;
  value: string;
  /** Length against the largest bar, 0 to 100. */
  share: number;
}

export interface ClarificationOption {
  id: string;
  label: string;
}

/** One piece of an answer, built from the agent's events (lib/answer.ts). */
export type Block =
  | { kind: "text"; text: string; messageId?: string }
  | { kind: "interpretation"; text: string; asOf: string | null }
  | { kind: "figures"; items: Figure[] }
  | { kind: "bars"; caption: string; alt: string; items: Bar[] }
  | { kind: "table"; caption: string; columns: string[]; numeric: boolean[]; rows: string[][] }
  | {
      kind: "clarification";
      clarificationId: string;
      question: string;
      options: ClarificationOption[];
      allowFreeText: boolean;
      answered: boolean;
    }
  | { kind: "file"; fileId: string; fileName: string; detail: string; expired: boolean }
  | {
      /** A proposed send (colorfly.confirmation): nothing is sent until the user approves it here. */
      kind: "confirmation";
      confirmationId: string;
      summary: string;
      /** "WhatsApp" or "Email". */
      channel: string;
      recipient: string;
      /** e.g. "XLSX · Top_models.xlsx"; empty when the agent sent no file details. */
      detail: string;
      /** ISO time; the agent refuses a decision after it. */
      expiresAt: string;
    }
  | { kind: "note"; text: string; level: "info" | "warning" }
  | { kind: "error"; text: string };

export interface Message {
  id: string;
  role: "user" | "assistant";
  blocks: Block[];
  time: string;
  /** True until the run of this answer ends. */
  streaming?: boolean;
  /** The step the agent is on, while it works. */
  step?: string | null;
  /** The run that produced this answer; feedback refers to it. */
  runId?: string;
  /** Feedback is allowed once the run has finished. */
  finished?: boolean;
}

export interface Conversation {
  /** The agent's thread id: the agent keeps the earlier messages of the thread. */
  id: string;
  title: string;
  messages: Message[];
  /** ISO time of the last question; the list shows the latest first. */
  lastActivityAt: string;
  /** False for an earlier chat until its messages are fetched from the agent (lib/threads.ts). */
  loaded: boolean;
}

export type Theme = "light" | "dark" | "system";
