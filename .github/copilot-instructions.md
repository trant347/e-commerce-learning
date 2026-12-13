# Copilot instructions for TaskMaster Hub

## Build and run

This is a polyglot microservice repository. Run commands from the named service directory unless stated otherwise.

- Full local stack: copy `.env.example` to `.env`, provide non-placeholder credentials and a JWT secret of at least 32 characters, build the image-only services with their `build.bat` files (and build `frontend` with `docker build -t frontend .` from `frontend/`), then run `start-dockers.bat` or `docker compose up -d --build` from the repository root. The application is exposed at `http://localhost:3000`.
- Java 25 services (`authorization-service`, `product-service`): `mvn package`; use `mvn package -DskipTests` when only building the artifact/image.
- .NET 8 services (`calendar-service`, `notification-service`, `ai-assistant-service`) and shared contracts: `dotnet build <path-to-csproj>`.
- .NET 10 payment service: `dotnet build payment-service\payment-service.csproj`.
- Frontend BFF and React bundle: install dependencies in both `frontend/` and `frontend/ui/`, then run `npm run build` from `frontend/` (it delegates to webpack in `ui/` and writes the bundle to `frontend/public/`).
- E2E browser setup: from `e2e/`, run `npm install` and `npm run install:browsers`.

There is no repository-configured lint command. Do not invent one.

## Tests

CI is defined in `.github/workflows/test.yml`.

- Database ownership check from the root: `bash scripts/check-db-ownership.sh`.
- Java suite: `mvn -B --no-transfer-progress test`.
- Single Java class/method: `mvn -Dtest=ApplicationControllerTest test` or `mvn -Dtest=ApplicationControllerTest#methodName test`.
- .NET suite: run `dotnet test --nologo --verbosity normal` in the corresponding `*.Tests` directory. Payment tests require .NET 10; the other test projects target .NET 8.
- Single xUnit test: `dotnet test --filter "FullyQualifiedName~SagaStateServiceTests.EnqueueAsync_InsertsStartedSagaAndPendingRequestAsOneDocument"`.
- React/Jest suite from `frontend/ui/`: `npm test -- --ci --colors=false`.
- Single Jest file/test: `npm test -- PayBooking.test.tsx -t "funds an accepted booking"`.
- Playwright E2E from `e2e/` requires the real Docker Compose stack: `npm test`. Run one spec with `npx playwright test tests\booking-multihour.spec.ts`; select a test with `--grep "test name"`.

Playwright intentionally uses one worker because scenarios share cross-actor state and databases. Reuse the storage-state setup in `e2e/global-setup.ts`; create unique users for scenarios affected by the one-pending-application rule. Prefer polling/assertions over fixed sleeps, and stub AI network calls in Playwright UI specs because model output is nondeterministic. Live assistant behavior is verified separately by `scripts\verify-ai-assistant.ps1` (see Definition of Done).

## Definition of Done

- Subtasks and intermediate steps: the relevant unit/integration tests are enough.
- A completed task that changes `ai-assistant-service`, the MCP tools it consumes (product-service `mcp/`, calendar-service MCP endpoints), their contracts, or the assistant's Compose configuration is done only when live verification passes in the disposable stack: `powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1` (exit 0). Never run verification against a user's app stack or DB. The harness provisions and removes its own project, ports, credentials, and volumes. It defaults to local Ollama; `-Model OpenRouter` requires explicit approval and defaults to a $0.50 per-run spend cap. Follow `.github/skills/verify-ai-assistant/SKILL.md` for the fix loop and include the run's `summary.md` in your final report.
- Exit 1 is a verification failure to fix. Exit 2 means verification was blocked (Docker, `.env`, key, lock, or spend cap); report the exact reason instead of claiming success.
- `evaluation/assistant/` scenario and allowlist files are read-only while fixing; changing expectations needs explicit human approval.

## Architecture

- `frontend/` is an Express backend-for-frontend plus a React/TypeScript UI. Browser code calls stable BFF prefixes such as `/products`, `/user`, `/calendar-service`, `/payment-service`, `/api/notification`, and `/api/ai-assistant`; Express resolves services through Consul and rewrites the prefix before proxying. Keep browser-facing routing changes aligned across the React API module, Express route, and downstream controller.
- `authorization-service` (Spring Boot) owns users and issues shared-secret HS256 JWTs. Downstream services validate tokens locally. User registration events are published through Kafka so other services can initialize user-owned state.
- `product-service` (Spring Boot) owns TaskMaster profiles, applications, search/cache behavior, images, and the product-domain MCP server. It publishes application notifications and exposes MCP tools from `mcp/TaskMasterMcpTools.java`.
- `calendar-service` (.NET 8/MongoDB) owns bookings and orchestrates the booking-payment state machine. New payments are asynchronous escrow operations: it atomically persists saga state plus an embedded payment-request outbox, publishes to Kafka, consumes payment results, updates booking/escrow projections, and reconciles stuck sagas.
- `payment-service` (.NET 10/PostgreSQL/EF Core) owns wallets, escrow records, payment transactions, payment-method tokens, and the immutable double-entry ledger. It consumes payment requests and persists the financial transition plus a payment-result outbox in one database transaction. EF migrations are applied during startup.
- `payment-contracts/` is the shared versioned contract assembly used by calendar and payment services. Kafka payloads use `PaymentContractJson.SerializerOptions` (`JsonSerializerDefaults.Web`, nulls omitted).
- `notification-service` (.NET 8/MongoDB) consumes `notification-events`, persists notifications, and streams live updates to browsers with SSE.
- `ai-assistant-service` (.NET 8) calls Ollama and discovers domain tools dynamically from configured MCP servers. Domain tool schemas and execution belong in the domain service; do not reintroduce product API/tool duplication in the assistant.
- Docker Compose provides Consul, Kafka/Zookeeper, Redis, Ollama, PostgreSQL for payments, and MongoDB logical databases. Cross-service communication is through HTTP/MCP/Kafka, never direct access to another service's data.

## Repository-specific conventions

- Preserve service data ownership. Mongo-backed services use dedicated credentials and logical databases; payment data belongs in payment-service PostgreSQL. If topology/configuration changes, keep `docker-compose.yml`, `mongo-init/`, `.env.example`, and `scripts/check-db-ownership.sh` consistent.
- Payment commands and results are idempotent by `SagaId`; Kafka message keys must match the saga key. Use the versioned types in `Payment.Contracts.V1` and the shared serializer rather than creating look-alike DTOs or custom JSON options.
- Never split a financial state transition from its durable outbox write. Calendar's saga and command payload are one Mongo document; payment transaction, ledger/escrow mutation, and result outbox commit together in PostgreSQL. Retries must return/reconcile the existing result, not repeat money movement.
- Kafka consumers disable auto-commit. Commit only after successful processing or deliberate dead-letter handling; retryable failures rewind/leave the offset uncommitted. Preserve `traceparent` propagation and the existing `Kafka.Producer`/`Kafka.Consumer` activity sources.
- The double-entry journal is authoritative; wallet balances are projections. Add corrections as new/reversing entries, not updates to posted journal history. All approved transfers must remain balanced and carry stable idempotency/audit links.
- Register `MongoDbGuidSupport` at the top of calendar-service startup before any Mongo serialization. MongoDB.Driver 3.x requires the explicit standard GUID representation used by saga documents.
- Product MCP tools are registered explicitly through `McpToolsConfig`; `TaskMasterMcpTools` is intentionally not a component. When adding a domain tool, define it in the owning service and let `McpToolDiscoveryService` register it dynamically.
- Frontend authentication state uses the existing local-storage keys and bearer-token helpers. E2E storage state depends on those exact keys, so coordinate changes with `e2e/helpers.ts`/`global-setup.ts`.
- Specification files contain valuable invariants, but some sections are marked proposed, superseded, or historical. Check each document's status and current implementation before treating it as executable behavior; `docs/PAYMENT_SAGA_SPEC (Completed).md` documents both historical synchronous flow and the implemented asynchronous flow.

## Code Quality
- Review across five axes: correctness, readability, architecture, security, performance
- Every PR must pass: lint, type check, tests, build
- No secrets in code or version control

## Agent Working Principles

### 1. Think Before Coding
Don't assume. Don't hide confusion. Surface tradeoffs.
- State assumptions explicitly. When uncertainty would change the result, ask instead of guessing.
- If a request has several plausible interpretations, present them rather than silently picking one.
- Point out a materially simpler approach when one exists.
- Name what is unclear before continuing.

### 2. Simplicity First
Minimum code that solves the problem. Nothing speculative.
- Don't add features, configurability, or options that weren't requested.
- Don't create single-use abstractions without a concrete need, or error paths for impossible scenarios.
- Keep appropriate validation and error handling for failures that can actually happen.
- If a senior engineer would call the result overcomplicated, simplify it.

### 3. Surgical Changes
Touch only what you must. Clean up only your own mess.
- Match the existing style. Don't reformat, refactor, or rewrite unrelated code or comments.
- Mention unrelated dead code instead of deleting it.
- Remove imports, variables, and functions that your own change left unused.
- Every changed line should trace directly to the request.

### 4. Goal-Driven Execution
Define success criteria. Loop until verified.
- Validation: write tests for invalid input first, then make them pass.
- Bug fix: reproduce the bug in a test before fixing it.
- Refactor: establish a passing test baseline first, then verify the same results afterward.
- Multi-step work: state a brief plan that pairs each step with a concrete check, for example `[Step] → verify: [check]`.

## Implementation
- Build in small, verifiable increments
- Each increment: define the check or failing test → implement → verify → commit
- Never mix formatting changes with behavior changes

## Security
- Follow the principle of least privilege for all services and database access.
- Validate and sanitize all user inputs to prevent injection attacks.
- Use HTTPS for all external and internal communications.
- Rotate secrets and credentials regularly and store them securely.
- Monitor and log security-relevant events for auditing and incident response.
- Never commit secrets, credentials, or sensitive information to version control.