# Chat agent web UI

React 19, TypeScript and Vite. Two screens: login, then chat.

**Sign-in is real, the chat is still static.**

- Login calls `testclient-relay` (`/relay/login`, dev only), which checks the email and password in the tenant's
  `TBL_USER_MAS` and maps the portal role to the agent role. The session is an HttpOnly cookie; a reload keeps you
  signed in for up to 8 hours. Sign out calls `/relay/logout`.
- The chat shows invented sample conversations. A message you send gets a placeholder reply.

## Run

Development is Docker-only. From the repository root:

```sh
docker compose --profile dev --profile chat-agent up -d testclient-relay chat-agent   # https://localhost:5173
docker compose logs -f chat-agent
docker compose --profile chat-agent stop chat-agent
```

The dev server serves **https**: browsers allow the microphone only in a secure context, and on a network address
(`CHAT_AGENT_BIND` in `.env`) that means https. The one-shot service `chat-agent-cert` issues the certificate
(`scripts/dev/chat-agent-cert.sh`) for localhost, 127.0.0.1 and `CHAT_AGENT_BIND`, signed by the dev CA, and issues it
again when that address changes. A browser that does not trust the dev CA warns once: choose Advanced, then Proceed.
To remove the warning on a Windows PC, trust the CA for your own user (no admin needed):

```powershell
certutil -user -addstore Root .secrets\ca\dev-ca.crt
```

Type check, tests and build, in the running container:

```sh
docker compose exec chat-agent npm run typecheck
docker compose exec chat-agent npm test
docker compose exec chat-agent npm run build
```

## Layout

```
src/
  App.tsx                 checks the session, then LoginPage or ChatPage
  pages/LoginPage.tsx     company list, field checks, sign-in errors from the relay
  pages/ChatPage.tsx      conversation state, empty state, placeholder reply
  components/Sidebar.tsx  new chat, search, history, profile, sign out
  components/MessageView.tsx  text, figures, tables, answer actions, typing dots
  components/Composer.tsx autogrowing box: Enter sends, Shift + Enter adds a line
  lib/relay.ts            sign-in, session and sign-out calls to the relay
  data/mock.ts            sample chat data: replace with agent calls later
  data/types.ts           message and conversation shapes
```

To connect the chat later, replace the timers in `ChatPage.send` with calls to `/relay/v1/agent/runs`: the relay sends them as the signed-in user. Map the agent's answers to the `Block` types in `data/types.ts`.
