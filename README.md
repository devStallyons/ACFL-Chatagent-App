# Colorfly chat widget for Android

`colorfly-chat/` is the widget: an Android library (Java, minSdk 24, AppCompat only). It is a native chat with the
Colorfly reporting agent, opened from a round button. It has **no login of its own**: the host app signs its users in
and tells the widget who the user is.

`app/` (ACFL App) is a sample host app that shows how to plug it in.

## Add it to an app

1. Copy the `colorfly-chat` folder into the project and add it:
   ```kotlin
   // settings.gradle.kts
   include(":colorfly-chat")
   // app/build.gradle.kts
   dependencies { implementation(project(":colorfly-chat")) }
   ```
   (or build `colorfly-chat/build/outputs/aar/colorfly-chat-release.aar` with `./gradlew :colorfly-chat:assembleRelease`
   and add the AAR with `androidx.appcompat:appcompat`).
2. Set it up once your user is signed in, best in `Application.onCreate` as well, so it still works after Android
   restarted the app:
   ```java
   ColorflyChat.init(context, new ColorflyChat.Config(
           "https://api.example.com/colorfly",                          // your backend (https)
           () -> Map.of("Authorization", "Bearer " + session.token()))); // your user's token for your backend
   ```
   `headers()` runs off the main thread before every call. When your backend answers 401, the widget calls
   `onUnauthorized()` (override it to drop or refresh the token) and tries once more.
3. Show it:
   ```java
   ColorflyChat.addFloatingButton(activity);   // round button in the bottom corner
   // or, from your own button or menu:
   ColorflyChat.open(context);
   ```
4. When your user signs out: `ColorflyChat.reset();`

Optional:

```java
config.title("Sales assistant")
      .subtitle(user.name())                                   // second line under the title
      .emptyText("Ask about your business", "Sales, dealers, stock and targets …")
      .suggestions("What were my sales last month?", "Top 10 dealers this year")   // tap-to-ask examples
      .voice(false);                                           // hide the microphone (on by default)
```

Voice: the widget adds the `RECORD_AUDIO` permission and asks for it only when the user first taps the microphone. To
leave voice out of your app entirely, remove the permission in your manifest; the widget then hides the microphone:

```xml
<uses-permission android:name="android.permission.RECORD_AUDIO" tools:node="remove" />
```

## What the backend must do

The tenant secret of the Colorfly agent must never be in the app. The widget calls **your backend**, which checks
your own token and forwards the call to the Colorfly agent API with:

- `Authorization: Bearer <tenant secret>` and `X-Colorfly-Tenant: <tenant id>`
- `X-Colorfly-User: <USER_CODE>`, `X-Colorfly-Role: <role>`, `X-Colorfly-Client: android/<app version>`

| Widget call (under the base address) | Colorfly API |
|---|---|
| `POST /v1/agent/runs` (answer streams back as server-sent events; do not buffer) | same path |
| `POST /v1/agent/runs/{runId}/cancel` | same path |
| `POST /v1/feedback` | same path |
| `POST /v1/confirmations/{confirmationId}` | same path |
| `GET /v1/files/{fileId}` | same path |
| `POST /v1/voice/transcriptions` (multipart audio clip; keep the `Content-Type` with its boundary) | same path |

Pass the agent's status codes, JSON error bodies (`{"error":{"code","message"}}`) and `Retry-After` through unchanged,
with one exception: when the agent answers 401 (your tenant secret is wrong), answer 502, because the widget treats any 401
as the user being signed out. Answer 401 only when your own token is not valid.

The full rules (headers, role mapping, streaming without buffering, timeouts, limits, logging, a test checklist) are in
[docs/backend-proxy-spec.md](docs/backend-proxy-spec.md).

## What the widget shows

A welcome screen with tap-to-ask example questions; streaming text with typing dots and the agent's step
("Fetching the figures…"); how it understood the question and the data date; one-row answers as a grid of figure
cards; tables with striped rows that scroll sideways; bar charts; notices; questions back as option buttons;
Excel/PDF files to open; Approve/Reject cards; errors with Try again; copy, thumbs up and thumbs down under each
answer; Stop and New chat; a microphone to speak a question (up to 30 s; the text goes into the box for the user to
check and send, nothing is sent by itself). Indian digit grouping, ₹ Cr / lakh, dates in IST. Light and dark. The conversation
stays while the app runs (closing the chat or turning the phone keeps it). Not yet: past chats.

All its resources start with `colorfly_` and it has its own theme, so it does not clash with the host app.

## Run the sample against the Colorfly dev server

This part is for the Colorfly team: it needs the Colorfly dev stack on the PC. Debug builds of the sample work in one
of two ways, set in `local.properties` (never committed):

- **Pick a user (role) — no login.** Only `colorfly.dev.tenant=<tenant key>`. Tapping the chat button asks which user
  to chat as: "Continue as" the last one, a preset user of the company, or any role with a typed USER_CODE. Changing
  the user starts a new chat. The phone reaches the localhost-only web test client over USB:
  ```sh
  adb reverse tcp:8300 tcp:8300   # http://localhost:8300 = testclient-web, which passes the chosen user to the relay
  ./gradlew installDebug
  ```
  This works over USB only, on purpose: the Wi-Fi dev server (5173) lets nobody choose a user without signing in.
  To offer real users of the company, add `colorfly.dev.users=SH:<USER_CODE>,SO:<USER_CODE>,…` (one per role you
  test). They replace the relay's preset users, which may be placeholders the agent does not know ("Your user code is
  not linked to any area").
- **Signed in.** Also `colorfly.dev.email=...` and `colorfly.dev.password=...`: the sample signs in to the relay with
  that portal login (no screen) and chats as that user, as below.

Questions go to the real agent and its Claude model.

1. On the PC (in `colorfly-aiagent`): `docker compose --profile dev --profile chat-agent up -d testclient-relay chat-agent`
2. Phone on USB with USB debugging:
   ```sh
   adb reverse tcp:5173 tcp:5174   # the phone reaches the dev server as https://localhost:5173;
                                   # 5174 is chat-agent's port on the PC's 127.0.0.1
   ./gradlew installDebug
   ```
   Over Wi-Fi instead: `colorfly.dev.server=https://<PC network address>:5173` in `local.properties`.

Debug builds of the sample trust the Colorfly dev CA (`app/src/debug/res/raw/colorfly_dev_ca.crt`, public certificate
only). The widget itself trusts what the host app trusts.

## Tests

```sh
./gradlew test               # event stream, answer blocks, formats, voice upload, sample's cookie jar and user picker
./gradlew assembleDebug lint
```
