import { useState } from "react";
import type { Conversation, Theme, User } from "../data/types";
import type { HistoryState } from "../pages/ChatPage";
import { ChatIcon, CloseIcon, LogoMark, LogoutIcon, PlusIcon, SearchIcon, TrashIcon } from "./Icons";
import { ThemeSwitch } from "./ThemeSwitch";

interface SidebarProps {
  user: User;
  /** Latest activity first. */
  conversations: Conversation[];
  history: HistoryState;
  onLoadMore: () => void;
  onRetry: () => void;
  /** Deletes the chat at the agent; rejects when that fails. */
  onDelete: (id: string) => Promise<void>;
  activeId: string | null;
  /** Drawer open on small screens. */
  open: boolean;
  /** Hidden on large screens. */
  collapsed: boolean;
  theme: Theme;
  onThemeChange: (theme: Theme) => void;
  onSelect: (id: string) => void;
  onNewChat: () => void;
  onClose: () => void;
  onSignOut: () => void;
}

function initials(name: string): string {
  return name
    .split(" ")
    .map((part) => part[0])
    .join("")
    .slice(0, 2)
    .toUpperCase();
}

const day = 24 * 60 * 60 * 1000;

/** Today, Previous 7 days or Older, by the last activity of the chat. */
function groupOf(lastActivityAt: string, now: Date): string {
  const time = Date.parse(lastActivityAt);
  const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
  if (Number.isNaN(time) || time >= midnight) return "Today";
  return time >= midnight - 7 * day ? "Previous 7 days" : "Older";
}

export function Sidebar(props: SidebarProps) {
  const { user, conversations, history, activeId, open, collapsed, theme } = props;
  const { onThemeChange, onSelect, onNewChat, onClose, onSignOut, onLoadMore, onRetry, onDelete } = props;
  const [query, setQuery] = useState("");
  // The chat whose delete is being confirmed, and what went wrong with the last delete.
  const [confirming, setConfirming] = useState<string | null>(null);
  const [deleting, setDeleting] = useState(false);
  const [deleteError, setDeleteError] = useState<string | null>(null);
  const needle = query.trim().toLowerCase();
  const visible = needle ? conversations.filter((c) => c.title.toLowerCase().includes(needle)) : conversations;

  const now = new Date();
  const groups: { name: string; items: Conversation[] }[] = [];
  for (const c of visible) {
    const name = groupOf(c.lastActivityAt, now);
    const group = groups.find((g) => g.name === name);
    if (group) {
      group.items.push(c);
    } else {
      groups.push({ name, items: [c] });
    }
  }

  async function remove(id: string) {
    setDeleting(true);
    setDeleteError(null);
    try {
      await onDelete(id);
      setConfirming(null);
    } catch {
      setDeleteError("Could not delete this chat. Try again.");
    } finally {
      setDeleting(false);
    }
  }

  return (
    <nav className={`sidebar${open ? " open" : ""}${collapsed ? " collapsed" : ""}`} aria-label="Conversations">
      <div className="sidebar-head">
        <div className="brand">
          <LogoMark width={30} height={30} />
          <span className="brand-name">Colorfly Assistant</span>
        </div>
        <button type="button" className="icon-button sidebar-close" onClick={onClose} aria-label="Close menu">
          <CloseIcon />
        </button>
      </div>

      <button type="button" className="button button-primary button-block new-chat" onClick={onNewChat}>
        <PlusIcon />
        New chat
      </button>

      <div className="search">
        <SearchIcon />
        <input
          type="search"
          placeholder="Search chats"
          aria-label="Search chats"
          value={query}
          onChange={(e) => setQuery(e.target.value)}
        />
      </div>

      <div className="history">
        {/* The agent keeps every chat of the user (GET /relay/v1/threads); a chat's messages load when it is opened. */}
        {groups.map((group) => (
          <section key={group.name} className="history-group">
            <h2 className="history-title">{group.name}</h2>
            <ul>
              {group.items.map((c) => (
                <li key={c.id} className="history-row">
                  <button
                    type="button"
                    className="history-item"
                    aria-current={c.id === activeId ? "page" : undefined}
                    onClick={() => onSelect(c.id)}
                  >
                    <ChatIcon />
                    <span>{c.title}</span>
                  </button>
                  <button
                    type="button"
                    className="icon-button small history-delete"
                    aria-label={`Delete chat ${c.title}`}
                    title="Delete chat"
                    onClick={() => {
                      setConfirming(c.id);
                      setDeleteError(null);
                    }}
                  >
                    <TrashIcon />
                  </button>
                  {confirming === c.id && (
                    <div className="history-confirm" role="group" aria-label={`Delete ${c.title}`}>
                      <span>Delete this chat?</span>
                      <button type="button" className="button button-danger" disabled={deleting} onClick={() => void remove(c.id)}>
                        Delete
                      </button>
                      <button type="button" className="button" disabled={deleting} onClick={() => setConfirming(null)}>
                        Cancel
                      </button>
                      {deleteError && (
                        <span className="history-error" role="alert">
                          {deleteError}
                        </span>
                      )}
                    </div>
                  )}
                </li>
              ))}
            </ul>
          </section>
        ))}
        {history.status === "loading" && conversations.length === 0 && (
          <p className="history-empty" role="status">
            Loading your chats…
          </p>
        )}
        {history.status === "failed" && (
          <div className="history-empty">
            <p role="alert">Could not load your earlier chats.</p>
            <button type="button" className="button history-more" onClick={onRetry}>
              Try again
            </button>
          </div>
        )}
        {history.status === "ready" && conversations.length === 0 && <p className="history-empty">Your chats will appear here.</p>}
        {conversations.length > 0 && visible.length === 0 && <p className="history-empty">No chats match “{query.trim()}”.</p>}
        {history.nextCursor && (
          <button type="button" className="button history-more" disabled={history.loadingMore} onClick={onLoadMore}>
            {history.loadingMore ? "Loading…" : "Show older chats"}
          </button>
        )}
      </div>

      <div className="sidebar-foot">
        <div className="sidebar-theme">
          <span>Theme</span>
          <ThemeSwitch theme={theme} onChange={onThemeChange} />
        </div>
        <div className="profile">
          <span className="avatar" aria-hidden="true">
            {initials(user.name)}
            <span className="presence" />
          </span>
          <span className="profile-text">
            <span className="profile-name">{user.name}</span>
            <span className="profile-role">
              {user.role} · {user.tenantName}
            </span>
          </span>
          <button type="button" className="icon-button" onClick={onSignOut} aria-label="Sign out" title="Sign out">
            <LogoutIcon />
          </button>
        </div>
      </div>
    </nav>
  );
}
