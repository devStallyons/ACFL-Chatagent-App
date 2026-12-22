# Colorfly chat widget: backend proxy specification

Version 1.1, 22 December 2026 (adds voice questions, route 6). For the backend team of the host app.

## 1. Why a proxy

Every call to the Colorfly agent must carry the company's **tenant identifier** and **tenant secret**. Anyone can pull a secret out of an Android or iOS app package, so the secret must not ship in the app. The secret stays on your backend.

The chat widget (`colorfly-chat`) never calls the agent itself. It calls **your backend** with the same sign-in token your app already uses. Your backend then:

1. checks the token and finds the signed-in user;
2. adds the tenant secret and the user's identity;
3. forwards the call to the Colorfly agent;
4. passes the answer back unchanged, including the live event stream.

```
 Android app                    Your backend (proxy)                   Colorfly agent
 ┌──────────────┐  your token   ┌──────────────────────────┐  secret +  ┌──────────────┐
 │ chat widget  │ ────────────► │ 1 check the user's token │  identity  │  /v1/...     │
 │              │               │ 2 look up USER_CODE+role │ ─────────► │              │
 │              │ ◄──────────── │ 3 stream the answer back │ ◄───────── │              │
 └──────────────┘  SSE / JSON   └──────────────────────────┘  SSE / JSON└──────────────┘
```

The widget never decides who the user is. Your backend does that from its own session, and the agent then shows only the rows that user may see.

## 2. Base URL

The app passes the widget one base URL, for example `https://api.example.com/colorfly`. The widget adds the paths in section 3 to it, such as `https://api.example.com/colorfly/v1/agent/runs`.

- The base URL must use **https**. The widget refuses plain http.
- Return redirects as they are. The widget does not follow them, so do not use them.

## 3. Routes to expose

Expose only these six routes. Return 404 for everything else under the base URL.

| # | Widget calls (your backend) | Forward to (agent) | Used for |
|---|---|---|---|
| 1 | `POST {base}/v1/agent/runs` | `POST {agent}/v1/agent/runs` | Ask a question. The answer arrives as a stream (section 6) |
| 2 | `POST {base}/v1/agent/runs/{runId}/cancel` | `POST {agent}/v1/agent/runs/{runId}/cancel` | The user taps Stop |
| 3 | `POST {base}/v1/feedback` | `POST {agent}/v1/feedback` | Thumbs up or down on an answer |
| 4 | `POST {base}/v1/confirmations/{confirmationId}` | `POST {agent}/v1/confirmations/{confirmationId}` | Approve or reject a proposed report send |
| 5 | `GET {base}/v1/files/{fileId}` | `GET {agent}/v1/files/{fileId}` | Download an Excel or CSV export |
| 6 | `POST {base}/v1/voice/transcriptions` | `POST {agent}/v1/voice/transcriptions` | Turn a spoken question into text (section 6.4) |

Rules:

- **Path ids.** Accept only ids that match `^[A-Za-z0-9_-]{1,64}$`. Reject anything else with 400 before forwarding, so a crafted id cannot reach another agent path.
- **Query strings.** These routes take none. Drop any query string the app sends.
- **Request bodies.** Forward the body unchanged, byte for byte. Do not add tenant or user fields to it: the agent ignores them and reads identity from headers only. JSON bodies are at most 65,536 bytes; the voice route takes up to 2,162,688 bytes (a 2 MB clip plus the form around it). You may reject larger bodies yourself with 400.
- **Never forward** `/admin/*`, `/health/*` or `/f/*`, or any other agent path.

The agent has more `/v1` routes, such as chat history. The widget doesn't use them yet. Add them only when a later widget version needs them.

## 4. Requests from the app

### 4.1 What the widget sends

| Header | Value |
|---|---|
| Your auth header(s) | Whatever the app returns from `ColorflyChat.Auth.headers()`, usually `Authorization: Bearer <your user token>` |
| `Accept` | `text/event-stream` for runs, `application/json` for the others, `*/*` for files |
| `Content-Type` | `application/json; charset=utf-8` when there is a body |
| `Cache-Control` | `no-store` |

### 4.2 Check the user

- Check the user's token exactly as you do for the rest of your API.
- If the token is **missing, invalid or expired**, answer **401** (section 7.1) and do not forward. The widget then calls the app's `Auth.onUnauthorized()`, gets fresh headers and retries once. If that also fails, it tells the user to sign in again.
- If the user is signed in but **may not use the assistant** (for example, a role you don't enable), answer **403** with your own message.

### 4.3 Headers to drop

Before you forward, drop **every** header from the app: your own `Authorization`, cookies, and any `X-Colorfly-*` header the app may send. Then build the outgoing headers yourself, as in section 5. If any of these came from the app, a modified app could claim to be a different user.

## 5. Requests to the agent

### 5.1 Headers to send

| Header | Value | Rule |
|---|---|---|
| `Authorization` | `Bearer sk_…` | Tenant secret: `sk_` followed by 43 characters. From your secret store, never from the app |
| `X-Colorfly-Tenant` | `tn_…` | Tenant identifier: `tn_` followed by 26 characters. From configuration |
| `X-Colorfly-User` | the user's **USER_CODE** | For dealers: the **DealerCode**. Must match `^[A-Za-z0-9._:/-]{1,64}$` |
| `X-Colorfly-Role` | the user's portal role | One of `ADMIN`, `SH`, `BM`, `ZM`, `ZSM`, `ASM`, `ABM`, `SO`, `TSE`, `MDD`, `SMD`, `DEALER` (section 5.2) |
| `X-Colorfly-Client` | `android/<app version>`, for example `android/2.7.0` | Must match `^(android\|ios\|web)/[0-9A-Za-z.+-]{1,32}$`. Used for audit and support. If you don't know the app version, send `android/1.0` |
| `Accept` | copy from the app | `text/event-stream` for runs |
| `Content-Type` | `application/json; charset=utf-8` | When there is a body |
| `X-Request-Id` | a new UUID per call | Optional. The agent logs it next to the run and echoes it back, so your logs and ours can be matched |

### 5.2 USER_CODE and role

Send the **same USER_CODE and role your portal already uses for its report pages**. The agent looks the pair up in its scope table, built from Dealer Mapping, to decide which rows the user may see.

| Portal user | `X-Colorfly-User` | `X-Colorfly-Role` |
|---|---|---|
| State-level user (portal level STATE) | USER_CODE | `ADMIN` |
| SH, BM, ZM, ZSM, ASM, ABM, SO, TSE | USER_CODE | same as the portal role |
| MDD, SMD | USER_CODE | `MDD` or `SMD` |
| Dealer | DealerCode | `DEALER` |

- A wrong code or role does not leak data. The agent refuses it: the answer ends with the error `SCOPE_UNRESOLVED`, "Your user code is not linked to any area in the reports. Contact your admin."
- `ADMIN` works only for USER_CODEs on the company's ADMIN allow-list in the agent. Send us that list during setup.
- Take the code and role from **your own session data**, never from anything the app sends.

### 5.3 Keep the secret safe

- Keep the secret in your secret store or protected configuration, not in source code and not in logs.
- The agent accepts the previous secret for a short overlap after a rotation. Read the secret so that you can swap it **without a restart**.
- **Important:** after more than 10 failed authentications from one IP address within 60 seconds, the agent blocks that IP for 15 minutes. All your users share your backend's IP, so a wrong secret locks **everyone** out. If the agent answers 401, stop forwarding for about a minute, raise an alert, and fix the secret. Don't retry in a loop.

## 6. Streaming the answer (`POST /v1/agent/runs`)

The agent answers a run with **server-sent events** (`text/event-stream`). The widget draws the answer piece by piece as events arrive, so your proxy must forward each piece **as soon as it gets it**.

### 6.1 Rules

1. **Do not buffer.** Write every chunk from the agent to the app as soon as it arrives, and flush right away. Do not wait for the run to finish.
2. **Do not compress.** Turn off gzip and brotli for this route. Compression holds data back until a block fills.
3. **Do not change the events.** Pass the bytes through unchanged. Don't parse, reformat, merge or split them.
4. **Send these response headers** to the app:
   ```
   Content-Type: text/event-stream; charset=utf-8
   Cache-Control: no-cache, no-transform
   X-Accel-Buffering: no
   ```
   Also copy `X-Colorfly-Run-Id`, `X-Colorfly-Api-Version` and `X-Request-Id` from the agent.
5. **Timeouts.** While a run is going, the agent sends a heartbeat line (`: ping`) every 15 seconds.
   - Set your proxy's request timeout to at least the agent's run deadline **plus 30 seconds**. The deadline is 120 s by default, so use 150 s; we'll confirm the production value.
   - Load balancers, IIS/ARR, nginx and gateways in front of your backend must allow at least **120 seconds idle** and must not buffer this route.
6. **If the app disconnects** (the user closes the chat), close the connection to the agent as well. The agent then stops the run.
7. **If the agent connection drops mid-answer**, close the app's connection. Don't add anything to the stream. The widget keeps what it has and shows that the answer was cut off.

### 6.2 Settings for common servers

| Server | What to set for this route |
|---|---|
| ASP.NET (.NET Framework) | `Response.BufferOutput = false`; write and `Response.Flush()` per chunk; turn off dynamic compression for the path; raise `executionTimeout` |
| ASP.NET Core | Turn off response buffering and compression for the path; `await Response.Body.FlushAsync()` per chunk; use `HttpCompletionOption.ResponseHeadersRead` on the outgoing call |
| IIS / ARR in front | `responseBufferLimit="0"` on the ARR proxy; no dynamic compression for the path |
| nginx in front | `proxy_buffering off; gzip off; proxy_read_timeout 150s;` |
| Java (Spring) | `StreamingResponseBody`, or a servlet with `flushBuffer()` per chunk; no compression filter on the path |
| Node | Pipe the response stream directly; no `compression()` middleware on the path |

### 6.3 What a stream looks like

You don't need to read it, but this is useful for testing:

```
data: {"type":"RUN_STARTED","threadId":"5f0c…","runId":"b7d1…"}

data: {"type":"TEXT_MESSAGE_CONTENT","messageId":"…","delta":"Activation MTD is "}

: ping

data: {"type":"RUN_FINISHED","threadId":"5f0c…","runId":"b7d1…","result":{…}}
```

Every stream ends with exactly one `RUN_FINISHED` or `RUN_ERROR` event.

### 6.4 Voice questions (`POST /v1/voice/transcriptions`)

The user taps the microphone and speaks (up to 30 seconds). The widget uploads the clip, and the agent sends back the text. **This starts no run**: the widget puts the text into the input box, and the question is sent only when the user taps Send, as a normal run.

- **Request:** `multipart/form-data` with the parts `audio` (an m4a clip: AAC, mono, 16 kHz, about 120 KB for 30 s), `languageHint` (`auto`) and, after the first question, `threadId`. Forward the body unchanged, and copy the app's `Content-Type` header **including its `boundary=…`**. Without the boundary the agent can't read the form.
- **Response:** `200` JSON `{"transcriptionId", "text", "language", "codeMix", "confidence", "lowConfidence", "durationMs", "message"?}`. Pass it on unchanged. An empty `text` means nothing was heard.
- **Errors to pass on unchanged:** 400 (clip missing, too long, too short or not audio), 403 `VOICE_DISABLED`, 429, and 503 `STT_UNAVAILABLE` ("Voice is unavailable; please type.").
- **Timeout:** 30 seconds is enough; transcription normally takes a few seconds.
- **Privacy:** don't store or log the audio or the text. The agent keeps neither.

If you don't want voice at all, don't expose this route, and set `voice(false)` in the app's widget config so the microphone is hidden.

## 7. Responses and errors

### 7.1 Your own errors

Use the same JSON shape as the agent, so the widget can show the message:

```json
{ "error": { "code": "UNAUTHORIZED", "message": "Your session has ended. Sign in again.", "auditId": null, "details": [] } }
```

| When | Status | `code` (your choice) |
|---|---|---|
| User token missing, invalid or expired | **401** | e.g. `UNAUTHORIZED` |
| User may not use the assistant | 403 | e.g. `NOT_ALLOWED` |
| Bad path id or body too large | 400 | `VALIDATION_FAILED` |
| Agent rejected **your tenant secret** (agent 401) | **502**, never 401 | e.g. `UPSTREAM_AUTH` |
| Agent cannot be reached | 502 | e.g. `UPSTREAM_UNAVAILABLE` |
| Agent did not answer within your timeout | 504 | e.g. `UPSTREAM_TIMEOUT` |

**Reserve 401 for "this user is not signed in".** The widget treats any 401 as the user's session ending and asks the app to sign the user in again. A wrong tenant secret is your configuration problem, not the user's, so return it as 502 with a neutral message such as "The assistant is not available right now", and alert your team.

### 7.2 The agent's errors

Apart from the agent's 401, **pass the agent's status, body and `Retry-After` header back unchanged**. The messages are already written for end users.

| Agent status | Meaning | Examples |
|---|---|---|
| 400 | Bad request | Bad id, feedback while the run is still going, expired confirmation |
| 403 | `TENANT_DISABLED`, `USER_BLOCKED` | "Reporting is paused for your company." |
| 404 | Not found, or belongs to another user | A conversation, run, confirmation or file of someone else |
| 409 | `THREAD_BUSY` | "Still working on your last question." |
| 429 | `RATE_LIMITED`, always with `Retry-After` | Section 8 |
| 503 | `SERVICE_STOPPING` | The agent is restarting |
| 500 | `INTERNAL` | Contains an `auditId` we can trace |

The agent only gives these as HTTP statuses **before** a stream starts. Once a stream has started, problems arrive as a `RUN_ERROR` event inside the stream, which you simply pass on.

### 7.3 Normal answers

| Route | Success | Notes |
|---|---|---|
| Run | 200, event stream | Section 6 |
| Cancel | **202** while stopping, **200** if the run had already ended | Empty or small JSON body |
| Feedback | 200 | Body `{"runId": "...", "rating": "up" \| "down", "comment"?: "…"}`; one rating per run |
| Confirmation | 200 | Body `{"decision": "approve" \| "reject"}`; answer includes `status` and a `message` for the user |
| File | 200, file bytes | Stream it; don't load it whole. Copy `Content-Type` (xlsx or `text/csv`), `Content-Length` and `Content-Disposition` |
| Voice | 200, JSON | Section 6.4 |

Copy `X-Colorfly-Api-Version` and `X-Request-Id` on every response. Do not pass on `Set-Cookie` or any other header from the agent.

## 8. Limits to expect

The agent limits runs per company and per user. All your users share the company limits.

| Limit | Value | Answer |
|---|---|---|
| Questions started, per company | 60 per minute | 429 with `Retry-After` |
| Questions running at once, per company | 10 | 429 with `Retry-After: 5` |
| Questions started, per user | 10 per minute | 429 with `Retry-After` |
| Questions running at once, per user | 2 | 429 with `Retry-After: 5` |
| Voice clips, per user | 10 per minute | 429 with `Retry-After` |
| Voice clips, per company | 60 per minute | 429 with `Retry-After` |
| Other calls, per user | 120 per minute | 429 |
| Failed authentications, per IP address | more than 10 in 60 s blocks the IP for 15 minutes | 429 on every call |

Don't add retries of your own on 429. Pass it back; the widget shows the message and the user can ask again.

## 9. Logging

- Log one line per call: time, route, USER_CODE, role, status, duration, your `X-Request-Id` and the agent's `X-Colorfly-Run-Id`.
- **Never log** the tenant secret, the user's token, request or response bodies (questions and answers contain business figures), voice clips or their text, or file contents.

## 10. Test checklist

Run these against the agent's staging server before going live.

| # | Test | Expected |
|---|---|---|
| 1 | Ask a question in the widget | The answer appears in pieces while it is written, not all at once at the end |
| 2 | Ask something slow (a long period) | No timeout before the agent finishes; `: ping` lines keep the connection open |
| 3 | Tap Stop while an answer is being written | The answer stops; cancel returns 202 or 200 |
| 4 | Call any route without a token, or with an expired one | 401 from your backend; nothing reaches the agent |
| 5 | Send `X-Colorfly-User: SOMEONE_ELSE` from a test client | Ignored; the agent sees the signed-in user's code |
| 6 | Sign in as an ASM and ask for all-India sales | Only the ASM's own area appears |
| 7 | Sign in as a dealer | Only the dealer's own figures appear |
| 8 | Sign in with a user code that is not in Dealer Mapping | The answer is the `SCOPE_UNRESOLVED` message, and no data |
| 9 | Configure a wrong tenant secret | Widget shows "not available" (your 502), **not** "sign in again"; your alert fires; no retry loop |
| 10 | Ask 11 questions within a minute as one user | The 11th gets 429 with `Retry-After`; the widget shows the message |
| 11 | Ask for an Excel export and tap Open | The file downloads and opens |
| 12 | Thumbs up on an answer, then again | First 200; the second is refused (one rating per answer) |
| 13 | Request `{base}/admin/anything` or `{base}/v1/unknown` | 404 from your backend; nothing reaches the agent |
| 14 | Request a path id containing `..` or `%2F` | 400; nothing reaches the agent |
| 15 | Tap the microphone, say "sales of last month", tap the square | The text appears in the input box and nothing is sent until you tap Send |
| 16 | Tap the microphone and stay silent for a few seconds | "I couldn't hear anything. Please try again or type." |
| 17 | Check your logs after these tests | No secret, token, question text, answer text or audio appears |

## 11. What we provide, what you provide

| We (Colorfly) provide | You provide |
|---|---|
| Agent base URL for staging and production | Your backend base URL for the widget |
| Tenant identifier (`tn_…`) and secret (`sk_…`), shared over a secure channel | Mapping from your session to USER_CODE (or DealerCode) and role |
| The widget library and integration guide (`README.md`) | The list of ADMIN USER_CODEs |
| The production run deadline, so you can set the timeout | Your backend's outgoing IP addresses, if we restrict by IP |
