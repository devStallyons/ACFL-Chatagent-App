# Colorfly AI Reporting Agent: backend

The Colorfly AI Reporting Agent is a .NET 10 service. Users ask sales, stock and target questions in English, Hindi or
Hinglish. The service answers with text, tables, charts and Excel/PDF files, using live data from the distributor's
SQL Server database. It reads that database **read-only**, only through the views of the `ai` schema, and only the
rows the user may see.

This repository has everything needed to run it on a local computer with Docker. Nothing else needs to be installed.

## Contents

1. [How it works](#how-it-works)
2. [What is in this repository](#what-is-in-this-repository)
3. [First start on a local computer](#first-start-on-a-local-computer)
4. [Connect your own database](#connect-your-own-database)
5. [Try it](#try-it)
6. [Databases and migrations](#databases-and-migrations)
7. [Calling the API](#calling-the-api)
8. [Admin CLI](#admin-cli)
9. [Running it on a server](#running-it-on-a-server)
10. [Troubleshooting](#troubleshooting)

## How it works

```
 Mobile / web app ──► your backend (checks your own login)
                          │  POST /v1/agent/runs  + tenant secret + user code + role
                          ▼
 ┌──────────────────── Colorfly agent service (this code) ────────────────────┐
 │ 1. Checks the tenant secret and resolves which rows the user may see       │
 │ 2. Sends the question to Claude (claude-opus-5-5) with a set of tools      │
 │ 3. Claude picks a report or metric from the catalogue, or writes SQL       │
 │ 4. The SQL guard checks every query: SELECT only, ai views only, the       │
 │    user's row scope added, row and time limits                             │
 │ 5. Runs the query on the tenant database (read-only login)                 │
 │ 6. Checks the figures, then streams the answer back as events              │
 │    (text, table, chart, file, question back, confirmation)                 │
 └────────────────────────────────────────────────────────────────────────────┘
        │                          │                              │
        ▼                          ▼                              ▼
 Agent database             Tenant database(s)             Claude API
 colorfly_agent             (distributor's SQL Server,     (Anthropic)
 chats, audit, cost,        read through the ai views)
 schedules, files
```

Main ideas:

- **Tenant**: one distributor database. Each tenant is registered once with `colorfly-admin tenant add`. Registration
  gives it an identifier (`tn_...`) and a secret (`sk_...`). The registry is a small SQLite file
  (`/var/lib/colorfly/registry/tenants.db`), separate from the agent database. The database passwords in it are
  encrypted, and the secrets are stored only as hashes.
- **User and role**: every request names the user (`USER_CODE` from `TBL_USER_MAS`, or the dealer code) and their
  portal role (SH, BM, ZM, ZSM, ASM, ABM, SO, TSE, MDD, SMD, DEALER, ADMIN). The view `ai.user_scope` decides which
  dealers and MDDs that user may see. The service adds that filter to every query.
- **Catalogue** (`catalogue/`): the reports, metrics, dimensions and joins the agent may use, written in YAML on top of
  the `ai` views. Most questions are answered through it. Free SQL ("Tier 3") is allowed only for the roles the tenant
  allows, and always goes through the SQL guard (`guard/`).
- **Prompts and tools** (`prompts/`, `tools/`): the instructions and tool definitions sent to Claude.
- **Answers** are streamed as server-sent events (AG-UI protocol). The event types are in `contracts/events/`.
- **Background jobs** (scheduled reports, deliveries, exports, retention) run inside the same service with Hangfire,
  stored in the agent database.

## What is in this repository

| Path | What it is |
|---|---|
| `src/Colorfly.Agent.Api` | The service: chat API (port 8080) and admin API (port 8081) |
| `src/Colorfly.Agent.Cli` | `colorfly-admin`, the command line for tenants, users, migrations, keys, usage |
| `src/Colorfly.Agent.Core` | Agent loop, answers, exports |
| `src/Colorfly.Agent.Catalogue` | Loads the catalogue and turns reports and metrics into SQL |
| `src/Colorfly.Agent.SqlGuard` | Checks and rewrites every SQL query before it runs |
| `src/Colorfly.Agent.Infrastructure` | Database access, tenant registry, Claude client, email/WhatsApp, voice |
| `src/Colorfly.Agent.Migrations` | SQL scripts of the agent database and the migration runner |
| `src/Colorfly.Agent.Eval` | Accuracy checks with golden question sets |
| `catalogue/`, `prompts/`, `tools/`, `guard/`, `config/`, `templates/` | Data files the service reads at run time |
| `contracts/` | OpenAPI of the chat and admin APIs, event schemas |
| `schemas/` | JSON schemas of the catalogue files |
| `docker/agent.Dockerfile` | Production image |
| `docker/sqlserver/ai/` | The `ai` views to install in a tenant database (for the DBA) |
| `docker/sqlserver/init/` | Local SQL Server setup: agent database, logins, two test databases with made-up data |
| `scripts/dev/` | Local helper scripts (secrets, start, tenant registration) |
| `testclient/` | Web test chat (port 8300) and the relay it uses. Development and staging only |
| `chat-agent/` | Second test chat page with portal sign-in (https, port 5174). Development only |
| `compose.yaml` | The local stack |

## First start on a local computer

**You need:** Docker Desktop (Windows, macOS) or Docker Engine with the Compose plugin (Linux), with enough memory for
SQL Server (at least 2 GB for it). For real answers you also need an Anthropic Claude API key. Without one the service
starts, but the chat only gives a placeholder answer.

Free local ports: 8080, 8081, 8300, 5174, 8025, 18888, 14333.

Clone the `backend` branch and run every command in its root folder:

```sh
git clone -b backend https://github.com/devStallyons/ACFL-Chatagent-App.git colorfly-backend
cd colorfly-backend
```

1. **Settings.** Create `.env` from the example (`.env` is never committed):
   ```sh
   cp .env.example .env
   ```
   Set four passwords: `MSSQL_SA_PASSWORD`, `COLORFLY_DEV_SQL_APP_PASSWORD`, `COLORFLY_DEV_SQL_MIGRATOR_PASSWORD`,
   `COLORFLY_DEV_SQL_TENANT_PASSWORD`. Each needs at least 12 characters from 3 of upper case, lower case, digits and
   symbols. Avoid `; ' " $ { } \` and spaces, because the values go into connection strings. Set `ANTHROPIC_API_KEY`
   for real answers.

2. **Start the stack.** The first start downloads and builds images, which takes several minutes:
   ```sh
   docker compose up -d --build
   ```
   This does the following, in order:
   - `certs` makes a local certificate authority, a TLS certificate for SQL Server and the service's own keys under
     `.secrets/` (never committed; keep this folder, see [Databases and migrations](#databases-and-migrations)).
   - `sqlserver` starts SQL Server 2025. From your computer it is reachable on `localhost,14333`.
   - `sqlinit` runs `docker/sqlserver/init/*.sql` at every start (safe to repeat). It creates the empty agent database `colorfly_agent` with two
     logins: `colorfly_migrator` changes the tables, `colorfly_app` is what the service runs with. It also creates
     two test tenant databases with made-up data, `colorfly_fake_a` and `colorfly_fake_b`.
   - `dev` is a .NET 10 SDK container with this repository mounted at `/workspace`. All builds and commands run in it.
   - `mailpit` (test mailbox) and `aspire-dashboard` (logs and traces).
   - `testclient-relay` and `testclient-web` (the web test chat).

3. **Create the agent's tables** (see [Databases and migrations](#databases-and-migrations)):
   ```sh
   docker compose exec dev dotnet run --project src/Colorfly.Agent.Cli -- db migrate
   ```

4. **Build and start the service:**
   ```sh
   docker compose exec dev bash scripts/dev/run-agent.sh
   ```
   It builds the service and keeps it running in this terminal. The log is in `/tmp/colorfly-agent-run.log` inside the
   `dev` container. Ctrl+C stops it. After this first build, the service also starts by itself whenever the `dev`
   container starts (`docker compose restart dev`). After a code change, run the same command again to build and
   restart.

5. **Check** that it is up: http://localhost:8080/health/ready answers `{"status":"ready"}`.

6. **Register the two test tenants**, so you can try the chat with made-up data:
   ```sh
   docker compose exec -T -e COLORFLY_SEED_SYNTHETIC=yes dev bash scripts/dev/seed-tenants.sh
   docker compose restart dev testclient-relay
   ```
   The tenant identifiers and secrets go into `.secrets/dev-tenants.json`.

## Connect your own database

1. **The DBA prepares the distributor database** (once per database). They create the `ai` schema, the 13 views, the
   role `ai_reader` and a read-only login for the agent. The scripts, their order and what each view reads are in
   `docker/sqlserver/ai/README.md`. The only part to adapt is the role mapping list at the top of `ai_user_scope.sql`,
   if your portal role names differ.
2. **Describe it** in `.secrets/tenants.env`. Copy `scripts/dev/tenants.env.example`, then fill in one block per
   database: server, port, database, login, password, encryption, and which users may use it in the test chat.
   `HOST=sqlserver` means the SQL Server of this stack; any other host is a remote server.
3. **Register it** and restart:
   ```sh
   docker compose exec -T dev bash scripts/dev/seed-tenants.sh
   docker compose restart dev testclient-relay
   ```
   Registration tests the connection first. It refuses a server whose TLS certificate cannot be checked (unless
   `TRUST_SERVER_CERTIFICATE=yes`), a login that can write, and a login that can read outside the `ai` schema.

Outside the test scripts, register a tenant directly with the CLI. The password is read from standard input, and the
secret is printed once:

```sh
printf '%s' 'the-password' | docker compose exec -T dev dotnet run --project src/Colorfly.Agent.Cli -- tenant add \
  --name "Distributor A" --host sql.example.com --port 1433 --database DISTRIBUTOR_DB \
  --username ai_reader_login --encrypt Strict --password-stdin
```

## Try it

- **Web test chat:** http://localhost:8300. Pick a tenant and a user, then ask, for example, "How many activations were
  there yesterday?"
- **Chat with portal sign-in** (email and password from `TBL_USER_MAS` of the tenant database):
  ```sh
  docker compose --profile dev --profile chat-agent up -d testclient-relay chat-agent
  ```
  then open https://localhost:5174. It is served over https, because browsers allow the microphone only on a secure
  page. The certificate comes from the development CA (`.secrets/ca/dev-ca.crt`); a browser that does not trust that CA
  warns once (Advanced, then Proceed).
- **Emails** the service sends in development: http://localhost:8025 (Mailpit).
- **Logs and traces:** http://localhost:18888.

The two test chats are for development and testing only. In production your own backend calls the API (next sections).

## Databases and migrations

The service uses three stores:

| Store | What is in it | Where |
|---|---|---|
| Agent database `colorfly_agent` (SQL Server) | Chats and memory, model calls and cost, audit trail, feedback, files, schedules, deliveries, Hangfire jobs | Schemas `app`, `audit`, `ops`, `hangfire` |
| Tenant registry (SQLite file) | Tenants, their connection details (passwords encrypted), hashed secrets, hashed admin keys | `/var/lib/colorfly/registry/tenants.db` (volume `registry`) |
| Tenant databases (distributor's SQL Server) | The business data. **Never written**; read only through the `ai` views | Your servers |

**Agent database migrations.** The scripts are in `src/Colorfly.Agent.Migrations/Scripts/` and are built into the
service and the CLI:

- `Agent/0001_...` to `0030_...`: tables, in order. Each script runs once and is recorded in the database.
- `Grants/0001_app_grants.sql`: the rights of `colorfly_app`, applied again on every migration. The service may
  change data in `app`, but may only add rows to `audit`, and may never change the table structure.
- Hangfire's own tables are installed by the same command.
- `scripts.sha256` holds a checksum of every script. A script that was already applied must never be edited: add a new
  numbered script instead.

Commands (in the `dev` container):

```sh
dotnet run --project src/Colorfly.Agent.Cli -- db status     # every script: applied (UTC time) or pending
dotnet run --project src/Colorfly.Agent.Cli -- db migrate    # apply pending scripts, install Hangfire, re-apply grants
```

`db migrate` uses the connection string in `ConnectionStrings__AgentDbMigrator` (the `colorfly_migrator` login). In
the production image the command is `colorfly-admin db migrate`.

**When migrations run:**

- **Development:** the service also migrates by itself at startup (`Colorfly__Db__MigrateOnStartup` is on by default
  in Development). It becomes ready only after the migration finished.
- **Staging and production:** off by default. Run `colorfly-admin db migrate` before you start a new version, then
  start the service. Set `Colorfly__Db__MigrateOnStartup=true` only if you want the service to do it itself. Then the
  service needs the migrator connection string as well.

If a script fails, nothing after it runs, and the error names the script and the SQL error. Fix the cause and run
`db migrate` again.

**The tenant registry** creates and upgrades itself when the service or CLI opens it. Back it up with
`colorfly-admin registry backup`.

**Keys: do not lose them.** `.secrets/agent/` (locally), or the secret files on a server, hold:

- the certificate that encrypts the stored tenant passwords;
- the pepper of the tenant secret hashes;
- the pepper of the admin key hashes.

Without them, the registered tenants and admin keys can no longer be used. Back them up together with the registry,
and keep `.secrets/` while the databases exist. `docker compose down -v` deletes the databases and the registry.

## Calling the API

The full description is `contracts/openapi.json` (chat API, port 8080) and `contracts/openapi.admin.json` (admin API,
port 8081).

Every chat API call needs these headers:

| Header | Value |
|---|---|
| `Authorization` | `Bearer sk_...`: the tenant secret. **Keep it on your server, never in a mobile app** |
| `X-Colorfly-Tenant` | `tn_...`: the tenant identifier |
| `X-Colorfly-User` | The user's `USER_CODE`, or the dealer code for role DEALER |
| `X-Colorfly-Role` | `ADMIN`, `SH`, `BM`, `ZM`, `ZSM`, `ASM`, `ABM`, `SO`, `TSE`, `MDD`, `SMD` or `DEALER` |
| `X-Colorfly-Client` | `android/<version>`, `ios/<version>` or `web/<version>` |

Ask a question (the answer streams back as server-sent events):

```sh
curl -N http://localhost:8080/v1/agent/runs \
  -H "Authorization: Bearer sk_..." -H "X-Colorfly-Tenant: tn_..." \
  -H "X-Colorfly-User: SH-1" -H "X-Colorfly-Role: SH" -H "X-Colorfly-Client: web/1.0.0" \
  -H "Content-Type: application/json" \
  -d '{"threadId":"th_12345678","runId":"run_12345678","messages":[{"id":"msg_00000001","role":"user","content":"How many activations were there yesterday?"}]}'
```

Use a new `runId` for every question, and the same `threadId` for the questions of one conversation.

| Call | What it does |
|---|---|
| `POST /v1/agent/runs` | Ask a question; the answer streams back |
| `POST /v1/agent/runs/{runId}/cancel` | Stop an answer |
| `POST /v1/feedback` | Thumb up or down |
| `POST /v1/confirmations/{confirmationId}` | Approve or reject a proposed action (schedule, delivery) |
| `GET /v1/files/{fileId}` | Download an Excel or PDF file of an answer |
| `GET /v1/results/{handle}` | More rows of a long table |
| `GET /v1/threads`, `GET /v1/threads/{id}/messages`, `DELETE /v1/threads/{id}` | Past conversations |
| `GET /v1/schedules`, `GET /v1/schedules/{id}`, `DELETE /v1/schedules/{id}` | Scheduled reports |
| `POST /v1/voice/transcriptions` | Turn a short voice clip into text |
| `GET /health/live`, `GET /health/ready` | Health checks |

Errors are JSON: `{"error":{"code":"...","message":"..."}}`. When the answer is `429` or `503`, retry after the
`Retry-After` header.

The admin API (port 8081) needs an admin key: create one with `colorfly-admin admin-key create`. Never expose port
8081 to the internet.

## Admin CLI

In the `dev` container: `dotnet run --project src/Colorfly.Agent.Cli -- <command>`. In the production image:
`colorfly-admin <command>`. Add `--help` to any command.

| Command | For |
|---|---|
| `db migrate`, `db status` | Agent database migrations |
| `tenant add/list/show/update/enable/disable/test/rotate-secret/revoke-secret/delete` | Tenants |
| `registry backup` | Back up the tenant registry |
| `admin-key create/list/revoke` | Keys of the admin API |
| `users`, `scope`, `role-policy`, `alias` | Users, their row scope, what each role may do, place names |
| `catalogue` | Reports and metrics the agent can use |
| `usage`, `prices` | Model usage and cost |
| `audit` | The audit trail |
| `deliveries`, `contacts`, `whatsapp` | Email and WhatsApp delivery |
| `golden`, `eval`, `promotions` | Accuracy checks and feedback review |
| `voice`, `jobs`, `health` | Speech-to-text, background jobs, readiness |

## Running it on a server

Build the production image (API and `colorfly-admin` in one image, with the data files in `/app/data`):

```sh
docker build -f docker/agent.Dockerfile --build-arg GIT_SHA=$(git rev-parse HEAD) -t colorfly-aiagent:<version> .
```

To try it locally next to the stack: `docker compose --profile runtime up -d --no-deps agent` (API on port 9080).

What the container needs:

| Setting | Value |
|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` (or `Staging`) |
| `ConnectionStrings__AgentDb` | Agent database with the `colorfly_app` login, `Encrypt=Strict` |
| `ConnectionStrings__AgentDbMigrator` | Agent database with the migrator login: only where `db migrate` runs |
| `ANTHROPIC_API_KEY` | The Claude API key |
| `Colorfly__DataProtection__CertificatePath` | Path of the certificate (.pfx) that encrypts stored secrets |
| Secret files in `/run/secrets` | `Colorfly__DataProtection__CertificatePassword`, `Colorfly__Security__SecretPeppers__1`, `Admin__KeyPepper`. Each file name is the setting and the file holds its value. `scripts/dev/init-secrets.sh` shows how to make them |
| Volumes | `/var/lib/colorfly/registry` (tenant registry), `/var/lib/colorfly/keys` (key ring), `/var/lib/colorfly/files` (exported files) |
| Ports | 8080 public chat API (behind your HTTPS proxy), 8081 admin API (internal only) |

Steps for a new version: back up the registry and the agent database, run `colorfly-admin db migrate`, then start the
new image and wait for `/health/ready`. The test chats (`testclient/`, `chat-agent/`) are not deployed to production.

## Troubleshooting

| Problem | Cause and fix |
|---|---|
| `docker compose up` stops with "Set ... in .env" | A password in `.env` is empty |
| `sqlinit` fails | A password does not meet the SQL Server policy (12+ characters, 3 of 4 classes) |
| `/health/ready` never answers | The service was not built yet: run step 4. See `/tmp/colorfly-agent-run.log` in the `dev` container |
| The chat answers with a placeholder | `ANTHROPIC_API_KEY` is not set in `.env`. After setting it, run `docker compose up -d` (a plain restart does not read `.env` again) |
| `tenant add` fails on TLS | The server certificate is not trusted: set `HOST_NAME_IN_CERTIFICATE`, or (only with the server owner's agreement) `TRUST_SERVER_CERTIFICATE=yes` with `ENCRYPT=Mandatory` |
| `tenant add` fails on rights | The login can write or read outside `ai`: give it only the `ai_reader` role |
| Answers say the user has no data | `ai.user_scope` has no rows for that user code and role: check the role mapping in `ai_user_scope.sql` |
| `MIGRATION_FAILED: <script>` | The named script failed. Fix the cause (often the migrator login's rights) and run `db migrate` again |

## Stop and clean up

```sh
docker compose down          # stop; the data stays in Docker volumes
docker compose down -v       # stop and DELETE the databases, the registry and the exported files
```
