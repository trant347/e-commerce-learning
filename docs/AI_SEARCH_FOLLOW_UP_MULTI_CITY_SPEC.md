# AI Search Follow-Up and Two-City Search Specification

> Status: **Proposed, not implemented; specification review required**
>
> Created: 2026-11-08.
>
> The user confirmed the desired behavior and exclusions below. The technical
> design is a proposal, not implementation approval or release approval.
> This document does not enable any feature or change runtime configuration.

## 1. Confirmed intent and scope

Preserve the most recently requested marketplace service when a user refines a
search without repeating the service name. Support an explicit request for that
same service in **both Seattle and Chicago**, with results separated by city.

The motivating exchange, with provider details omitted, is:

```text
User: Find me a tutor living in Seattle.
Assistant: [Tutor search response and booking question.]
User: Yes.
Assistant: [Repeats the booking question.]
User: With that tutor.
Assistant: [Asks for a date and time.]
User: Could you find me someone to fix my kitchen table, I live in Chicago.
Assistant: [Carpenter search response.]
User: What about Seattle, I need to find one in Chicago too.
Assistant: Which single marketplace service would you like to find?
```

The confirmed interpretation of the final message is **carpenters in Seattle
and Chicago**, not tutors, not Seattle instead of Chicago, and not a new
unspecified service. Actual provider records must come from new tool execution.

### Requirements

- Bind an elliptical search follow-up to the latest unambiguous user-authored
  service request still present in the bounded context.
- Treat a new explicit service request as a topic change: kitchen-table repair
  supersedes the earlier tutoring topic.
- Distinguish adding a city from replacing a city.
- Search each explicitly requested city using the same validated category and
  applicable hard filters.
- Present each city's results and completion status separately.
- Preserve category/filter validation, grounding, result order, authentication,
  the five-round shared budget and the original request deadline.

### Out of scope

- Fixing the earlier bare "yes" or tutor booking-confirmation exchange.
- Creating bookings, taking payments, authorizing mutations or durable hiring
  agent actions.
- Durable conversation storage, candidate-reference memory or trusting an
  earlier assistant/provider statement as marketplace evidence.
- Multiple categories, more than two cities, radius/nearby search, nationwide
  fallback or different rate/rating constraints for each city.
- Fixing every existing filter-extraction reliability issue or increasing
  round/repair allowances.
- Enabling on-demand search, Jev or any other independently gated deployment.

## 2. Current implementation and evidence limits

The transcript is a user-reported real-service observation, not a captured
automated reproduction. The generic clarification text alone does not identify
which category/orchestration outcome occurred. No claim is made that the
reported provider details were independently verified.

Current implementation anchors:

| Area | Current behavior |
|---|---|
| `AiAssistantService.RunConversationAsync` | Main conversation uses the configured history window; decision/filter history is built separately from all supplied user turns. |
| `CategoryDecisionService` | Interprets intent and one category against a captured catalog, using the configured ChatModel or Jev provider. |
| `SearchFilterExtractionService` | Accepts one scalar `location`; validates evidence and recognizable explicit constraints across the supplied user history. It has no service-episode or location-set update contract. |
| `SearchOrchestrator` | Sequential category decision, filter extraction/validation, then one locked MCP retrieval. |
| `TaskMasterMcpTools.searchTaskMasters` | Accepts one location string; returns up to ten TaskMasters as an array. |
| `LocationNormalizer.normalizeForSearch` | Product-owned city/state interpretation. A comma means city-plus-state, not a list of cities. |
| `ProductCacheService.searchWithFilters` | Validates category and normalizes location before querying the per-filter cache/repository. |
| `TaskMasterSearchRepositoryImpl` | Applies exact category and normalized location criteria; no new ranking policy is specified here. |
| `AiAssistantService.ExtractMentions` | Supports a top-level array or an object's `taskMasters` array, but does not currently traverse arbitrary nested groups. |

The active shared cap is **five**: four working decision/model rounds plus one
reserved tool-free final-answer round. The ten-round experiment retained in
[the on-demand discussion](AI_SEARCH_ON_DEMAND_DISCUSSION.md#ten-round-retest-2026-11-08)
did not improve on-demand constrained completion: it remained 2/5. Incomplete
requests returned filter clarification with spare rounds. This is evidence
against treating a larger cap as the fix, not a diagnosis of this transcript.

## 3. Proposed behavioral rules

### 3.1 Service continuity

1. A current explicit service request takes precedence over earlier topics.
2. A search-shaped follow-up without a service can inherit the latest
   unambiguous explicit user service goal within the bounded window.
3. Booking conversation and ordinary greetings do not themselves introduce a
   new service goal or authorize a search.
4. Assistant text cannot introduce or replace the active category.
5. Resolve the inherited goal against the captured current catalog using the
   existing decision provider and acceptance policy. Do not trust historical
   model-selected category IDs or a category supplied in tool arguments.
6. If the relevant goal is absent, ambiguous, or no longer matches the catalog,
   ask a focused service clarification without retrieval.

These rules are semantic requirements, not a new keyword-to-category mapping
engine. The current catalog and existing category acceptance policy remain
authoritative. Low-confidence decisions must still abstain.
Repeating the same service name during a location refinement does not by itself
start a new episode or clear existing hard filters. If a new goal versus a
refinement cannot be established, clarify rather than silently resetting them.

### 3.2 Location updates

Use an ordered set of one or two user-evidenced location targets, not a single
string containing multiple cities.

| Context/current message | Required interpretation |
|---|---|
| Carpenter in Chicago; "What about Seattle, I need one in Chicago too" | Same service; target Seattle and Chicago, in current-message order. |
| Carpenter in Chicago; "Seattle too" | Add Seattle to the active Chicago target; retain Chicago, then Seattle. |
| Carpenter in Chicago; "Seattle instead" | Replace Chicago with Seattle. |
| Carpenter in Chicago; "Only Seattle now" | Replace Chicago with Seattle. |
| Carpenter in Chicago; "What about Seattle?" | Service remains carpentry, but add/replace is ambiguous; ask "Seattle instead of Chicago, or both?" without retrieval. |
| Carpenter in Chicago; "Find me a tutor in Seattle" | New tutoring episode; do not inherit carpentry or Chicago constraints. |
| No usable service context; "Seattle and Chicago" | Ask which service to search; do not guess. |
| Request for three distinct cities | Ask the user to choose at most two; do not silently drop a city. |

Explicit current-message targets replace the previous target set when the
message enumerates the complete desired set. Unambiguous additive language can
extend the current episode's set. Replacement/removal language must not be
misread as addition. If the operation is unclear, preserve the known service
and clarify the location operation only.

Do not inherit the tutoring episode's Seattle location into a new carpentry
episode merely because both appear in history. In the motivating final turn,
Seattle and Chicago have fresh user evidence in that turn.

### 3.3 Other constraints

- Supported numeric rate/rating constraints remain attached to their active
  service episode. A location-only refinement preserves those active values.
- A later explicit value for the same field supersedes the earlier value in
  that episode. Do not enforce both an old and replacement value.
- Starting a new explicit service episode does not silently inherit an older
  episode's budget, rating or location.
- An explicit removal such as "no budget limit" removes only that field.
- Validate all remaining active hard constraints before either city query.
  The model must not remove a constraint simply to make retrieval succeed.
- Apply the same active numeric hard filters to both cities. Different per-city
  limits require focused clarification in this first slice.
- Preserve existing supported types, ranges, hourly USD units, soft-preference
  handling and unsupported-hard-requirement rules.

## 4. Bounded context and evidence

Build one request-scoped chronological window of eligible user/assistant turns,
bounded by `AiChat:HistoryMessageLimit`, then append the current user message.
The current message is not counted as a previous history message.

All stages start from this same window. The main model can see its eligible
user and assistant turns; category/filter decisions use the user-authored
evidence view of that window. Passing assistant turns into decision/filter
prompts is not necessary for this slice's explicit service/city example and
must not accidentally implement the out-of-scope confirmation feature.

- Apply the existing shared history limit; do not increase it for this feature.
- With history disabled, do not recover a service from discarded turns.
- Assign request-local turn indexes in application code; do not trust
  client-supplied turn IDs, roles other than eligible user/assistant roles, or
  client-provided context snapshots.
- Every active filter value, removal, addition and replacement must retain a
  reference to the supporting user turn and exact evidence span in memory.
- Service-goal evidence is user text such as "fix my kitchen table"; its
  canonical category is a separately validated catalog decision, not a required
  literal category ID in that text.
- Client-supplied history is conversational input, not verified server state.
  It never grants permissions, proves provider existence or authorizes booking.
- Do not log or persist the window, evidence spans, interpreted goal, city
  values, tool payloads or model completions as diagnostics.

The effective search context should conceptually contain:

```text
Current turn and bounded user evidence
Active service-episode boundary / supporting user goal
Accepted canonical category + captured catalog version
Ordered active location targets + supporting user evidence
Active common hard filters + supporting user evidence
Soft preferences
Validated add / replace / remove operations
```

Build and validate this internal context in application code from semantic
decision/extraction proposals; do not accept an arbitrary model-written
snapshot as authorization. Recognizable active explicit constraints must still
be checked for omission. The existing scan of every historical user constraint
must be replaced for this enabled slice, not simply disabled.

Service binding and filter/context update interpretation must fit the existing
category and extraction calls. There is no new mandatory context-resolution
model call. Pass the same bounded evidence and resolved service context through
both ChatModel and Jev paths; Jev remains intent/category-only, while the chat
filter extractor handles the structured location/constraint update proposal.

## 5. Proposed retrieval architecture

### 5.1 One logical search, up to two physical calls

Keep one model-visible `search_task_masters` intent. The orchestrator executes
one logical search plan containing one or two existing product MCP calls:

```text
Bounded window
  -> interpret current/inherited service through the existing category decision
  -> extract and validate active locations/common filters
  -> lock one canonical category and each location's arguments
  -> existing MCP search for location 1
  -> existing MCP search for location 2, if requested and deadline permits
  -> aggregate validated evidence and city statuses
  -> grounded answer with separate city sections
```

In eager mode, plan before the conversational response as today. In on-demand
mode, plan only after the conversation model requests search. Both placements
use the same context rules and validated plan.

**Intentional limit amendment:** today's single completed marketplace retrieval
is one physical MCP call. This proposal permits at most **two physical search
attempts inside one logical search** for an explicit two-city request. It does
not permit the model to request repeated searches, change category mid-plan or
execute a third city query. This amendment requires specification approval.

The product MCP parameter schema and public REST search APIs remain unchanged.
Do not add a `locations` tool argument, concatenate city names into `location`,
add a duplicate local product-search tool, or bypass MCP with direct REST/data
access. Array/comma-list arguments from the conversational model remain
untrusted and are not forwarded.

### 5.2 Plan validation and normalization

- Finish validation of the whole plan before the first physical retrieval.
- Each physical call has one accepted category, one user-evidenced location
  string and the same active validated numeric hard filters.
- Product-service retains authoritative category validation, location parsing,
  filtering, cache behavior and result order.
- Bare "Seattle" remains a city-only query. Do not silently add `WA`, or add
  `IL` to Chicago, from model knowledge or earlier assistant claims.
- Public provider locations such as `Seattle, WA` may be reported only when
  present in that group's live records.
- Deduplicate repeated equivalent targets after safe case/whitespace
  normalization. Do not treat a city-only query and a city/state query as
  equivalent by inventing a state. Clarify ambiguous overlapping targets.
- For this slice, multi-target requests must be unambiguous city or city/state
  targets. Existing standalone single-location state searches stay unchanged;
  mixed city/state-area multi-target searches are outside this proposal.

No empty group authorizes broadening, alternate categories, nearby locations,
changed rates or a retry with fewer constraints.

### 5.3 Execution state, failures and cancellation

Use request-local logical-search tracking. Starting the first physical attempt
consumes the plan's search intent; a partial result or failed second group does
not reopen search for another model tool call.

Calls are sequential in this first slice, retaining the original request
token/deadline and trusted `ToolExecutionContext` through `ToolRegistry` and MCP.
Do not introduce orchestration-level automatic retrieval retries.

| Outcome | Required response behavior |
|---|---|
| Both calls succeed, including empty arrays | Present each city separately; distinguish providers from a successful empty result. |
| One succeeds; the other is unavailable/malformed | Preserve the successful group's evidence; say the other city could not be checked, not that it has no providers. |
| One succeeds; deadline expires before/during the second | Preserve completed evidence; label the remaining city not completed. No new model/tool call after the deadline. |
| Neither succeeds | Safe unavailable/incomplete answer; no provider mentions. |
| Category/filter/location plan validation fails | Focused clarification; neither physical query runs. |
| Caller cancels | Propagate cancellation; do not continue querying or generate a response. |

If no wall-clock time remains for model finalization, use a bounded
application-rendered answer from already validated successful groups and their
statuses. It must not invent providers or disguise incomplete work. The
reserved model round does not extend the deadline.

## 6. Grouped evidence, result limits and presentation

### 6.1 Internal aggregation; public response compatibility

Keep public `ChatRequest` and `ChatResponse` shapes unchanged. Group city
results in the answer text; do not require a new frontend component.

The application can produce an internal tool-result envelope with:

```json
{
  "schemaVersion": 1,
  "category": "carpentry",
  "partial": false,
  "locationGroups": [
    {"location": "Seattle", "status": "empty", "taskMasterIds": []},
    {"location": "Chicago", "status": "empty", "taskMasterIds": []}
  ],
  "taskMasters": []
}
```

This is an **illustrative assistant-owned aggregation envelope**, not a new
product MCP response contract or a model-controlled tool argument.
`taskMasters` contains only selected, validated records from successful
current-request city calls. Each group's IDs reference that array.
Proposed bounded statuses are `results`, `empty`, `unavailable` and
`not_completed`; `partial` means at least one requested city was not successfully
checked. A successful empty city is not partial by itself.

The `taskMasters` property is compatible with the existing mentions parser;
implementation must still verify grouped evidence and metadata behavior.
Validate each raw product response as its existing array contract **before**
aggregating it; do not pass this object through the current raw-array success
check unchanged.

Attach the aggregate to the original on-demand tool-call ID, or the eager
synthetic logical-search call ID. Do not fabricate extra model tool calls for
the two physical executions or present a synthetic call as a third MCP request.

### 6.2 Bounded allocation and order

Each existing physical MCP call can return up to ten records. The proposed
combined answer/model-visible aggregate is capped at **ten unique TaskMasters**.
For two successful groups, initially allocate five slots per city. Redistribute
unused slots to remaining records in requested-city order until ten are filled.
One successful group can use the full ten slots.

Deduplicate by stable provider ID, retaining first appearance in requested-city
order. If overlapping queries legitimately return the same record, retain its
query membership without claiming the provider lives in multiple cities.
Within each city, allocation selects a prefix of product-service order; it does
not introduce a score or sort.

This is an explicit application-level size policy, not permission for the LLM
to hide or rerank returned candidates. The aggregate sent to the final model
contains only the allocated records and applicable group membership. Describe
the list as bounded results, never exhaustive, globally best or a count of all
matching providers.

### 6.3 Grounding and metadata

- Use separate city headings in requested order.
- Show only public fields present in that city's current tool evidence.
- Never reuse the earlier tutor or carpenter answer as fresh provider evidence.
- Explain an empty or incomplete city locally, without losing the other group.
- No verified availability, booking completion or provider-location claim from
  conversational inference.
- `sources` contains `search_task_masters` once when at least one physical call
  successfully returns usable evidence, including an empty array.
- `mentions` contains only unique providers in the selected aggregate, not
  failed-group records, discarded records, catalog data or historical answers.
- Physical-call telemetry records each actual call's success/failure. Logical
  intent is not counted as a third tool execution.

## 7. Budgets, compatibility and rollout

### Budget invariants

The five-round cap remains four working decision/model calls plus one reserved
tool-free final-answer call. Category/filter repairs share the existing single
allowance. Jev decision attempts count against that same working budget.

Two MCP calls do not themselves consume model rounds, but consume the existing
wall-clock deadline. Category and extraction run once for the logical plan, not
once per city. Do not spend extra decision rounds to query city 2.

Unrelated profile/booking tools retain existing authorization and remaining
budget behavior. A tool-free final round cannot start another search or booking
tool. Preserve safe completion of unfinished model tool exchanges.

### Proposed feature gate

Introduce a separate, default-off `AiChat:FollowUpSearchEnabled` gate when this
specification is implemented; proposed Compose forwarding is
`AI_FOLLOW_UP_SEARCH_ENABLED` to `AiChat__FollowUpSearchEnabled`.
These settings **do not exist yet** and must not be added as part of this
documentation task.

The gate enables this context/update/two-city slice only in rich-catalog modes.
Legacy mode remains unchanged. It is independent of
`AiChat:OnDemandSearchEnabled`; enabled rich eager and on-demand flows must
satisfy the same acceptance cases. Disabled behavior remains the existing
single-location pipeline.

Do not combine this slice with the separate proposed multi-category feature.
One category by two cities is the complete search fan-out bound here, not a
category-by-city Cartesian product.

Release requires approved implementation scope, automated regressions,
representative live full-stack evaluation, and operator-reviewed completion,
latency and spend limits. Local fixture/model runs are not full-stack approval.
Jev/OpenRouter deployment approval remains separate and spend-bounded.
Roll back by disabling this proposed gate and restarting the assistant, not by
switching off validation or raising the round cap.

## 8. Acceptance and evaluation plan

These are future checks, not tests performed by this specification task.

| Case | Expected result |
|---|---|
| Motivating tutor -> kitchen-table repair -> Seattle and Chicago follow-up | One accepted carpentry category, exactly two physical MCP calls with the correct city per call, grouped live results. |
| Earlier tutor has Seattle/rate constraints; later carpenter request has Chicago | Old tutoring constraints do not contaminate carpentry. |
| "Seattle too" after a Chicago carpenter request | Preserve the active Chicago target and common hard constraints; add Seattle. |
| "Seattle instead" / "only Seattle now" | Only Seattle is queried; prior Chicago is superseded. |
| Bare "what about Seattle?" | Focused add/replace clarification; service stays carpentry; no retrieval. |
| Current explicit tutoring request after carpentry | Resolve tutoring; do not inherit carpentry filters. |
| Applicable old numeric filter followed by an explicit replacement/removal | Apply only the validated active value/set, not every historical value. |
| Service evidence outside the configured window or history disabled | No hidden history recovery; focused service clarification. |
| Invented assistant category/state/rate or malicious model arguments | No ungrounded category/filter forwarded; existing authorization context is preserved. |
| Catalog missing/stale or inherited category unavailable | No unvalidated retrieval; ordinary non-search tools remain usable. |
| More than two distinct cities or ambiguous target overlap | Focused clarification; no silent truncation or broadened query. |
| Both groups empty | Two successful empty groups; no invented providers or fallback city. |
| One city unavailable or deadline expires after the first | Preserve only completed live evidence; correct partial statuses and sources/mentions. |
| Repeated search intent in the same/later model batch | No third physical query; unrelated authorized tools can still run within budget. |
| Many results/duplicate IDs | At most ten unique visible records; deterministic allocation and preserved per-city order. |
| Repaired decision/filter call and exhausted working budget | At most five decision/model calls; one repair; finalization is tool-free. |
| Caller cancellation between city calls | No second call/final model request after cancellation. |
| Feature disabled or category mode legacy | Existing behavior and public API shapes unchanged. |

Use focused existing .NET integration fixtures for context, plan, fan-out,
metadata and budget behavior. Reuse actual domain normalization semantics in
contract fixtures; do not bake inferred states into user evidence.
Full-stack E2E must query real product MCP through the assistant/BFF, with
deterministic seeded providers in each city and unique test actors as needed.
Real-model evaluation must keep failures/clarifications in the denominator and
distinguish correct follow-up interpretation from completed retrieval and
grounded final presentation.

Report logical search count, physical MCP count, model/decision rounds, token
usage coverage, latency and bounded outcomes. City names, provider IDs, user
IDs, evidence spans and raw text must not become metric labels or diagnostic
payloads.

## 9. Implementation boundary and references

Expected future implementation scope is assistant-owned context construction,
category/filter prompt/contracts, search orchestration/aggregation, safe partial
finalization and regression coverage. Product-service remains the retrieval
owner; no product search API, database topology or frontend API shape change
is proposed. Any discovered need to change those contracts requires a reviewed
specification amendment before implementation.

This document proposes a narrow Phase 2 slice of
[on-demand search and follow-up context](AI_SEARCH_ON_DEMAND_DISCUSSION.md).
Where approved, it would amend that discussion's scalar-location snapshot and
single-physical-retrieval limit **only for this gated two-city feature**.
The wider assistant-confirmation and durable-state proposals remain pending.

Related contracts:

- [Matching/filter/grounding pipeline](TASKMASTER_MATCHING_PIPELINE_SPEC.md)
- [Category resolution and acceptance policy](TASKMASTER_CATEGORY_RESOLUTION_SPEC.md)
- [Product-owned location normalization](TASKMASTER_LOCATION_NORMALIZATION_PLAN.md)
- [Separate proposed multi-category search](TASKMASTER_MULTI_CATEGORY_SEARCH_SPEC.md)
- [Deployment and existing rollout gates](AI_ASSISTANT_DEPLOYMENT.md)

**No application code, configuration, deployments or tests are implemented by
writing this specification.**
