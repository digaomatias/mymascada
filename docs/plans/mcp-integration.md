# MCP integration for MyMascada

Status: phase 1 (authenticated MCP endpoint) is live at `https://api.mymascada.com/mcp` (#351). Phase 2 (OAuth account linking for Claude) is implemented: Claude's apps and Claude Code register themselves, the user approves on a MyMascada consent page, and Settings → Connected apps lists and disconnects them. The endpoint is off by default outside Development (`Mcp:Enabled`). Dependency upgrades shipped separately in #348.
Reviewed: 2026-12-02 (Pacific/Auckland).

## Goal

Let an authenticated LLM client manage a user's MyMascada finances: inspect accounts and transactions, categorize and review transactions, maintain categorization rules, synchronize linked banks, and explain spending, cash flow, budgets, and goals. The target client is Claude (claude.ai, the desktop and mobile apps, and Claude Code). Other OAuth MCP clients would need their redirect URIs added: registration currently accepts only Claude's hosted callback and loopback callbacks, so local apps such as Claude Code and OpenBot can connect (ChatGPT's `chatgpt.com` callback, for example, is refused).

MyMascada remains the source of truth. Financial operations go through its application services and authorization checks. The MCP layer translates tool arguments and results; it does not provide SQL access or accept a user ID from the model.

## Run an MCP client

The endpoint is registered only when `Mcp:Enabled` is true. It defaults to true in Development and false everywhere else, so merging and deploying the code does not expose `/mcp`. To enable it on a server, set the environment variable `Mcp__Enabled=true` for the API and restart it.

### Connect Claude

In Claude (web, desktop or mobile), add a custom connector with the URL `https://api.mymascada.com/mcp` and leave the OAuth settings on their defaults. Claude finds the authorization server, registers itself, and opens MyMascada's consent page. For Claude Code, run `claude mcp add --transport http mymascada https://api.mymascada.com/mcp`, then `/mcp` in Claude Code to sign in.

The consent page offers read access, plus changes only when the user ticks "Also allow changes". Settings → Connected apps lists each connection and disconnects it immediately.

### Local clients with a web sign-in token

In Development, `/mcp` also accepts the web app's own access JWT (`Mcp:AllowWebTokens`, default true only in Development). Use a client that supports Streamable HTTP with custom headers, point it at `http://localhost:5126/mcp`, and set the Authorization header to `Bearer <MyMascada access JWT>`. Outside Development it accepts only connector OAuth tokens unless an operator sets `Mcp:AllowWebTokens=true`. Do not set that in production: web-token callers skip the connector-only account and credential-version checks.

With the C# SDK, create a client and list the available tools.

```csharp
using System.Net.Http.Headers;
using ModelContextProtocol.Client;

using var http = new HttpClient();
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
    "Bearer", Environment.GetEnvironmentVariable("MYMASCADA_ACCESS_TOKEN"));

await using var client = await McpClient.CreateAsync(new HttpClientTransport(
    new HttpClientTransportOptions
    {
        Endpoint = new Uri("http://localhost:5126/mcp"),
        TransportMode = HttpTransportMode.StreamableHttp
    }, http));

var tools = await client.ListToolsAsync();
```

The endpoint registers 33 tools. A typical workflow lists accounts and searches for unreviewed transactions, previews a rule against recent transactions, categorizes selected transactions, reviews them separately, and reads a report in a specified currency. For bank sync, poll the job ID until a terminal status appears. The job state is process-local and expires.

The additional write tools edit account and manual transaction metadata, replace category splits, and update existing budgets, allocations and goals. Transfer reads use the transaction filters. Creation of accounts, manual transactions, budgets and goals, amount edits, deletions and transfer writes remain separate work. The relevant billing, safe retry and specific approval controls are prerequisites for those tools.

## Security fixes made alongside the endpoint

An adversarial review of the MCP change found pre-existing gaps that the new tools made easier to reach. These were fixed for both REST and MCP:

- Linking a bank feed, queueing a single-connection sync, and running the sync worker now require write access to the account (owner or accepted Manager share). Before, a Viewer could link their own bank feed to a shared account, and imports continued after a share was revoked.
- Every bank write that depends on a share rechecks write access inside the transaction that saves it, with `IAccountAccessService.LockWriteAccessAsync`. For a Manager share it takes `FOR SHARE` on the share row, so a revoke or downgrade waits for the write to commit, and a write that starts during an uncommitted revoke is denied once the revoke commits. This covers the Akahu link, sync imports, Akahu reauthorization/migration and `TRANSACTION/DELETE` webhooks. Webhook deletes are limited to the subscribing user's (`state`) connections for the webhook's Akahu account, falling back to all of that user's Akahu connections when the account is not stored yet (Akahu's classic-to-official migration window); before, they matched provider transaction IDs across every account. Deletes run under the same per-connection gate as syncs, so one cannot land between a sync's fetch and its insert.
- The sync worker re-reads the connection after taking the per-connection gate, and writes the connection's sync status and the sync log's outcome by ID, so it cannot write back a stale connection over a concurrent migration. Rows staged by a failed insert are discarded when the import transaction ends, so no later save writes them outside the lock.
- Hangfire sync jobs use the server shutdown token (via the existing `PerformContext` parameter, so queued jobs still bind) and throw on shutdown so Hangfire runs them again after the restart. The Akahu webhook stops on application shutdown but not when Akahu stops waiting, since a sync can outlast its timeout. The webhook replay lock now only claims the payload; processing runs outside it, so one slow sync no longer blocks other deliveries. A duplicate that arrives while the first copy is processing gets 503 so Akahu retries it.
- Syncs of the same connection are serialized in-process, so overlapping manual, sync-all and webhook syncs cannot both pass duplicate detection and import the same provider transaction. This assumes one API instance runs Hangfire and receives webhooks. A database uniqueness constraint on provider transaction identity remains a follow-up.
- Rule create and update reject categories that belong to another user. `PUT /rules/{id}` returns 404 again for a missing rule, and 400 for an unavailable category.
- Rule regular expressions run on the linear-time NonBacktracking engine. Existing patterns that need backreferences or lookarounds, or the `RightToLeft`/`ECMAScript` options, fall back to the backtracking engine with a 25 ms timeout. The pattern cache's size check, eviction and insert run under one lock, so it stays within its cap under concurrency.

Open findings from the same review, not fixed here:

- A transfer leg's default description names the counterparty account, which a Viewer of only one side can read. This also applies to REST.
- Bank imports do not count against the monthly transaction quota. This also applies to REST.
- Budgets have no stored currency. MCP budget edits require that accessible accounts use exactly one currency, but allocation amounts are reinterpreted if that currency changes.
- The `/mcp` Origin check compares against the request's own scheme and host, after forwarded headers are applied (trusted only from 172.16.0.0/12, the Docker network nginx-proxy-manager uses). If the proxy chain did not restore the https scheme, the check would reject browser requests rather than admit them. JWT authentication is the real control. Server-side clients send no Origin header.
- Upcoming-bill and budget calculations do work proportional to history rather than the requested page size.
- Split-total validation messages that include amounts are logged by the MediatR logging behaviour.
- Sync serialization does not cover multiple API processes; idempotent inserts keyed on account and provider transaction ID are needed. Adding that unique index needs a check of production data first: existing duplicate rows would make the migration fail, and removing them changes real financial records.
- Account ownership is not locked during bank writes (only Manager shares are), so a sync that overlaps an account deletion can still insert into the deleted account.

## Findings from the current code

| Capability | Existing implementation | Implication |
| --- | --- | --- |
| Authentication | `WebAPI/Extensions/AuthenticationServiceExtensions.cs`; `WebAPI/Services/CurrentUserService.cs` | JWT bearer authentication and an authenticated-by-default fallback policy exist. MCP can initially use the current user's identity. |
| Transaction search | `Application/Features/Transactions/Queries/GetTransactionsQuery.cs` | Reuse database filtering, pagination, summaries, account/category/date/amount filters, review state, and categorization state. |
| Categorization | `BulkAssignCategoryCommand`, categorization pipeline, candidates, categorization history | Reuse assignments and learning history; handle partial batch success explicitly. Assignment and marking reviewed are separate actions. |
| Rules | `Application/Features/Rules/Commands/CreateRuleCommand.cs` and rules queries | Creating, updating, testing, and suggesting reusable categorization rules already exist. |
| Bank synchronization | `SyncBankConnectionCommand`, `SyncAllConnectionsCommand`, `GetBankSyncJobStatusQuery` | Queue existing Hangfire work and expose job status; an accepted job is not a completed synchronization. |
| Bank status | Bank connection queries and DTOs | Return last sync time, connection health, and recent sync history without exposing provider credentials. |
| Insights | Reports queries and `ReportsController` | Reuse monthly summaries, cash-flow history, category trends, analytics, and upcoming bills. |
| Accounts | `AccountsController`, repositories, account mappers, account access service | Some behavior currently lives in controllers rather than application handlers. Extract shared application services where needed so MCP preserves ownership, sharing, and balance semantics. |
| Budgets and goals | Application feature commands and queries | Expose progress first, then management through the same application workflows. |
| Background work | `Program.cs`, `TransactionCategorizationJobService`, bank sync jobs, Akahu webhooks | Existing jobs support unattended work, but there is no general periodic bank-sync registration in the reviewed `Program.cs`. Inspect webhook and provider behavior before promising automatic freshness. |
| Billing limits | `UsageLimitMiddleware` | Limits are HTTP-path based. Direct MCP calls to application handlers need equivalent enforcement before exposing account or transaction creation. |

Paths above are relative to `src/Core/MyMascada.Application`, `src/Infrastructure/MyMascada.Infrastructure`, or `src/WebAPI/MyMascada.WebAPI`, as appropriate. Repository review establishes available code, not the health or freshness of production data or bank credentials.

## Server design

Host a Streamable HTTP MCP endpoint at `/mcp` within the existing ASP.NET Core API. This shares deployment, dependency injection, logging, and application services with the SaaS and self-hosted installation.

The API references the official `ModelContextProtocol.AspNetCore` SDK at verified stable version `2.4.0`. Use stateless HTTP handling and request-scoped dependencies, so authenticated identity and EF Core contexts are isolated per request. Support the protocol revisions offered by the SDK and validate compatibility with Claude, the target client.

```mermaid
flowchart TD
    Client["Claude (MCP client)"] --> MCP["Authenticated MCP tools"]
    MCP --> App["MyMascada application services"]
    App --> Data["User-scoped PostgreSQL queries"]
    App --> Jobs["Hangfire and bank providers"]
```

Proposed source organization:

- `WebAPI/Mcp/`: small tool classes grouped into transactions, categories/rules, accounts, bank sync, and insights.
- `WebAPI/Extensions/McpServiceExtensions.cs`: SDK registration, HTTP mapping, authorization, and rate limits.
- `Application/Features/`: shared application behavior extracted from controllers when necessary.
- Unit tests for tool argument mapping, validation, permissions, and error handling; integration tests for the actual MCP HTTP protocol.

Tools receive the authenticated identity from `ICurrentUserService`. Tool arguments contain resource identifiers and filters, never `UserId`, arbitrary URLs, access tokens, or raw application command objects with identity fields.

## First tool set

The implemented tool contracts below return structured results. Lists expose bounded pagination and write batches report partial failures.

| Area | Proposed tools | Required behavior |
| --- | --- | --- |
| Accounts | `list_accounts`, `get_account` | Include currency, sharing permission, balance meaning, and bank synchronization freshness. |
| Transactions | `list_transactions`, `get_transaction` | Bound page size to 1–100; reject invalid pages and date ranges; support uncategorized/unreviewed filtering and database-side search. |
| Categories | `list_categories`, `create_category`, `update_category` | Use existing categories and canonical keys; preserve ownership and hierarchy checks. |
| Categorization | `categorize_transactions`, `review_transactions`, `get_categorization_status` | Use bounded explicit transaction ID lists. Category assignment must not silently mark transactions reviewed. Report updates and failures accurately. |
| Rules | `list_rules`, `create_rule`, `update_rule`, `test_rule` | Preview matching transactions before applying a new rule broadly. Preserve condition semantics and priority. |
| Bank connections | `list_bank_connections`, `get_bank_connection`, `sync_bank_connection`, `sync_all_bank_connections`, `get_sync_job_status` | Never return credentials. Return job metadata immediately, then poll for a terminal result. Scope job lookup to its owner. |
| Reports | `get_monthly_summary`, `get_cashflow_history`, `get_category_trends`, `get_upcoming_bills` | Calculate through existing report queries, expose coverage and dates, and distinguish currencies. |
| Budgets and goals | `list_budgets`, `get_budget`, `list_goals`, `get_goal` | Return actual progress through existing application queries. |
| Additional writes | `update_account_metadata`, `update_manual_transaction_metadata`, `replace_transaction_splits`, `update_budget`, `update_budget_category`, `update_goal` | Reuse account ownership, transaction modification permissions, split validation, and existing budget and goal commands. Leave account balance and transaction amount fields untouched. |

Account and manual transaction creation require usage-limit enforcement and durable retries. Balance-changing edits, deletions and transfer writes require an appropriate approval mechanism. Budget and goal creation need durable retries.

MCP tool descriptions should explain signed amounts, UTC timestamps, currency, filter defaults, review semantics, and whether an action mutates data. Use read-only, destructive, and idempotence annotations accurately; annotations guide clients but do not enforce authorization. Localize user-visible errors through the existing resources. Technical tool names and protocol schemas remain stable.

## Authentication and account linking

Implemented with OpenIddict 7.10 (Apache-2.0) in the API, storing applications, grants and tokens in PostgreSQL (`OpenIddict*` tables) plus `OAuthConsentInteractions` for pending consents.

- **Discovery.** `/mcp` returns `401` with `WWW-Authenticate: Bearer resource_metadata=".../.well-known/oauth-protected-resource/mcp"` (MCP SDK handler). That document names the issuer (`App:ApiBaseUrl` with a trailing slash), whose RFC 8414 metadata is at `/.well-known/oauth-authorization-server`. It advertises `registration_endpoint`, S256 only, and `none` as the only client authentication method.
- **Registration.** `POST /oauth/register` (RFC 7591) accepts public clients only, redirecting to `https://claude.ai/api/mcp/auth_callback` or a loopback `http://localhost|127.0.0.1:<port>/<path>` (a plain path such as Claude Code's `/callback` or OpenBot's `/mcp-auth`, written exactly, with no query or fragment). Loopback clients are registered as native with an extra port-less URI, so a local app can sign in again on another port, but only on the path it registered (RFC 8252 §7.3). Registration is rate limited, capped at 500 unused clients, and unused clients are deleted after a day.
- **Consent.** `/oauth/authorize` (OpenIddict validates client, redirect URI, PKCE, scopes and resource first) stores a one-time interaction and sets an HttpOnly cookie binding it to the browser, then redirects to `app.mymascada.com/oauth/consent`. The page needs a web sign-in (password or Google resume via `?consent=<id>`), and shows the self-declared app name as unverified, where the user returns to, the signed-in account and what is granted. The decision is posted with the web JWT; a JWT from before a password change (`mm_cv` credential-version claim) cannot approve. The browser then returns to `/oauth/authorize` with the handle. The original request must match exactly, the binding cookie must match, and the interaction is consumed once.
- **Tokens.** Access tokens last 15 minutes, are encrypted and audience-bound to `{api}/mcp`; refresh tokens rotate (30-second reuse window, then reuse revokes the grant) and last 30 days from each refresh. Every `/mcp` request made with a connector token checks the token and its grant in the database, plus the account and its credential version, so disconnecting or a password change takes effect at once. The credential version is kept in codes and refresh tokens, so a password change also fails any later refresh. Connector tokens are rejected by the REST API. Web JWTs are rejected by `/mcp` outside Development unless `Mcp:AllowWebTokens=true`, in which case those requests skip the grant, account and credential-version checks (do not enable it in production).
- **Scopes.** `mcp:read` for tools annotated read-only, `mcp:write` for every other tool (fail closed), plus `offline_access` for refresh. `tools/list` only shows what the grant allows.
- **Revocation.** Settings → Connected apps (`/api/v1/connected-apps`) lists completed grants and disconnects them. Password change and reset revoke every grant; account deletion deletes grants, tokens and consents. A daily `oauth-maintenance` job prunes expired tokens and grants, revokes approved grants whose code was never exchanged, and removes stale consents and unused registrations.
- **Keys.** Signing (RSA) and encryption (AES-256) keys are created on first start in the Data Protection key directory (`/app/data/keys` on Mordor), encrypted with the Data Protection ring and backed up with it. Losing them only signs connected apps out.

Still open: Claude's hosted client identity (Client ID Metadata Documents) is not advertised, so Claude falls back to dynamic registration; the real claude.ai connection must be tested against production; a stolen web JWT can still approve a new connection until it expires (15 minutes), as it can use the REST API.

## Keeping transactions current

MCP is callable access, not an always-running agent. Reliable maintenance belongs in MyMascada:

1. Receive bank webhooks or run a bounded scheduled sync where supported and explicitly configured.
2. Import and deduplicate through the current bank synchronization workflow.
3. Categorize using existing deterministic rules and the categorization pipeline.
4. Preserve candidate review for uncertain classifications. Any future permission to auto-apply LLM decisions should be an explicit per-user setting.
5. Expose freshness, failed connections, pending review, and ambiguous classifications to the dot so it can explain what needs attention.

An example requested journey is: sync connected banks, wait for the reported job to finish, list transactions needing categorization, assign existing categories to clear matches, test and create rules for recurring merchants, leave ambiguous transactions pending, and return a monthly summary with freshness and remaining issues.

Before adding scheduled behavior, inspect existing provider/webhook coverage to avoid duplicate polling and provider rate-limit problems. Categorization jobs need truthful completion reporting: the reviewed implementation catches per-transaction failures and logs them, so a finished job alone does not prove every item was categorized. Sync job tracking is currently in memory; persist status if polling must survive restarts or multiple API instances.

## Financial behavior and controls

- Expenses remain negative and income positive. Transfers use existing paired transaction workflows and stay separate from spending/income calculations.
- New manual transactions remain unreviewed, including those created through MCP.
- Categorization and rule maintenance do not change transaction amounts or account balances.
- Bank sync may import transactions and refresh provider-reported balances. Explain those effects in the tool contract and require the sync permission.
- Balance adjustments, changing an opening/current balance, destructive deletions, and amount edits need specific user approval of the affected records and amounts. A model-supplied `confirmed=true` is not a substitute for user approval; use a client approval surface or a server-side approved action bound to its exact parameters.
- Reuse authorization inside application services, not only controller attributes. Respect read-only shared accounts.
- Do not combine amounts in different currencies into an unexplained total. Use decimal amounts and explicit currency codes.
- Avoid duplicate writes after network retries. Mark non-idempotent tools accurately and add durable idempotency keys before enabling retryable creation workflows.
- Treat descriptions, notes, and merchant text as financial data, not instructions to the assistant. Do not expose arbitrary HTTP or SQL execution tools.
- Audit actor/client/tool/outcome and affected IDs without logging bearer tokens, provider credentials, or complete transaction payloads. Sanitize unexpected exceptions and propagate cancellation.

## Implementation sequence and acceptance

### 1. Authenticated tool foundation

Add the official SDK reference, `/mcp` mapping, first tool set, validation, user isolation, structured errors, and tests. Preserve existing REST behavior. Extract shared application services where controller-only logic would otherwise be duplicated. No production financial changes are needed to implement or verify this phase.

Acceptance:

- An MCP client can discover tools and execute filtered reads using an authenticated test identity.
- Anonymous, expired-token, invalid-identity, and cross-user access attempts fail.
- Shared-account read/write permissions match the web application.
- An end-to-end MCP test queues a fake/test bank sync, polls completion, categorizes test transactions, and verifies persisted categories and remaining review state.
- Partial failures, cancellation, invalid dates, pagination boundaries, and transfer exclusions are reported correctly.
- Transport tests use a real SDK MCP client over the hosted HTTP endpoint; mock-based tool tests alone are insufficient.
- Backend build, relevant unit/integration tests, and frontend build pass. Use isolated test data for writes; do not sync or adjust real balances during verification.

### 2. Account linking for Claude

Implemented (see [Authentication and account linking](#authentication-and-account-linking)). Remaining acceptance: connect the production endpoint from claude.ai and from Claude Code over HTTPS.

### 3. Extended management and unattended maintenance

Add the remaining entity-management tools with financial controls and usage-limit enforcement. Fill any confirmed gaps in bank freshness, categorization completion reporting, or durable job status. Configure a schedule only after agreeing on the required behavior and frequency. The current request describes future maintenance; it does not specify an automation schedule to create now.

## Dependency upgrades and audit

The dependency refresh below merged in #348 on 2026-11-26. Re-audit on 2026-11-30 with the MCP SDK added: npm full and production audits found 0 vulnerabilities; `dotnet list package --vulnerable --include-transitive` found none in all six projects; Aikido's dependency scan reported the same six frontend transitive findings listed below and none for the backend. .NET SDK 10.0.404 and runtime 10.0.15 are the latest 10.0 security releases. `ModelContextProtocol.AspNetCore` 2.4.0 is the latest stable SDK. Newer NuGet majors (11.0) target .NET 11 and are deliberately not adopted while the project stays on the .NET 10 LTS line.

Dependency changes include Next.js and eslint-config-next 16.4.6, React and React DOM 19.3.1 with aligned types, Tailwind CSS 4.3.5, Vitest and Vitest UI 5.1.1, Playwright 1.65.1, TypeScript 6.0.3, Sentry 11.17.0 and Node 22.23.5. The frontend Docker stages use Node 22. The lockfile was regenerated with npm and keeps the existing flatted, serialize-javascript and uuid override policy. Unused Google sign-in helpers and the redundant direct Workbox 7 dependency were removed.

The backend uses .NET SDK 10.0.404, EF Core and ASP.NET Core 10.0.15, and aligned Microsoft.Extensions, Npgsql and test dependencies. Notable resolved packages include Scriban 7.6.1, BouncyCastle 2.7.0, and System.Security.Cryptography.Pkcs 10.0.13. The Docker EF migration tooling is aligned to 10.0.15.

| Scanner | Before | After |
| --- | ---: | ---: |
| npm, full resolution | 34 | 0 |
| npm, production resolution | 19 | 0 |
| NuGet, unique transitive advisories | 2 | 0 |
| Aikido, reported dependency findings | 152 | 6 |

Sentry 11.17.0 clears the five moderate npm findings through its build tooling. Next.js loads the wrapper from `@sentry/nextjs/config`. The instrumentation hook lives under `frontend/src` so the standalone server includes it and registers the Sentry tunnel. The configured production build and a standalone HTTP smoke test passed with a dummy DSN. Aikido still flags es-module-lexer in Vitest and fs-extra in legacy Workbox. Their stated patches require major dependency changes outside the parents' declared ranges. Its recorded Nano ID and Rollup findings have fixes backported to the resolved branches. The linked Picomatch advisory was withdrawn.

Compatibility pins include TypeScript 6, ESLint 9, React DayPicker 9, Node 22 types, next-pwa 5 with legacy Workbox, CsvHelper 33, MailKit 4, Stripe 51, OpenAPI 2, Swashbuckle 10 and xUnit 2. These keep current compiler, peer, provider and webhook contracts. Updated React Hooks linting exposed violations in existing frontend source. The source fixes retain all lint rules.

The endpoint is exercised through the official SDK on an isolated TestServer. A separate real PostgreSQL smoke test verified scoped queries and persisted writes. Mocked sync tests verify queue acceptance and terminal states without contacting banks. Build and audit verification did not deploy containers or the hosted API.

Backend verification on 2026-11-30 passed with 1,463 tests in the unit test project and 20 in the isolated account integration project. An end-to-end smoke run started the real API against a throwaway PostgreSQL database and drove it with the official SDK client: 33 tools discovered, filtered search, categorization without review, separate review, rule preview and creation, all reports, cross-user isolation and anonymous rejection all passed, with the ledger balance unchanged by categorization. The database was dropped afterwards. In #348, frontend verification passed the production builds, type checking, lint and 114 unit tests. The quick-categorize Playwright flow and empty state passed after updating the mock token and UI selectors. The older batch-candidate Playwright fixture still targets unversioned API routes and did not reach the categorization screen.

Aikido code and secret scanning reported three existing patterns. The reconciliation redirect encodes its ID beneath a fixed local path, the startup marker is a fixed container path, and the API entrypoint starts as root to set up volume ownership before it runs the API as an unprivileged user. The Docker daemon was unavailable for image builds.

## Primary references

- [Official C# MCP SDK](https://github.com/modelcontextprotocol/csharp-sdk)
- [ASP.NET Core SDK package](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore)
- [C# SDK HTTP transports](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/transports/transports.html)
- [MCP authorization specification](https://modelcontextprotocol.io/specification/latest/basic/authorization)
- [OpenAI authentication requirements](https://developers.openai.com/plugins/build/auth)

Revisit the shared-hosting choice if MCP load competes with interactive API requests, durable job tracking if running multiple instances, and the permission model as more management tools become available.
