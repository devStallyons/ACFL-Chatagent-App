// The open chat is kept in the page address (?chat=<thread id>), so a reload opens the same chat again.
// replaceState only: opening chats adds no browser history entries.

const param = "chat";
// Thread ids are UUIDs; anything else in the address is ignored rather than sent to the relay.
const threadId = /^[A-Za-z0-9_-]{1,64}$/;

/** The chat named in the address, or null. */
export function chatInAddress(): string | null {
  const id = new URLSearchParams(location.search).get(param);
  return id !== null && threadId.test(id) ? id : null;
}

/** Names the open chat in the address; null takes it out. Other parts of the address stay. */
export function showChatInAddress(id: string | null): void {
  const query = new URLSearchParams(location.search);
  if (id === null) {
    query.delete(param);
  } else {
    query.set(param, id);
  }
  const search = query.toString();
  const next = `${location.pathname}${search ? `?${search}` : ""}${location.hash}`;
  if (next !== `${location.pathname}${location.search}${location.hash}`) {
    history.replaceState(history.state, "", next);
  }
}
