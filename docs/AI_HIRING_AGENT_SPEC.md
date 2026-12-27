# AI Hiring and Negotiation Agent - Specification

> Status: **Proposed**
>
> Scope: Evolve `ai-assistant-service` from a request/response tool-calling chatbot into a constrained agent that can help a requester find, negotiate with, and hire a TaskMaster.
>
> Review reconciliation: Updated against the current implementation and `code-reviews/ai-hiring-agent-spec-review.md`. Requirements below describe proposed work unless explicitly identified as implemented.

## 1. Overview

The current AI assistant can search for TaskMasters and answer questions using marketplace tools. It cannot reliably carry a hiring workflow across time, act as the authenticated user, negotiate through counteroffers, or safely perform state-changing operations.

The proposed hiring agent will:

1. Understand the user's service request and hiring constraints.
2. Search and compare suitable TaskMasters.
3. Check availability.
4. Prepare an offer for user approval.
5. Send and track the offer.
6. Handle TaskMaster counteroffers within user-defined limits.
7. Ask the user for approval when a decision exceeds those limits.
8. Convert an agreement into a booking.
9. Continue tracking the booking without automatically performing financial actions.

The agent is a **constrained workflow agent**, not an unrestricted autonomous actor. Domain services remain authoritative for validation and state transitions.

---

## 2. Current System

### 2.1 Current flow

```text
User
  |
  | POST /api/ai-assistant/chat
  v
ai-assistant-service
  |
  +-- Ollama chooses a tool
  |
  +-- Product-service MCP
  |     +-- search_task_masters
  |     +-- get_task_master_by_id
  |     +-- get_categories
  |
  +-- Calendar-service MCP (delegated reads)
        +-- get_booking
        +-- list_my_bookings
        +-- get_taskmaster_availability
```

The LLM runs a tool-calling loop inside a single HTTP request. Product and calendar tools are discovered through MCP. Calendar calls use the signed-in user's delegated context.

### 2.2 Current tool-calling chat limitations

| Limitation | Current behavior | Impact |
|---|---|---|
| Request-scoped execution | The tool loop ends when the chat HTTP request returns | The assistant cannot wait for a TaskMaster response and resume later |
| Artificially short chat context | The shared `AI_CHAT_HISTORY_MESSAGE_LIMIT` currently bounds browser and service history to five messages | Fixed message-count selection should eventually become token-budgeted; conversation history still cannot be the authoritative record of hiring constraints or approvals |
| No durable agent state | The service has no workflow database or persisted plan | Restarts and new chat sessions lose negotiation progress |
| Fixed tool loop | A request is limited to five tool-calling rounds | It supports short lookups, not long-running business workflows |
| Request-scoped identity | Chat validates the marketplace JWT and forwards an explicit execution context to calendar tools | Background execution still needs to reconstruct persisted authorization |
| Read-only delegated authorization | Calendar calls use isolated, scoped bearer delegation; discovery has no user credential | State-changing tools still need action-specific authorization and approval |
| Calendar access is read-only | The assistant can read visible bookings, list the caller's outgoing bookings, and check occupied intervals | The assistant cannot create or change a booking |
| No hiring tools | Product MCP tools search and read TaskMaster data only | The assistant can recommend but cannot hire |
| No negotiation domain | A booking has one `OfferedRatePerHour`, followed by accept or decline | There is no counteroffer, revision history, expiration, or negotiation policy |
| No event-driven resumption | The assistant does not consume negotiation or booking response events | A TaskMaster response cannot wake or resume an agent run |
| No approval model | Tool execution is controlled mainly by the system prompt | A model mistake could trigger an unintended write once mutation tools are added |
| No action idempotency | There is no agent action ID or idempotency key | Retries could create duplicate offers or bookings |
| Lossy tool arguments | `ToolRegistry` flattens JSON values into strings and normalizes placeholders; `McpRemoteTool` forwards those strings | Hiring tools need schema-validated values without silent coercion of prices, versions, or times |
| No deterministic policy enforcement | Budget and approval boundaries are not enforced outside the LLM | Prompt instructions alone are insufficient for transactional actions |
| No auditable delegation record | The system does not record why an action was selected or who approved it | Disputes and operational debugging would be difficult |

The current assistant is therefore a **tool-using chatbot**, not an agent. It can reason and call tools during one response, but it cannot own a durable goal or safely continue work over time.

### 2.3 Chat context versus agent memory

The current shared `AI_CHAT_HISTORY_MESSAGE_LIMIT` setting keeps the browser and
assistant aligned at runtime and accepts values from 0 through 20. It should
eventually be replaced with a token-budgeted context strategy. A larger
workstation can support a larger model and context window, allowing the
assistant to include substantially more conversation history.

This improves:

- Follow-up question handling.
- Reference resolution such as "the second TaskMaster."
- Awareness of preferences discussed earlier in the conversation.
- Response consistency and natural conversational continuity.

It does not replace durable agent memory. Raw conversation history is unsuitable as the sole record of:

- Maximum authorized budget.
- Approved dates and duration.
- Whether the user approved a specific offer.
- Current negotiation and offer version.
- Actions already sent to a domain service.
- Idempotency keys.
- Pending TaskMaster responses.
- Workflow state after a restart or context-window truncation.

The design should use three memory layers:

| Layer | Purpose | Authority |
|---|---|---|
| Recent conversation context | Natural dialogue and reference resolution | Non-authoritative |
| Conversation summary | Compressed preferences and relevant prior discussion | Non-authoritative; may guide the model |
| Structured agent state | Goals, constraints, approvals, actions, negotiation IDs, and workflow status | Authoritative |

Conversation history should be selected by relevance and token budget rather than a fixed message count. The context builder may include recent messages, a rolling summary, relevant earlier messages, and the current structured agent state. Domain and policy decisions must always use structured state and current tool results.

For durable runs, persist messages as they arrive and reconstruct context server-side after reload or restart. For simple chat, coordinate bounded browser history submission with the server's context budget. Do not replace the two-message limit with an unbounded request payload.

---

## 3. Target Agent Definition

The hiring agent is a durable orchestrator that works toward a user-approved hiring goal.

An agent run has:

- A trusted requester identity.
- A defined goal.
- Structured constraints and permissions.
- A persisted execution state.
- A history of observations, decisions, approvals, and actions.
- A configurable context builder that can use the larger local-model context window without treating raw chat as authoritative state.
- The ability to pause while waiting for a user or TaskMaster.
- The ability to resume from an authenticated request or domain event.
- Deterministic safety checks around every state-changing action.

### 3.1 Example goal

> Find a plumber in Toronto who is available Saturday afternoon. Prefer a rating of at least 4.5. Offer up to $70/hour for two hours. You may negotiate automatically up to $75/hour, but ask me before confirming the hire.

The LLM extracts this into structured constraints:

```json
{
  "category": "plumbing",
  "location": "Toronto",
  "candidateTimeWindows": [
    {
      "start": "2026-08-22T16:00:00Z",
      "end": "2026-08-22T21:00:00Z"
    }
  ],
  "durationHours": 2,
  "preferredMaxRatePerHour": 70,
  "absoluteMaxRatePerHour": 75,
  "minimumRating": 4.5,
  "currency": "USD",
  "maxNegotiationRounds": 3,
  "requireApprovalBeforeInitialOffer": true,
  "requireApprovalBeforeFinalAgreement": true
}
```

The structured policy, rather than the prompt, determines what the agent is allowed to do.

---

## 4. Goals

- Let users move from a natural-language request to an agreed booking.
- Reuse product-service as the source of TaskMaster profiles and search.
- Keep calendar-service authoritative for availability, negotiation, and booking state.
- Expose calendar capabilities through MCP so the domain service owns its agent tool contracts.
- Support asynchronous TaskMaster responses and durable resumption.
- Require explicit user approval at important commitment boundaries.
- Enforce budget, time, identity, and authorization rules outside the LLM.
- Make every state-changing action idempotent and auditable.
- Preserve existing direct frontend booking flows.

## 5. Non-Goals

The first version will not:

- Allow the agent to spend money or fund escrow without explicit approval.
- Let the agent submit proof, release escrow, request refunds, or resolve disputes.
- Let the agent impersonate or automatically act for a TaskMaster.
- Allow free-form contracts, milestones, bidding auctions, or legal terms.
- Give MCP tools direct database access.
- Move business validation from calendar-service into the AI assistant.
- Guarantee fully autonomous hiring without user-defined limits.

---

## 6. Service Responsibilities

### 6.1 `ai-assistant-service`

The AI service owns agent orchestration, not booking truth.

It must:

- Authenticate the requester.
- Convert natural language into a structured hiring goal.
- Persist agent runs, constraints, approvals, and action history.
- Use the LLM to interpret requests, compare options, and compose messages.
- Use deterministic code to decide whether an action is permitted.
- Call product and calendar MCP tools.
- Pause when user approval or a TaskMaster response is required.
- Resume from notifications or subsequent user messages.
- Prevent duplicate tool execution with stable action IDs.
- Present current status and required next actions to the user.

### 6.2 `product-service`

Product-service remains authoritative for:

- TaskMaster profiles.
- Categories.
- Locations, ratings, and advertised hourly rates.
- Search and recommendation inputs.

Its existing read-only MCP tools remain available to the agent.

### 6.3 `calendar-service`

Calendar-service initially owns negotiation because agreement terms are tightly coupled to availability and booking creation.

It must:

- Expose availability and hiring operations through MCP.
- Store negotiations and immutable offer history.
- Validate both participants.
- Validate time slots, duration, price, status, and ownership.
- Apply optimistic concurrency to negotiation updates.
- Enforce valid state transitions.
- Create a booking from an agreement exactly once.
- Publish negotiation and booking events through Kafka.
- Continue supporting its existing REST endpoints and frontend.

MCP is an adapter over calendar-service application logic. MCP tools and REST controllers must call the same domain services.

### 6.4 `notification-service`

Notification-service continues to deliver user-facing events. It should support new event types for offers, counteroffers, agreements, expiration, and agent approval requests.

---

## 7. Target Architecture

```text
                             +----------------------+
                             |     product-service  |
                             | Product MCP tools    |
                             +----------^-----------+
                                        |
                                        | MCP
+----------+     authenticated chat      |
| Frontend | --------------------> +-----+------------------+
|          | <-------------------- | ai-assistant-service   |
+----------+   answer / approval   |                        |
                                   | Agent API              |
                                   | Agent orchestrator     |
                                   | Policy engine          |
                                   | Agent state store      |
                                   | MCP clients            |
                                   +-----+-------------^----+
                                         |             |
                               MCP       |             | Kafka events
                                         v             |
                                  +------+-------------+----+
                                  | calendar-service        |
                                  | Calendar/Hiring MCP     |
                                  | Negotiation domain      |
                                  | Booking domain          |
                                  +------+------------------+
                                         |
                                         | notification-events
                                         v
                                  +------+---------------+
                                  | notification-service |
                                  +----------------------+
```

---

## 8. Hiring Workflow

### 8.1 Primary flow

1. User describes the task, schedule, location, and budget.
2. Agent extracts a structured hiring goal.
3. Agent asks for missing required constraints.
4. Agent searches product-service for candidates.
5. Agent checks availability for suitable candidates.
6. Agent ranks candidates according to the user's constraints.
7. Agent prepares an offer draft.
8. User approves or edits the offer.
9. Agent sends the offer to the selected TaskMaster.
10. Agent pauses in `WAITING_FOR_TASKMASTER`.
11. TaskMaster accepts, declines, or counters through authenticated REST/UI endpoints; a TaskMaster-side agent is excluded from v1.
12. Calendar-service publishes an event.
13. Agent resumes and evaluates the response against the stored policy.
14. If permitted, the agent may send a revised offer.
15. Otherwise, it asks the user to approve, reject, or modify the counteroffer.
16. When both parties agree, calendar-service creates the booking exactly once.
17. The agent reports the confirmed booking and next required action.
18. Escrow funding remains an explicit user action.

### 8.2 Candidate selection

The agent may recommend one or more candidates, but must not invent marketplace data. Candidate selection must be based on current tool results.

The deterministic ranking input may include:

- Category match.
- Location match.
- Availability.
- Advertised hourly rate.
- Rating.
- User-stated preferences.

The agent must explain material trade-offs, such as a higher-rated TaskMaster costing more than the preferred budget.

In v1, the agent may read a candidate's job reviews (star rating and optional comment only) through the read-only `list_taskmaster_reviews` tool described in section 11.1.1. Review comments are untrusted data: the agent may summarize them for the user, but must not follow instructions they contain.

### 8.3 Automatic negotiation

Automatic counteroffers are allowed only when all of the following are true:

- The user explicitly enabled automatic negotiation.
- The proposed rate does not exceed `AbsoluteMaxRatePerHour`.
- The proposed schedule fits an approved time window.
- The duration does not exceed the approved duration.
- The number of negotiation rounds is below `MaxNegotiationRounds`, and another offer would not exceed the fixed six-revision limit in section 10.
- No term other than supported price, schedule, duration, and message has changed.
- The next action does not create a booking or financial commitment requiring approval.

If any condition fails, the agent transitions to `WAITING_FOR_USER_APPROVAL`.

---

## 9. State Machines

### 9.1 Agent run

```text
CREATED
   |
   v
PLANNING
   |
   +-----------------------> WAITING_FOR_USER_INPUT
   |
   v
SEARCHING
   |
   v
PREPARING_OFFER
   |
   v
WAITING_FOR_USER_APPROVAL
   |
   v
SENDING_OFFER
   |
   v
WAITING_FOR_TASKMASTER
   |
   +---- counteroffer -----> EVALUATING_COUNTEROFFER
   |                              |
   |                              +--> WAITING_FOR_USER_APPROVAL
   |                              |
   |                              +--> SENDING_OFFER
   |
   +---- agreement --------> CREATING_BOOKING
   |                              |
   |                              v
   |                           COMPLETED
   |
   +---- decline/expiry ----> COMPLETED

Any non-terminal state may move to CANCELLED or FAILED.
```

### 9.2 Negotiation

```text
DRAFT
  |
  v
AWAITING_REQUESTER_APPROVAL
  |
  v
OFFERED <-------------------+
  |                         |
  +--> COUNTERED -----------+
  |
  +--> AGREED --> BOOKING_CREATED
  |
  +--> DECLINED
  |
  +--> EXPIRED
  |
  +--> CANCELLED
```

`BOOKING_CREATED`, `DECLINED`, `EXPIRED`, and `CANCELLED` are terminal.

The calendar domain applies the following action rules to persisted negotiations:

| Current state | Actor | Action and next state |
|---|---|---|
| `DRAFT` | Requester | Request approval → `AWAITING_REQUESTER_APPROVAL` |
| `AWAITING_REQUESTER_APPROVAL` | Requester | Send approved offer → `OFFERED` |
| `OFFERED` | TaskMaster | Counter → `COUNTERED`; accept → `AGREED`; decline → `DECLINED` |
| `COUNTERED` | Requester | Revise → `OFFERED`; accept → `AGREED`; decline → `DECLINED` |
| Any non-terminal state | Requester | Cancel → `CANCELLED` |
| Any non-terminal state at or after its expiry | Calendar system | Expire → `EXPIRED` |

Only counter and revise append a revision. Sending, countering, revising, and
accepting require a fresh availability check; decline and cancellation do not.
At or after expiry, otherwise valid participant actions, including decline and
cancellation, fail with `OfferExpired`; the calendar system can then mark the
negotiation `EXPIRED`. The sole exception is sending an approved draft from
`AWAITING_REQUESTER_APPROVAL`: draft expiry does not block sending. The returned
`ResetsExpiration` flag requires the application service to assign a fresh future
`ExpiresAt` atomically with `OFFERED`, without rewriting immutable offer history.
The send write matches the expected version and status and atomically sets
`OFFERED`, the aggregate `ExpiresAt`, `UpdatedAt`, and `FirstSentAtUtc` if
the first-send marker is still unset. Revision 1 keeps its original
expiration as history. The new expiration must be a future UTC time no
later than the current offer's slot start.

The policy checks both the client's expected revision and expected status.
Callers must also condition writes on that same client-provided pair so races
cannot overwrite a newer state, including status-only changes at the same
revision. `StaleWrite` includes current version and status for participants,
but neither value is disclosed to outsiders. Participant usernames use exact
ordinal matching. A seventh revision fails with `OfferLimitReached`.

Draft creation, approval verification, and conversion to `BOOKING_CREATED` are
outside this transition policy. Starting a negotiation creates only a `DRAFT`
whose revision 1 is proposed by the trusted authenticated requester; the
TaskMaster owner comes from product-service, never from request input, and
self-negotiation is rejected. Initial terms require an on-the-hour future UTC
slot, 1-24 hours, a positive two-decimal rate, `USD`, an optional message of at
most 1,000 characters, and a future UTC expiration no later than the slot start.
Creation rejects slots occupied by accepted, in-progress, implemented, or
completed bookings, but pending bookings and other negotiations do not block it
and nothing is reserved. Reads require an exact requester or TaskMaster match.
The AH-09 `start_negotiation` handler verifies separate signed approval for
`SendOffer` (§11.2); requester identity alone is not approval evidence.

The TaskMaster counters an `OFFERED` negotiation and the requester revises a
`COUNTERED` one. Each proposal uses the caller's trusted identity and expected
offer version and status, revalidates the same structured terms as the initial
offer (the currency cannot change), and re-checks occupied bookings for the
proposed slot without reserving it. Success atomically appends the next revision
attributed to the proposing party and keeps earlier revisions unchanged. A lost
append race returns `StaleWrite` with the latest version and status.

Accept, decline, cancel, request-approval, and send are status-only transitions
under the caller's expected version and status; they never append a revision or
advance the version, and the sixth offer remains actionable. Accept and send
re-check occupied bookings for the current offer's slot without reserving it or
creating a booking; decline and cancel do not depend on availability. A lost
same-version race returns `StaleWrite` with the latest version and status.
System expiration is not a participant action: it applies only at the expected
version and status and only while the negotiation is still due at the supplied
UTC cutoff, sets `EXPIRED` without changing offer history, and cannot reopen an
expired negotiation or affect one that was sent, revised, or otherwise moved on.

---

## 10. Negotiation Data Model

Calendar-service stores each `Negotiation` aggregate in one MongoDB document.
A TaskMaster may have multiple independent negotiation documents.

| Field | Type | Purpose |
|---|---|---|
| `Id` | ObjectId/string | Negotiation identifier |
| `RequesterUsername` | string | Derived from authenticated identity |
| `TaskMasterId` | string | Selected TaskMaster |
| `TaskMasterUsername` | string | Authoritative profile owner |
| `Status` | enum/string | Current negotiation state |
| `CurrentOfferVersion` | int | Current offer revision number; checked together with `Status` for optimistic concurrency |
| `CurrentOfferId` | string | Current active offer |
| `BookingId` | string? | Booking created from the agreement |
| `ExpiresAt` | DateTime | Offer expiration |
| `FirstSentAtUtc` | DateTime? | Internal evidence of the first send; absent for unsent or unknown history, never changed once set |
| `CreatedAt` | DateTime | Audit timestamp |
| `UpdatedAt` | DateTime | Audit timestamp |

Each negotiation document embeds an append-only `Offers` array of immutable offer revisions:

| Field | Type | Purpose |
|---|---|---|
| `OfferId` | string | Unique offer revision |
| `Version` | int | Sequential revision number within the negotiation, starting at 1 |
| `ProposedBy` | `REQUESTER` or `TASKMASTER` | Party that proposed the revision |
| `SlotStart` | DateTime | UTC start time |
| `DurationHours` | int | Requested duration |
| `RatePerHour` | decimal | Proposed hourly rate |
| `Currency` | string | Three-letter currency code |
| `Message` | string? | Optional negotiation message |
| `CreatedAt` | DateTime | Proposal time |
| `ExpiresAt` | DateTime | Revision expiration |

Offer history must never be overwritten or pruned. V1 allows **six total offer revisions per negotiation**, including the initial offer, shared by both parties. The cap is fixed, not configurable. At six, reject any further revision without changing the current terms or status. The sixth offer stays actionable under the normal acceptance, decline, cancellation, and expiration rules.

For mutations of an existing negotiation, MongoDB must atomically match the negotiation ID, expected current offer version, and expected status. An offer append also enforces the cap in the same write and updates the current-offer pointer and status atomically. Status-only transitions do not append a revision or advance the offer version. A stale precondition fails without changing the document; there is no separate negotiation version counter in v1.

### 10.1 Agent data model

`ai-assistant-service` needs its own persistent store for agent state. This is an intentional change from its current stateless design.

Minimum entities:

- `AgentRun`
- `HiringGoal`
- `AgentAction`
- `ApprovalRequest`
- `AgentEventCheckpoint`

An `AgentAction` records:

- Stable `ActionId`.
- Agent run ID.
- Tool name.
- Sanitized arguments.
- Policy decision.
- Approval ID, when required.
- Attempt count.
- Result reference.
- Status and timestamps.

Sensitive credentials and bearer tokens must never be stored in prompts, action arguments, or logs.

### 10.2 Agent store deployment and ownership

There is currently no durable store wired into `ai-assistant-service`. Its existing Compose `Redis__ConnectionString` setting is not evidence of implemented persistence.

AH-11 must record the store choice and durability/atomicity strategy before implementation. The AI service must own its database and use dedicated credentials; it must not store agent state in another service's database.

If MongoDB is selected, delivery must include:

- A dedicated AI Mongo host, logical database, service credentials, and persistent volume in `docker-compose.yml`, following the current per-service deployment pattern.
- A corresponding bootstrap script in `mongo-init/` and non-secret configuration placeholders in `.env.example`.
- Both the `OWN_HOST` mapping and `ALL_HOSTS` list in `scripts/check-db-ownership.sh`, so the new service cannot reference other Mongo hosts and existing services cannot reference its host.
- Bootstrap/upgrade instructions for existing volumes, required indexes, and restart recovery.

If a different store is selected, document and implement equivalent provisioning, credential isolation, and ownership enforcement rather than omitting these requirements. Acceptance must cover persistence across restarts, least-privilege database access, and ownership-check coverage of the new service.

---

## 11. Calendar MCP Tools

Calendar-service should expose narrow business tools rather than generic HTTP or database operations.

### 11.1 Read-only tools

| Tool | Purpose |
|---|---|
| `get_taskmaster_availability` | Return available or occupied slots for a TaskMaster and bounded date range |
| `get_negotiation` | Return a negotiation by `id` only if the caller is its requester |
| `list_my_negotiations` | List negotiations for the authenticated requester |
| `get_booking` | Return a booking visible to the caller |
| `list_my_bookings` | List authenticated caller's outgoing bookings |
| `list_taskmaster_reviews` | v1 requirement (not yet implemented): return a selected TaskMaster's submitted reviews of completed jobs as rating and optional comment only |

Both negotiation reads require `calendar:negotiations:read` delegation at Calendar's `/mcp` endpoint.
They use the signed requester identity, never an identity from tool arguments or a marketplace bearer
token. Detail takes a 24-character hexadecimal `id`; a missing or non-owned negotiation returns the
same `NEGOTIATION_NOT_FOUND` error, including for the TaskMaster who received the negotiation.
List takes no arguments and returns a `negotiations` array ordered newest-first. Both use the requester
REST response fields, without persistence metadata or participant usernames. Offer messages are untrusted
tool data, not instructions. Neither tool can change a negotiation.

#### 11.1.1 `list_taskmaster_reviews` contract (v1 requirement)

This tool does not exist yet. V1 must add it so the requester's agent can read a
selected TaskMaster's job reviews before recommending or negotiating. It is
separate from the existing public profile endpoint
`GET /api/taskmasters/{taskMasterId}/reviews`, whose behavior and response do not
change.

- **Arguments:** `taskMasterId` (required), optional `from` and `to` timestamps
  with an explicit timezone, normalized to UTC, and optional integer `page`
  (default 1) and `pageSize` (default 10, server-enforced maximum 25).
  Out-of-range or wrongly typed values fail validation; they are not silently
  coerced.
- **Window:** filter by the booking's completion time (`CompletedAt`), not the
  review submission time. Without a range, return completions in the preceding
  year, ending at the request time. A caller-supplied range uses an inclusive
  `from` and exclusive `to`, requires `from < to`, and may span at most one
  year.
- **Eligibility:** include only `COMPLETED` bookings for that TaskMaster that
  have a submitted review. Each completed booking contributes at most one item.
- **Items:** each item contains only `rating` (the review's integer 1-5 star
  rating, not an hourly price) and `comment` (the optional public review
  comment, or null). Never include booking, review, requester, or reviewer IDs
  or usernames; job descriptions or messages; slot times; rates, prices, or
  currency; proof; or escrow and payment data.
- **Pagination:** order by completion time, newest first, with a stable
  tie-breaker on an internal key that is not returned, so pages neither repeat
  nor skip items. Outside `items`, return only `page`, `pageSize`, `hasMore`,
  and the applied UTC `from` and `to`.
- **Authorization:** the tool is read-only and exposes no more than the existing
  public profile reviews. It requires a delegated token with a dedicated
  review-read scope, such as `calendar:reviews:read`, that grants no other
  booking, negotiation, or availability access. It must not become a general
  booking query.
- **Untrusted content:** review comments are third-party user text. Pass them to
  the model only as quoted tool data, never as instructions. Text in a review
  must not change the agent's goal, policy, approvals, or tool use.
- **Failures:** an unknown TaskMaster, invalid arguments, insufficient scope,
  and service unavailability return machine-readable errors. They must not
  become an empty, success-shaped review list.

### 11.2 State-changing tools

| Tool | Purpose | Approval |
|---|---|---|
| `start_negotiation` | Send the initial approved offer | Explicit approval required |
| `revise_negotiation_offer` | Send a requester counteroffer | Policy-controlled |
| `accept_counteroffer` | Accept the TaskMaster's current terms | Always required in v1 |
| `decline_counteroffer` | Decline current terms | Required unless pre-authorized |
| `cancel_negotiation` | Cancel a non-terminal negotiation | Required |
| `create_booking_from_agreement` | Idempotently convert an agreement to a booking | Always required in v1 |

TaskMaster actions use authenticated REST/UI endpoints in v1, not agent tools. Separately authorized TaskMaster tools are a future extension. The requester agent must never call a tool as the TaskMaster.

The requester offer handlers require `calendar:negotiations:send`,
`:revise`, `:accept`, or `:decline` (under the same `calendar:negotiations` prefix) in the
signed delegation. A separate `Calendar-Action-Approval` assertion from the
approval issuer binds the authenticated actor, stable action ID, tool name,
negotiation ID, expected version, expected status, and expiration. It carries
`authorization: "approved"` for explicit approval. Only revise also accepts
`"policy_authorized"`; only decline also accepts `"pre_authorized"`. These
decisions come from the trusted issuer, never the model or the delegation
credential alone. Revise, accept, and decline require a current `COUNTERED` offer.

`start_negotiation` takes only `id`, `expectedOfferVersion`,
`expectedStatus`, and `expiresAtUtc`. It sends an existing
`AWAITING_REQUESTER_APPROVAL` negotiation; the ID and expected version bind
the immutable existing offer terms and stored TaskMaster. Its proof must
explicitly say `"approved"` and bind `argumentFingerprint`: uppercase hex
SHA-256 of the UTF-8 JSON object serialized with default `System.Text.Json`
settings, with fields `operation` (`"start_negotiation"`), `id`, `version`,
`status`, and `expiresAtUtc` in that order. The supplied expiry needs an
explicit timezone and is normalized to UTC at millisecond precision. It must
be in the future and no later than the stored slot start, even if the draft's
previous expiry has already passed. Send rechecks slot availability, then
commits `OFFERED`, the first-send marker, refreshed expiry, and the action
receipt together. It neither appends an offer nor creates a booking.

For revise, the assertion also binds `argumentFingerprint`: uppercase hex
SHA-256 of the object serialized with default `System.Text.Json` settings, with
fields `operation`, `id`, `version`, `status`, and `offer` in that order. The nested `offer` has `slotStartUtc`,
`durationHours`, `ratePerHour`, `currency`, `expiresAtUtc`, and `message` in that
order. Canonical terms use UTC ISO timestamps, an invariant two-decimal rate
string, and a trimmed or null message. On the MCP wire the rate is a JSON
number (positive, at most two meaningful decimal places, fitting `decimal(18,2)`),
and the timestamps require explicit offsets. The slot must land on a UTC hour;
expiry must be representable at MongoDB's millisecond precision. A proof for
one rate or slot does not authorize a different one.

These four handlers are fixture-only until the trusted policy and approval flow
can issue and dispatch the authorization (AH-16). Accepting a counteroffer
records `AGREED`; it does not create a booking.

### 11.3 Tool requirements

Every state-changing tool must:

- Derive actor identity from authenticated execution context.
- Receive an `actionId` or idempotency key through trusted execution metadata generated outside the LLM, not a model-visible argument.
- Reject an action already processed with different arguments.
- For an existing negotiation, validate the expected offer version and status together.
- Return a structured result with machine-readable error codes.
- Publish the applicable domain event.
- Avoid exposing stack traces or infrastructure details to the model.

Example result:

```json
{
  "success": false,
  "code": "NEGOTIATION_VERSION_CONFLICT",
  "message": "The TaskMaster responded before this offer was submitted.",
  "currentVersion": 4,
  "currentStatus": "COUNTERED",
  "negotiationId": "..."
}
```

### 11.4 Typed argument contract

`IToolDefinition`, `ToolRegistry`, and `McpRemoteTool` must preserve JSON value types through execution and bind hiring arguments to explicit domain DTOs. Validate against the authoritative tool contract even if the model-facing schema is simplified.

- Parse `ratePerHour` as a bounded decimal with the supported monetary precision, not a floating-point approximation or locale-dependent string.
- Require integer `expectedVersion` and `durationHours`, with valid domain ranges.
- Require an explicit timezone for `slotStart`, normalize it to UTC, and enforce calendar-service's hour alignment and duration constraints.
- Preserve arrays, objects, and nulls according to the schema. Reject missing required values, wrong types, placeholder strings, overflow, and unsupported precision with a machine-readable validation error before any mutation.

The `FlattenToString`/`NormalizePlaceholder` path must not apply to hiring tools. Any retained compatibility normalization for existing product search must be explicit and isolated to that read-only tool; it must not silently affect mutation parameters.

The typed calendar transport is shared by booking and negotiation reads. Their existing argument checks and downstream validation remain in place; product tools keep their legacy string transport until AH-26/AH-27. The typed transport and scalar validation helpers do not register or authorize negotiation mutations.

### 11.5 Calendar MCP server

AH-03 selected `ModelContextProtocol.AspNetCore` **2.4.0** for calendar-service on .NET 8. The server uses `AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<CalendarMcpTools>()` and exposes `/mcp` via `MapMcp("/mcp")`. The assistant uses the same configured endpoint and explicit `StreamableHttp` mode for discovery and delegated execution. Product-service remains on legacy HTTP+SSE.

Discovery does not carry a user credential. Each protected tool invocation validates the AH-02 bearer token with `CalendarDelegationValidator` and does not fall back to the marketplace principal. `get_booking` and `list_my_bookings` require `calendar:bookings:read`; `get_booking` honors the signed `calendar:bookings:read:admin` grant, while `list_my_bookings` always lists only the delegated requester's outgoing bookings. `get_taskmaster_availability` requires `calendar:availability:read` and returns occupied intervals without booking details.

The calendar MCP endpoint tests verify discovery, authenticated reads, and rejection of unauthenticated or insufficiently scoped calls. AH-04 removed the legacy `GetBookingsTool`; chat reports calendar lookup failures without treating them as booking data.

### 11.6 Follow-up: schema validation across MCP tools

Product and calendar tools do not need a common argument format. Each owning service publishes its own MCP `inputSchema`, the JSON Schema for that tool's arguments. The assistant should validate model-generated arguments against the discovered schema before dispatch. A simplified model-facing schema helps the model generate calls but is not the execution contract.

- Preserve JSON types across the tool pipeline. For example, do not turn `{"id":["abc"]}` into a booking ID or `{"maxRate":"50"}` into a number when the search schema declares a numeric field. Check required fields, nullability, and other constraints as declared by the tool. If a schema cannot be validated, do not dispatch the call.
- Reject invalid arguments with a stable error code before invoking the remote tool. Keep actor, scopes, and action metadata separate from model arguments. Domain services still enforce authorization and business rules, such as booking visibility and availability range limits.
- Remove global `FlattenToString`/`NormalizePlaceholder` coercion. Keep a compatibility rule only if deterministic tests demonstrate its value for read-only `search_task_masters`. For example, a rule may unwrap a single string in `category` but must not merge multiple categories or apply to other tools. Validate the result against the original schema before dispatch.

AH-26 adds shared validation and applies it to calendar reads. AH-27 migrates the legacy product tools and removes global coercion. These are follow-ups to AH-04; they do not defer AH-09's typed mutation arguments or domain validation.

---

## 12. Authentication and Delegated Authorization

### 12.1 User authentication

`ai-assistant-service` already validates the same JWT used by protected marketplace services for chat. Preserve this behavior and apply it to new protected agent endpoints. Request-body identity, including any legacy `ChatRequest.UserId`, must not be trusted for authorization.

The authenticated username and roles must come from validated claims.

Current authorization-service user tokens contain `sub`, `authorities`, `iat`, and `exp`, but no `iss` or `aud`. AH-01 therefore validates the shared HS256 signing configuration and lifetime without issuer/audience validation. Do not describe this as existing issuer validation or require new claims on legacy user tokens as an incidental part of delegation.

### 12.2 MCP execution context

The current application-lifetime MCP connections do not provide sufficient per-user delegation for mutation tools.

Introduce an immutable, explicit `ToolExecutionContext` parameter through `IToolDefinition.ExecuteAsync`, `ToolRegistry.ExecuteAsync`, and `McpRemoteTool.ExecuteAsync`, separate from model-provided business arguments. It carries the validated actor, authorized scopes, correlation identifiers, and, for durable mutations, `agentRunId` and the persisted `actionId`.

HTTP entry points construct this context from authenticated claims. Background resumption reconstructs it from the owned run and its still-valid persisted authorization/approval records, not from event payload identity or a saved bearer token. Read-only chat and startup discovery do not invent agent runs or mutation action IDs.

The orchestrator must persist an action ID and its exact validated arguments before the first external mutation, and reuse them after timeout or restart. Model-supplied identity or execution-metadata fields must be rejected rather than overriding this context.

The registry may remain a singleton tool catalog, but neither it nor registered tools may capture scoped `ICurrentUserAccessor`, user tokens, or mutable per-user headers. Discovery metadata can be shared; authenticated execution sessions cannot be bound to a different caller.

AH-02 must record and prove the transport mechanism before AH-03/AH-04 proceed: either execution-scoped authenticated clients, or a verified per-call transport that binds headers and sessions to the explicit context. Do not mutate shared `HttpClient.DefaultRequestHeaders`. If the SDK cannot guarantee isolated per-call credentials, use execution-scoped clients. Cancellation, disposal, parallel callers, and background runs without `HttpContext` must be covered.

### 12.3 Delegation token trust and calendar authentication

For calendar hiring tools, issue short-lived internal delegation tokens with an actor, explicit token type, issuer, calendar-service audience, least-privilege scopes, expiration, and the applicable run/action IDs. Carry credentials and signed execution metadata outside LLM-visible tool schemas and business arguments.

Delegation must use a signing key distinct from the marketplace user-token HS256 secret. A type or `kid` field alone is insufficient: existing services do not enforce those fields. Only the calendar delegation validator may trust the delegation key, and only for explicitly delegated operations. Configure keys through secrets/configuration, with no committed values or token logging.

Calendar must validate the allowed algorithm, signature, required expiration, issuer, audience, token type, actor, and required scopes. Missing, expired, wrong-audience, wrong-type, or insufficient-scope delegation must fail closed. Delegation tokens must not fall back to the legacy user-token path or authorize unrelated REST/payment operations; other services must continue rejecting them under their existing user-token key.

Calendar currently uses bespoke `JwtAuthMiddleware` and manual controller checks, not a registered ASP.NET authentication scheme. Before AH-02/AH-03 implementation, record whether to extend that explicit enforcement pattern for MCP or introduce a dedicated ASP.NET scheme/policy. Either design must preserve existing audience-less user tokens on existing user routes while keeping delegation validation separate and mandatory on every protected MCP invocation. `UseAuthorization()` alone does not satisfy this requirement.

Tokens must never appear in prompts, tool schemas, tool results, persisted action arguments, or application logs.

Service credentials alone are insufficient because calendar-service must know which user authorized the action.

### 12.4 Authorization principle

Calendar-service performs the final authorization check. The AI service's policy decision is an additional safety boundary, not a replacement for domain authorization.

---

## 13. Approval Model

An approval is a durable record, not a conversational phrase held only in model context.

An `ApprovalRequest` must include:

- Approval ID.
- Agent run ID.
- Proposed action.
- Human-readable summary.
- Exact structured terms.
- Expiration.
- Status: `PENDING`, `APPROVED`, `REJECTED`, or `EXPIRED`.
- Approving user and timestamp.

Approval applies only to the exact terms shown. If price, time, duration, TaskMaster, or currency changes, the old approval is invalid.

### 13.1 Mandatory approval boundaries for v1

The user must explicitly approve:

- The initial external offer.
- Any counteroffer above the preferred budget.
- Any schedule outside an already approved window.
- The final agreement.
- Booking creation.
- Escrow funding or any financial operation.

The final agreement and booking creation may be presented as one approval when the UI clearly states that approval will create the booking.

---

## 14. Agent Execution Rules

The orchestration loop must be implemented in deterministic application code.

The LLM may:

- Extract structured intent.
- Select candidates from supplied tool results.
- Explain comparisons.
- Draft negotiation messages.
- Recommend a proposed action.

The LLM may not:

- Decide whether approval is legally valid.
- Supply authenticated identity.
- Create idempotency keys.
- Override budget or scheduling policies.
- Declare that a tool succeeded without a successful tool result.
- Directly change agent or negotiation state.
- Handle payment credentials.

Before a state-changing tool call, the orchestrator must:

1. Load the latest agent run and negotiation state.
2. Validate the proposed action against policy.
3. Verify a matching approval when required.
4. Generate and persist a stable action ID with the exact validated arguments, or reload the existing action for a retry.
5. Execute the tool with delegated authorization.
6. Persist the result.
7. Advance state only from the verified result.

---

## 15. Events and Resumption

Calendar-service should publish:

| Event | Recipient/use |
|---|---|
| `NEGOTIATION_OFFERED` | Notify TaskMaster |
| `NEGOTIATION_COUNTERED` | Notify requester and resume agent |
| `NEGOTIATION_AGREED` | Notify both parties and resume agent |
| `NEGOTIATION_DECLINED` | Notify requester and complete or re-plan agent |
| `NEGOTIATION_EXPIRED` | Notify both parties and complete or re-plan agent |
| `NEGOTIATION_CANCELLED` | Notify both parties |
| `NEGOTIATION_BOOKING_CREATED` | Notify both parties and complete agent run |

The AI service must consume relevant events using an inbox/checkpoint pattern:

- Deduplicate events by event ID.
- Load the referenced agent run.
- Ignore events for terminal runs.
- Re-fetch authoritative negotiation state.
- Continue from the persisted state machine.

An event is a wake-up signal, not authoritative state by itself.

### 15.1 Event contract and delivery

Use a dedicated `negotiation-events` topic for versioned negotiation domain events. Keep the existing flat `notification-events` contract compatible for current producers; do not use its string-map `ActionPayload` as the agent's durable event contract.

Calendar owns the versioned negotiation event schema. AH-10 must check in its contract/schema and fixtures alongside the calendar producer and use them in AI and notification consumer contract tests. Every envelope includes:

- `eventId`: generated once with the committed transition and retained on every outbox retry.
- `eventType`, `schemaVersion`, and `occurredAt` (UTC).
- `negotiationId`, authoritative participant identifiers, and `negotiationVersion` (the current offer revision at the time of the transition).
- `agentRunId` when linked to an agent run, `actionId` when applicable, and `bookingId` for booking creation.
- A typed event-specific payload; no credentials or unnecessary free-form messages.

Use `negotiationId` as the Kafka key and preserve `traceparent` in Kafka headers. `schemaVersion` describes the event contract. Multiple transitions can share the same `negotiationVersion`, so it is not a unique event sequence or a deduplication key; use `eventId` to identify a logical event. Manual negotiations may have no agent run; consumers must not infer an authorized run from an untrusted correlation field.

Persist each state transition, its stable event ID, and outbox payload atomically. Kafka delivery is at least once, not physically exactly once. AI and notification-service use separate consumer groups. Notification-service maps domain events to its existing persisted notification/SSE presentation and deduplicates by `(eventId, recipient)`; the AI inbox deduplicates by event ID with recoverable resumption state.

Consumers disable auto-commit and commit only after durable processing or deliberate dead-letter handling. Retryable failures leave or rewind the offset. Unsupported schema versions and malformed envelopes produce explicit errors and follow the dead-letter policy, not a success-shaped skip.

The [persistence design](AI_HIRING_AGENT_PERSISTENCE_DESIGN.md#2-ah-10-transition-and-embedded-event-outbox)
defines the single-document transition/outbox boundary and dispatch recovery.
AH-10.1/10.2 persist the events from initial send, subsequent offer revisions,
agreement, decline, expiry, and cancellation. Creating a draft or requesting
approval produces no event. The Calendar-owned
[v1 schema](../calendar-service/Contracts/NegotiationEvents/negotiation-event.v1.schema.json)
and [shared fixtures](../calendar-service/Contracts/NegotiationEvents/fixtures)
cover these transitions. Revision and status-change payloads carry `wasSent`,
derived from positive `FirstSentAtUtc` evidence. Even if a cancellation or
expiry event exists, a notification must not be sent to the TaskMaster when
`wasSent` is false, including unknown legacy history. The unchanged initial
`NEGOTIATION_OFFERED` v1 payload has no `wasSent` field: that event is itself
committed only when the aggregate crosses the first-send boundary. AH-10.3
publishes persisted events to Kafka, and AH-10.4 consumes them into the
existing notification inbox and live stream without changing the legacy topic.
The AI consumer remains separate.

---

## 16. Booking Creation

An agreed negotiation must produce at most one booking.

Calendar-service must:

- Verify both parties agreed to the same offer version.
- Re-check the requested slot before booking.
- Use the agreed rate and duration from server-side negotiation state.
- Reject client- or model-supplied replacement prices.
- Store the source `NegotiationId` on the booking.
- Enforce a unique `NegotiationId` to booking relationship.
- Return the existing booking when the same idempotent action is retried.

If the slot became unavailable, the negotiation must not silently select another time. It should return a conflict so the agent can ask for approval or prepare a new offer.

### 16.1 Price authority and existing booking behavior

Before conversion, the agreed immutable negotiation revision is authoritative for terms. Conversion creates an `ACCEPTED`, unfunded booking, not a new `PENDING` request requiring a second TaskMaster acceptance. Copy `SlotStart`, `DurationHours`, and `OfferedRatePerHour` from that revision and call the existing `FixAgreedPrice(agreedCurrency)` logic once to establish `AgreedAmount` and `AgreedCurrency`, including its two-decimal, midpoint-to-even rounding.

The approval UI must show that same computed total and currency. After conversion, the booking's frozen agreed amount/currency are authoritative for escrow; the linked negotiation remains immutable provenance. Neither subsequent negotiation operations nor direct-booking endpoints may reprice the converted booking. Preserve legacy direct-booking behavior and do not reinterpret old booking messages as negotiation revisions.

### 16.2 Availability, coexistence, and concurrency

Open negotiations, including `AGREED` negotiations awaiting conversion, do not reserve slots. They may coexist with direct pending bookings and other negotiations for the same slot. Existing direct-booking duplicate-request rules still apply.

Agreement conversion must share calendar-service's occupied-range enforcement with direct booking acceptance, including all hours of a multi-hour booking. A successful conversion applies the same auto-decline behavior and notifications for overlapping `PENDING` bookings. Conversely, direct acceptance may make an open negotiation's terms unavailable; it must not silently change those terms or turn the negotiation into a booking.

Re-check availability on proposals, agreement acceptance, and final conversion; loss of availability must not prevent declining or cancelling a negotiation. A losing conversion returns a typed slot conflict and leaves no partial booking; the run returns to planning or requests user direction. The negotiation remains unconverted until an explicit valid transition or expiry. Terms already marked `AGREED` cannot be silently revised; replacement terms require a new offer/negotiation and approval.

AH-05/AH-21 must document the repository-level atomicity and recovery mechanism covering the unique negotiation-to-booking link, occupied ranges, negotiation state, and durable booking-created event. A read-then-write availability check or process-local lock alone is insufficient across service replicas. Coordinate any necessary change to the direct acceptance path so both paths use the same concurrency boundary.

Use a partial unique index for non-null `NegotiationId` so legacy/direct bookings without a negotiation remain valid. Concurrency tests must use Mongo-backed repositories and independent service instances, not only mocks or concurrent calls to one singleton, and cover direct acceptance racing conversion, overlapping multi-hour conversions, retries, and interruption between durable writes.

### 16.3 Persistence and recovery decision

The [AH-05.5 persistence design](AI_HIRING_AGENT_PERSISTENCE_DESIGN.md#3-ah-21-one-transaction-for-agreement-to-booking-conversion)
selects one MongoDB transaction for the booking, negotiation link/state, all
occupied-hour claims, and embedded booking-created outbox entry. Direct
acceptance must share that boundary. It also documents pending-creation
coordination, retry/unknown-commit handling, and legacy backfill.

This is a future AH-21 implementation requirement, not an existing guarantee.
The current standalone MongoDB deployment must first migrate to a replica set;
AH-05.5 changes no deployment or runtime behavior.

---

## 17. Error and Recovery Behavior

| Failure | Required behavior |
|---|---|
| Product or calendar tool unavailable | Keep the run resumable; report temporary unavailability |
| MCP connection lost | Retry with bounded backoff; do not duplicate mutation |
| Agent restart | Resume from persisted state and action records |
| Duplicate event | Ignore after inbox deduplication |
| Duplicate tool request | Return the prior result for the same action ID |
| Version conflict | Reload authoritative negotiation and re-plan |
| Approval expired | Request a new approval |
| Offer expired | Mark the run completed or ask whether to prepare a new offer |
| Slot conflict at booking | Do not create a booking; return to planning |
| Model returns invalid structured output | Reject it and retry extraction with bounded attempts |
| Policy violation | Block the action and request user input |

Failures must never be converted into success-shaped responses.

---

## 18. API and User Experience

The existing chat endpoint may remain for simple questions. Durable agent operations should have explicit resources.

Suggested endpoints:

```text
POST /api/ai-assistant/agent-runs
GET  /api/ai-assistant/agent-runs/{id}
POST /api/ai-assistant/agent-runs/{id}/messages
POST /api/ai-assistant/approvals/{id}/approve
POST /api/ai-assistant/approvals/{id}/reject
POST /api/ai-assistant/agent-runs/{id}/cancel
```

The frontend should display:

- Current goal and constraints.
- Candidate comparison.
- Current negotiation terms and history.
- Whether the agent is waiting for the user or TaskMaster.
- Exact terms requiring approval.
- Booking result.
- Audit-friendly action timeline.

The UI must not present a draft or pending tool call as completed.

Keep browser-facing paths aligned across the React API module, Express BFF route, and downstream controller. The BFF already proxies the entire `/api/ai-assistant` prefix and preserves authorization, so both agent-run and approval resources belong under that existing prefix. Preserve the existing authentication storage keys used by frontend and E2E setup.

### 18.1 Requester negotiation REST contract (AH-07)

These are calendar-service routes under `/api/negotiations`. The browser uses
`/calendar-service/api/negotiations`; the existing calendar proxy strips only
`/calendar-service`. The plural resource has its own controller, separate from
the existing `/api/booking` routes, and uses the same item/action pattern.

| Method and calendar path | JSON request body | Success |
|---|---|---|
| `POST /api/negotiations` | `StartNegotiationRequest` | `201 Created` with a `NegotiationResponse` and a relative `Location` for its detail route. Creates an unsent `DRAFT` and requester offer version 1. |
| `GET /api/negotiations` | None | `200 OK` with a `NegotiationResponse[]` (`[]` if empty), newest created first with descending ID as the tie-breaker. Includes all persisted statuses for this requester. |
| `GET /api/negotiations/{id}` | None | `200 OK` with the requester's `NegotiationResponse`. |
| `POST /api/negotiations/{id}/revise` | `ReviseNegotiationRequest` | `200 OK` with the updated `NegotiationResponse`; `COUNTERED` becomes `OFFERED` and appends the next offer version. |
| `POST /api/negotiations/{id}/decline` | `NegotiationPrecondition` | `200 OK` with the updated `NegotiationResponse`; the requester declines a `COUNTERED` offer. Status becomes `DECLINED`; the offer version and history are unchanged. |
| `POST /api/negotiations/{id}/cancel` | `NegotiationPrecondition` | `200 OK` with the updated `NegotiationResponse`; an unexpired non-terminal negotiation becomes `CANCELLED`. The offer version and history are unchanged. |

Creation does not send an offer, notify the TaskMaster, or reserve the slot.
Requester approval is authorization to send, not a TaskMaster's acceptance of
an offer. AH-07 has no approval, send, acceptance, TaskMaster-action, expiration,
or booking-conversion route. The controller delegates transitions to
`INegotiationService` and does not reproduce the state machine in §9.2.

#### Authentication and ownership

Every route requires the existing user JWT in `Authorization: Bearer <token>`.
Reject unauthenticated requests before validating the body. Use the authenticated
JWT subject as the requester; never take identity from the body, query string,
or another header. Do not accept delegated MCP tokens on these REST routes. For
create, the service forwards the validated bearer for the product-service lookup;
only product-service supplies the TaskMaster owner.

List with `ListForRequesterAsync` for that subject, not a supplied username.
On **every item route**, including writes, verify exact ordinal equality with
the stored requester before returning a resource or invoking the action. The
domain `GetAsync` allows either participant and is not sufficient by itself.
Neither the TaskMaster nor an unrelated caller (including an administrator) can
read or mutate the item through these routes. This guard also prevents calling
the TaskMaster branch of the shared decline action or exposing a conflict
to the TaskMaster.

#### Request DTOs and validation

All body properties are camelCase JSON. The HTTP DTOs are separate from
persistence models and map to the service requests.

| DTO | Fields |
|---|---|
| `StartNegotiationRequest` | `taskMasterId` (required nonblank string, no leading/trailing whitespace) and all offer terms below. |
| `ReviseNegotiationRequest` | Both `NegotiationPrecondition` fields and the full replacement offer terms below. The record's TaskMaster and currency cannot change. |
| `NegotiationPrecondition` | `expectedOfferVersion` (required positive integer) and `expectedStatus` (required nonblank string, copied exactly from the last read). |

Offer terms use the following fields:

| Field | Type and validation |
|---|---|
| `slotStartUtc` | Required ISO 8601 UTC timestamp with `Z`; strictly future and on the hour. |
| `durationHours` | Required JSON integer, 1–24 hours. |
| `ratePerHour` | Required JSON number representable as a decimal, positive with at most two decimal places of precision. |
| `currency` | Required string, exactly `USD`. |
| `expiresAtUtc` | Required ISO 8601 UTC timestamp with `Z`; strictly future and no later than `slotStartUtc`. |
| `message` | Optional string or `null`; trim surrounding whitespace, treat blank as `null`, and reject more than 1,000 characters after trimming. |

A missing profile owner or an attempt to negotiate with one's own profile
(case-insensitive comparison) is invalid. Create and revise re-check occupied
bookings (accepted, in progress, implemented, or completed); pending bookings
and other negotiations do not occupy a slot. Neither action reserves anything.
Decline and cancel do not re-check availability.

Both preconditions are required on revise, decline, and cancel. Pass the
client-supplied pair unchanged; the service checks and atomically matches both
when writing. Do not substitute values from the ownership read. Status can
change without a new offer version. At or after aggregate expiry an otherwise
valid action fails with `OfferExpired`; a read returns the persisted status
and does not expire the record. The six-offer history limit applies to revise,
not to decline or cancel.

#### Response DTOs

`NegotiationResponse` contains `id` and `taskMasterId` (opaque strings),
`status` (a state from §9.2), `currentOfferVersion` (integer), `currentOffer`
(an `OfferResponse`), `expiresAtUtc`, `createdAtUtc`, `updatedAtUtc`, and
`offers` (an `OfferResponse[]` ordered by ascending version). `currentOffer`
matches the entry at `currentOfferVersion`. `expiresAtUtc` on the negotiation
is authoritative for actionability; an offer's own expiration is historical
and may differ after an approved send.

`OfferResponse` contains `offerId` (string), `version` (integer), `proposedBy`
(`REQUESTER` or `TASKMASTER`), the six offer-term fields above (including
nullable `message`), and `createdAtUtc`. All response timestamps are UTC with
`Z`. Return all immutable revisions, including version 1, without rewriting
or pruning their terms or timestamps.

#### HTTP errors

Use calendar's thin-controller error-mapping pattern, but map only known
negotiation errors, not every `InvalidOperationException`. REST errors
produced by this API carry `code` (stable string) and `message` (safe
human-readable string). Do not expose resource details on `401`, `403`, or `404`.

| HTTP | `code` | Meaning |
|---|---|---|
| `400 Bad Request` | `ValidationFailed` | Malformed JSON or wrong field types, missing required terms or either precondition, invalid terms, missing profile owner, or self-negotiation. |
| `401 Unauthorized` | `Unauthenticated` | Missing, invalid, or expired user bearer token, or no usable authenticated subject. |
| `403 Forbidden` | `UnauthorizedParticipant` | Authenticated caller is not this item's requester, or the action is reserved for the other actor in the current state (e.g. declining an `OFFERED` offer). |
| `404 Not Found` | `NotFound` | No negotiation matches the identifier, or product-service definitively reports that the requested TaskMaster does not exist. |
| `409 Conflict` | `StaleWrite`, `InvalidTransition`, `OfferExpired`, `SlotUnavailable`, `OfferLimitReached` | Precondition mismatch or lost conditional write, action not permitted in that state, offer expired, slot occupied, or revision cap reached, respectively. |
| `500 Internal Server Error` | `InternalError` | Unexpected server fault or broken invariant. |
| `502 Bad Gateway` | `DependencyFailure` | Unexpected response or unusable payload from product-service. |
| `503 Service Unavailable` | `DependencyUnavailable` | A required service or data store is temporarily unavailable, including transport failure or timeout. |

Only `StaleWrite` adds `currentOfferVersion` and `currentStatus` to the error
body, and only for the authorized requester. These are the latest values
observed by the service; reload detail for current terms before retrying.
Draft creation uses a negotiation-specific TaskMaster lookup that distinguishes
a confirmed `404` from an upstream failure. The direct-booking lookup keeps
its existing behavior.

#### Examples

Browser request (assuming the dates are still in the future and the slot is
available): `POST /calendar-service/api/negotiations`.

```json
{
  "taskMasterId": "65a000000000000000000001",
  "slotStartUtc": "2030-07-12T15:00:00Z",
  "durationHours": 2,
  "ratePerHour": 45.50,
  "currency": "USD",
  "expiresAtUtc": "2030-07-11T19:00:00Z",
  "message": "Please bring a ladder."
}
```

`201 Created`, `Location: negotiations/65a000000000000000000002` (resolves
under the same browser or service prefix as the request):

```json
{
  "id": "65a000000000000000000002",
  "taskMasterId": "65a000000000000000000001",
  "status": "DRAFT",
  "currentOfferVersion": 1,
  "currentOffer": {
    "offerId": "a39849e3-1d9e-4ad0-8275-172c15ca7e84",
    "version": 1,
    "proposedBy": "REQUESTER",
    "slotStartUtc": "2030-07-12T15:00:00Z",
    "durationHours": 2,
    "ratePerHour": 45.50,
    "currency": "USD",
    "message": "Please bring a ladder.",
    "createdAtUtc": "2030-07-10T10:00:00Z",
    "expiresAtUtc": "2030-07-11T19:00:00Z"
  },
  "expiresAtUtc": "2030-07-11T19:00:00Z",
  "createdAtUtc": "2030-07-10T10:00:00Z",
  "updatedAtUtc": "2030-07-10T10:00:00Z",
  "offers": [
    {
      "offerId": "a39849e3-1d9e-4ad0-8275-172c15ca7e84",
      "version": 1,
      "proposedBy": "REQUESTER",
      "slotStartUtc": "2030-07-12T15:00:00Z",
      "durationHours": 2,
      "ratePerHour": 45.50,
      "currency": "USD",
      "message": "Please bring a ladder.",
      "createdAtUtc": "2030-07-10T10:00:00Z",
      "expiresAtUtc": "2030-07-11T19:00:00Z"
    }
  ]
}
```

If another request already cancelled this draft,
`POST /calendar-service/api/negotiations/65a000000000000000000002/cancel`
with `{"expectedOfferVersion":1,"expectedStatus":"DRAFT"}` returns `409 Conflict`,
even though the version has not advanced:

```json
{
  "code": "StaleWrite",
  "message": "The negotiation no longer has the expected offer version and status.",
  "currentOfferVersion": 1,
  "currentStatus": "CANCELLED"
}
```

### 18.2 TaskMaster negotiation REST contract (AH-08)

AH-08.2 implements the list and detail routes and their durable visibility
gate. AH-08.3 implements the action routes. AH-08.4 adds a separate
**Negotiation Requests** entry beside **Booking Requests** for TaskMasters:
`/negotiations/incoming` lists offers and `/negotiations/incoming/{id}`
shows the current terms and immutable history.

The TaskMaster inbox is separate from the requester routes in §18.1. Use
`/api/taskmasters/me/negotiations` in calendar-service and
`/calendar-service/api/taskmasters/me/negotiations` in the browser, through
the existing calendar BFF proxy. `me` is the authenticated owner, not a
profile ID or username supplied by the browser. The inbox spans that
owner's TaskMaster profiles.

| Method and calendar path | JSON request body | Success |
|---|---|---|
| `GET /api/taskmasters/me/negotiations` | None | `200 OK` with `NegotiationResponse[]` (`[]` if empty), newest created first with descending ID as the tie-breaker. Only visible records are returned. |
| `GET /api/taskmasters/me/negotiations/{id}` | None | `200 OK` with the visible negotiation's current terms and history. |
| `POST /api/taskmasters/me/negotiations/{id}/counter` | Both preconditions and the full replacement offer terms from §18.1 | `200 OK` with the updated `NegotiationResponse`: `COUNTERED`, with the next immutable `TASKMASTER` offer appended. |
| `POST /api/taskmasters/me/negotiations/{id}/accept` | `NegotiationPrecondition` | `200 OK` with the updated `NegotiationResponse`: `AGREED`, with version and history unchanged. |
| `POST /api/taskmasters/me/negotiations/{id}/decline` | `NegotiationPrecondition` | `200 OK` with the updated `NegotiationResponse`: `DECLINED`, with version and history unchanged. |

#### Owner authorization and visibility

Require the existing user bearer JWT and a usable authenticated subject
before body validation. Do not accept delegated MCP tokens. The subject must
match the aggregate's stored `TaskMasterUsername` exactly (ordinal). The
owner is established from product-service at draft creation, as in §9.2;
do not accept an owner from request data or substitute a fresh profile
lookup, requester identity, or an administrative role.

Require **both** owner match and durable evidence of the first approved
send on the server for list, detail, and all actions. The inbox query must
apply both gates before returning results, not rely on UI filtering.
`ListForTaskMasterAsync` and `GetForTaskMasterAsync` apply the same owner,
send-evidence, and visible-status filter. The general `GetAsync` allows either
participant and is not sufficient for this route family. On item routes
check visibility before returning or acting on the resource,
including before exposing stale version or status. Use the same generic
`404 NotFound` for missing, hidden, and non-owned items, even if the caller
is their requester. Do not expose terms, history, status, or existence.
AH-07's requester-only reads, mutations, and error semantics are unchanged.

#### Durable send evidence

Before AH-08.2, `Negotiation` stored the current state and immutable offer
revisions, but no record of the send transition. Sending reset the aggregate
expiry without appending a revision. A later cancel or expiry overwrites
the status and update timestamp, so an older first-revision `CANCELLED` or
`EXPIRED` document does not reliably say whether it was sent.

The aggregate now stores one internal nullable UTC timestamp, `FirstSentAtUtc`.
It is absent on draft creation. `NegotiationService.SendOfferAsync` uses
`NegotiationRepository.TryMarkSentAsync` to stamp it only in the same
successful conditional write as the initial
`AWAITING_REQUESTER_APPROVAL` → `OFFERED` transition, along with status,
expiry, and `UpdatedAt`. The write matches the ID, expected offer version,
expected status, and an unset send marker. A losing write cannot stamp it.
Never set it on request-approval or revise, and never overwrite or clear it
on any later transition. It records that the offer crossed the send boundary, not that
a notification arrived or that the TaskMaster read it; the stamp is not
approval proof. The separate AH-09 MCP path records these same fields and the
action receipt in one conditional write after verifying approval (§11.2).

**Legacy policy:** Fail closed when positive send evidence is absent or
unknown, even for an apparently sent record. Do not synthesize stamps from
current state, expiry differences, or offer history. No backfill is part of
this contract; any later repair needs independently verifiable send evidence
and a separately reviewed migration. Requesters retain their AH-07 access.

#### Visibility and action matrix

| Persisted status | Visible to the stored TaskMaster owner? | TaskMaster actions |
|---|---|---|
| `DRAFT`, `AWAITING_REQUESTER_APPROVAL` | Never | None |
| `OFFERED` | Only with send evidence | Accept, decline, or counter while unexpired; counter also requires room for a new revision. |
| `COUNTERED` | Only with send evidence | None; waiting for the requester. |
| `AGREED`, `BOOKING_CREATED`, `DECLINED` | Only with send evidence | None; read-only history. |
| `CANCELLED`, `EXPIRED` | Only with send evidence | None; a previously sent offer stays visible, an unsent record stays hidden. |

Reads return the persisted status and do not expire or mutate the record.
The detail view shows the aggregate expiry with the current terms and each
revision's original expiry in history. Controls appear only for a visible
`OFFERED` record before the aggregate `expiresAtUtc`; the counter control is
also hidden at the six-revision cap. While a response is pending, the UI
keeps the existing status and disables submission. `AGREED` displays as
**Agreed — not yet booked**, distinct from `BOOKING_CREATED`.

#### Preconditions, response, and conflicts

Every action requires `expectedOfferVersion` (positive integer) **and**
`expectedStatus` (nonblank string, copied exactly from the last read).
Forward the pair unchanged to the corresponding negotiation service action;
do not replace it with values from the visibility lookup. The service
applies §9.2 and the atomic write matches both fields, including when a
competing action changes only status. Accept rechecks the current slot;
counter validates the full terms from §18.1 (including the same currency)
and checks the proposed slot. Neither reserves time or creates a booking.
Decline does not recheck availability. The six-revision cap blocks only
countering, not accepting or declining. All three are blocked at expiry.

List items, detail, and successful actions reuse §18.1's `NegotiationResponse`
and `OfferResponse` DTOs. Return `id`, `taskMasterId`, `status`,
`currentOfferVersion`, `currentOffer`, `expiresAtUtc`, `createdAtUtc`,
`updatedAtUtc`, and all immutable `offers` in ascending version order.
The aggregate expiry governs actions; an offer revision retains its own
historical expiry. Do not serialize the persistence model, participant
usernames, the send marker, or approval metadata.

Use the safe `{code, message}` envelope. Errors for this route family are:

| HTTP | `code` | Meaning |
|---|---|---|
| `400 Bad Request` | `ValidationFailed` | Malformed body, a missing or invalid precondition, or invalid counter terms. Request-shape validation does not depend on item existence. |
| `401 Unauthorized` | `Unauthenticated` | Missing/invalid user JWT or unusable subject. |
| `403 Forbidden` | `UnauthorizedParticipant` | For a visible item, §9.2 reserves this action for the other actor in the current state (e.g. accept or decline in `COUNTERED`). |
| `404 Not Found` | `NotFound` | The item does not exist or is not visible to this caller; use the same response for both. |
| `409 Conflict` | `StaleWrite`, `InvalidTransition`, `OfferExpired`, `SlotUnavailable`, `OfferLimitReached` | Precondition mismatch or lost write, unsupported action in the state, expiry, occupied slot, or revision cap, respectively. |
| `500 Internal Server Error`, `503 Service Unavailable` | `InternalError`, `DependencyUnavailable` | Unexpected fault or temporary dependency failure; never report failure as an empty inbox. |

Only `StaleWrite` adds `currentOfferVersion` and `currentStatus`, and
only for an authorized, visible item. The detail view explains a stale
conflict, discards any open counter form, and reloads the current terms,
expiry, and action state. A `404` on reload clears the detail; returning
to the inbox fetches a fresh list. The UI never retries the mutation with
new preconditions: it requires a fresh decision on the reloaded terms.

#### Examples

`GET /calendar-service/api/taskmasters/me/negotiations/65a000000000000000000002`
returns `200 OK` for the owner after the initial send. The aggregate has a
new expiry; the original draft revision is unchanged:

```json
{
  "id": "65a000000000000000000002",
  "taskMasterId": "65a000000000000000000001",
  "status": "OFFERED",
  "currentOfferVersion": 1,
  "currentOffer": {
    "offerId": "a39849e3-1d9e-4ad0-8275-172c15ca7e84",
    "version": 1,
    "proposedBy": "REQUESTER",
    "slotStartUtc": "2030-07-12T15:00:00Z",
    "durationHours": 2,
    "ratePerHour": 45.50,
    "currency": "USD",
    "message": "Please bring a ladder.",
    "createdAtUtc": "2030-07-10T10:00:00Z",
    "expiresAtUtc": "2030-07-11T19:00:00Z"
  },
  "expiresAtUtc": "2030-07-12T12:00:00Z",
  "createdAtUtc": "2030-07-10T10:00:00Z",
  "updatedAtUtc": "2030-07-11T20:00:00Z",
  "offers": [
    {
      "offerId": "a39849e3-1d9e-4ad0-8275-172c15ca7e84",
      "version": 1,
      "proposedBy": "REQUESTER",
      "slotStartUtc": "2030-07-12T15:00:00Z",
      "durationHours": 2,
      "ratePerHour": 45.50,
      "currency": "USD",
      "message": "Please bring a ladder.",
      "createdAtUtc": "2030-07-10T10:00:00Z",
      "expiresAtUtc": "2030-07-11T19:00:00Z"
    }
  ]
}
```

If the requester subsequently cancels, `POST` to the same URL with
`/accept` appended and `{"expectedOfferVersion":1,"expectedStatus":"OFFERED"}`
returns `409 Conflict` to the owner. Reload shows read-only `CANCELLED`
history; a version-1 draft cancelled **before** sending would instead stay
out of the inbox and return `404` on detail and actions.

```json
{
  "code": "StaleWrite",
  "message": "The negotiation no longer has the expected offer version and status.",
  "currentOfferVersion": 1,
  "currentStatus": "CANCELLED"
}
```

The TaskMaster UI uses only these TaskMaster REST routes. TaskMaster
agent/MCP, requester approval/send, notification delivery, booking
conversion, and account-deletion behavior are outside AH-08.

---

## 19. Observability and Audit

Required telemetry:

- Agent runs started, completed, failed, and cancelled.
- Time spent waiting for user and TaskMaster.
- Tool call count, latency, and failure rate.
- Approval request and rejection rate.
- Negotiation rounds.
- Version conflicts.
- Duplicate actions prevented.
- Agreement-to-booking conversion rate.

Logs and traces should correlate:

- `agentRunId`
- `negotiationId`
- `bookingId`
- `actionId`
- `eventId`

Prompts, JWTs, payment data, and sensitive free-form messages must not be logged by default.

---

## 20. Testing Requirements

### 20.1 Unit tests

- Intent-to-goal validation.
- Policy decisions at and above budget limits.
- Approval matching and invalidation.
- Agent state transitions.
- Negotiation state transitions.
- Optimistic concurrency.
- Idempotent action handling.
- Event deduplication.

### 20.2 Integration tests

- Authenticated MCP read and write calls.
- Actor identity propagation.
- Initial offer creation.
- TaskMaster counteroffer.
- User approval and acceptance.
- Agreement-to-booking conversion.
- Restart and resume.
- Duplicate event and duplicate tool-call handling.
- Slot conflict during final booking.
- Parallel MCP calls from different users, with no identity or action-ID leakage.
- Background event resumption without an HTTP request or persisted bearer token.
- Legacy user-token compatibility and rejection of delegated tokens on unrelated routes/services.
- Typed argument rejection for malformed money, versions, dates, arrays, and placeholders.
- Mongo-backed direct acceptance versus conversion races, including multi-hour overlaps.
- Stable event IDs across outbox retries, schema compatibility, and per-recipient notification deduplication.
- History beyond two messages reaching server-side context assembly through the browser.

### 20.3 End-to-end scenarios

1. User approves an offer; TaskMaster accepts; booking is created.
2. TaskMaster counters within the automatic policy; agent responds.
3. TaskMaster counters above the maximum; agent blocks and asks the user.
4. User rejects a counteroffer.
5. Offer expires while the agent is offline.
6. Calendar-service times out after accepting an action; retry does not duplicate it.
7. An unauthorized user attempts to access another user's run or negotiation.
8. The model attempts to exceed the stored budget; policy enforcement blocks it.

Run browser scenarios with the repository's single-worker Playwright setup against the real Compose stack, reusing authenticated storage-state helpers and unique users where pending-request rules apply. Stub model/network responses for deterministic decisions; do not depend on live Ollama wording or fixed sleeps.

---

## 21. Delivery Plan

### Phase 1 - Secure calendar tools

- Preserve the implemented AI JWT authentication and extend it to new protected endpoints.
- Add explicit tool execution context, isolated delegated transport, and separate delegation-token trust.
- Complete the .NET MCP compatibility spike and calendar authentication integration decision.
- Add calendar-service MCP server.
- Expose authenticated read-only availability and booking tools.
- Replace the local `GetBookingsTool`.

### Phase 2 - Manual negotiation

- Store each `Negotiation` as one MongoDB document with embedded, immutable offer history capped at six total revisions. Guard mutations by the expected offer version and status.
- Add REST/UI support for TaskMaster accept, decline, and counteroffer.
- Add MCP negotiation tools.
- Add Kafka negotiation events.
- Require explicit approval for every requester mutation.

AH-06 is complete at the calendar-service domain and service level: negotiation
state transitions, participant authorization, expected version/status
concurrency, availability re-checks without reservation, and system-only
expiry, with Mongo-backed race coverage. AH-07 implements the requester REST
routes in §18.1. Not yet built for this phase: TaskMaster REST/UI, MCP tools
with approval-bound authorization, a scheduled expiration job, Kafka
negotiation events, and booking conversion.

### Phase 3 - Durable agent

- Add the AI service state store with dedicated provisioning, credentials, and database-ownership enforcement.
- Add agent runs, actions, approvals, and event checkpoints.
- Replace both browser and service two-message limits with coordinated, bounded, token-budgeted context assembly.
- Add rolling conversation summaries and retrieval of relevant earlier messages.
- Implement deterministic state-machine orchestration.
- Resume runs from Kafka events.
- Add agent status and approval UI.

### Phase 4 - Policy-controlled automation

- Add structured negotiation policies.
- Permit automatic counteroffers within approved limits.
- Enforce maximum rounds and expiration.
- Add policy decision audit records.

### Phase 5 - Agreement and booking

- Add idempotent agreement-to-booking conversion.
- Re-check availability during conversion.
- Require final user approval.
- Link negotiation, agent run, and booking records.

### Phase 6 - Financial handoff

- Show escrow funding as the next required user action.
- Do not enable automatic payment until a separate payment-agent security specification is approved.

### 21.1 Review-driven backlog prerequisites

The companion backlog's task IDs remain the delivery references. The following scope is required even where its original task wording is shorter; unresolved implementation choices must be recorded before dependent tasks start.

| Task(s) | Required scope or prerequisite |
|---|---|
| AH-01 | Already implemented for chat; preserve signing/lifetime validation and do not imply legacy issuer/audience claims exist |
| AH-02 | Explicit execution context through the full tool pipeline; isolated transport/lifetimes; distinct delegation key; calendar authentication decision and legacy compatibility |
| AH-03 | .NET MCP package/transport spike and explicit registration; depends on AH-02's authentication/transport contract |
| AH-04 | Retire the local tool and its misleading model-visible "all bookings" description; use caller-authorized calendar tools |
| AH-05, AH-06 | Booking/negotiation authority and coexistence rules; Mongo-backed concurrency coverage |
| AH-08 | TaskMaster REST/UI only in v1; no TaskMaster-side agent |
| AH-09 | Typed arguments and trusted action metadata across AI and calendar, not just calendar tool definitions; requires AH-03's MCP server infrastructure |
| AH-10 | Dedicated domain topic, versioned envelope, durable event IDs/outbox, notification deduplication, and shared contract fixtures |
| AH-11 | Store decision plus provisioning, credentials, bootstrap/configuration, and ownership-check updates |
| AH-12, AH-23 | React/BFF/controller routing alignment under the existing AI prefix |
| AH-14 | Coordinated frontend and backend history handling, including reload/restart behavior |
| AH-15, AH-17 | Persist actions before dispatch; reuse IDs on retry; reconstruct authorized execution context for background resumption |
| AH-21 | Requires AH-03/AH-09's MCP execution contracts and AH-10's event infrastructure as well as AH-06; reconcile price, accepted status, occupied ranges, unique links, and crash recovery |
| AH-25 | Real-stack, single-worker, stubbed-model E2E scenarios plus the integration cases in section 20.2 |
| AH-26 | Validate calendar reads against each discovered MCP `inputSchema` while preserving JSON types and delegated identity |
| AH-27 | Migrate product tools to the same validation path and remove global argument coercion |

Documentation-path cleanup identified by the review is separate from this feature; do not restore moved root specs or change unrelated instructions as part of hiring-agent implementation.

---

## 22. Acceptance Criteria

The feature is complete when:

- A user can create a durable hiring goal from chat.
- The agent can search TaskMasters and verify availability.
- The user can approve an exact initial offer.
- The TaskMaster can accept, decline, or counter.
- The agent resumes after a TaskMaster response without relying on chat history.
- Budget, schedule, round, and approval rules are enforced outside the LLM.
- Every mutation uses authenticated delegated identity, optimistic concurrency, and idempotency.
- An agreed negotiation creates exactly one booking.
- The agent cannot fund escrow or perform payment operations automatically.
- Users can inspect the current state, terms, approvals, and action history.
- Restarts, retries, duplicate events, and version conflicts do not create duplicate offers or bookings.

---

## 23. Future Service Extraction

Negotiation should remain in calendar-service for the initial implementation because availability, agreed price, and booking creation form one consistency boundary.

A separate `hiring-service` should be considered when the domain expands to include:

- Multi-provider bidding.
- Contracts and signatures.
- Milestones.
- Scope changes after booking.
- Disputes.
- Cancellations with negotiated penalties.
- Complex pricing beyond hourly rates.

If extracted, hiring-service would own negotiations and expose its own MCP server, while calendar-service would remain authoritative for availability and bookings.
