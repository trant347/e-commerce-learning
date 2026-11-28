# AI Search Follow-Up Service and Location Specification

> Status: **Proposed, not implemented; specification review required**
>
> Created: 2026-11-08. Scope narrowed: 2026-11-08.
>
> This replaces the earlier two-city proposal. The user clarified that the
> follow-up should search the newly requested city only, without repeating the
> previous city's search. No implementation or release approval is implied.

## 1. Intent and scope

Keep the latest user-requested service when the user asks about another
location without repeating the service name. Perform **one new search for one
location**. If the location request is ambiguous, clarify the location rather
than asking which marketplace service is needed.

The motivating exchange, with provider details omitted, is:

```text
User: Find me a tutor living in Seattle.
Assistant: [Tutor response and booking conversation.]
User: Could you find me someone to fix my kitchen table, I live in Chicago.
Assistant: [Carpenter search response.]
User: What about Seattle, I need to find one in Seattle too.
```

Expected behavior: resolve the inherited service as carpentry/table repair,
search **Seattle only**, and answer with fresh Seattle results. Chicago was
already searched in the earlier turn; this request does not refresh Chicago
or request a combined comparison.

Here, "too" means an additional search in the newly named city, not a location
set that must be queried together. Prior Chicago results remain part of the
conversation, but are not current-request search evidence.

### Requirements

- Inherit the latest unambiguous user-authored service goal within the bounded
  history when the current message is a location-only search follow-up.
- A new explicit service request takes precedence over earlier topics:
  kitchen-table repair supersedes tutoring.
- Treat a clearly named new city as the single target for the current search.
- Supersede the previous location for this request; do not enforce Chicago and
  Seattle simultaneously or infer a Chicago refresh.
- Preserve applicable user-evidenced hard filters for the same service episode.
- When the service is known but the target is unclear, ask a location-specific
  question without retrieving providers.
- Preserve category/filter validation, current-result grounding, product-service
  order, existing authentication and the five-round shared budget/deadline.

### Explicitly out of scope

- Multi-city retrieval, searching both cities in one request, grouped city
  results, cross-city comparison or refreshing the previous city's results.
- New location arrays, retrieval fan-out, allocation across groups or special
  partial multi-city responses.
- Multiple categories, radius/nearby search or broader fallback searches.
- Fixing bare "yes," candidate confirmations, booking creation or payments.
- Durable conversation state, historical candidate verification or treating
  assistant replies as authoritative search evidence.
- A general numeric-filter replacement/removal feature, arbitrary compound
  constraint editing, or fixing every existing filter-extraction problem.
- Increasing history, round or repair allowances; changing public APIs,
  product search contracts, frontend presentation or deployment approvals.

## 2. Current behavior and evidence limits

The transcript is a user-reported observation, not an automated reproduction.
The exact generic service clarification is used for more than one
category/orchestration outcome; the transcript alone does not identify the
actual model decision. Provider claims in the transcript were not independently
verified by this specification task.

Relevant implementation:

| Area | Current behavior |
|---|---|
| Frontend chat overlay | Sends the current message and at most the configured number of previous messages, excluding the welcome message. |
| `AiAssistantService` | Main model sees user/assistant history; category/filter calls receive user-authored history. Backend decision history is built separately from the main model's bounded window. |
| `CategoryDecisionService` | Uses ChatModel or Jev to decide intent and one accepted category against the captured catalog. It has no explicit active-service continuity contract. |
| `SearchFilterExtractionService` | Supports scalar `location`, `minRate`, `maxRate`, `minRating`; scans supplied user history without service-episode/location-supersession semantics. |
| `SearchOrchestrator` | Runs category decision, filter extraction/validation, then one locked product MCP retrieval. |
| Product MCP/search | Accepts one location and returns an array of at most ten records; product-service owns category/location validation, filtering and cache semantics. |

The kitchen-table request is only two prior messages back in the example, so a
five-message history window should retain it. Having that text available does
not guarantee that a separate decision call binds the current follow-up to it.
This proposal targets that interpretation/binding gap; it does not presume
that increasing history is necessary.

The shared cap remains **five**: four working decision/model rounds plus one
reserved tool-free final answer. The
[recorded ten-round experiment](AI_SEARCH_ON_DEMAND_DISCUSSION.md#ten-round-retest-2026-11-08)
did not improve constrained on-demand completion; incomplete requests returned
filter clarification with spare rounds. That experiment is not a diagnosis of
this transcript and does not justify a larger cap.

## 3. Required follow-up behavior

| Context/current message | Expected behavior |
|---|---|
| Carpenter in Chicago; "What about Seattle, I need one in Seattle too" | Carpentry, Seattle only; one new search. |
| Carpenter in Chicago; "Seattle too" | Carpentry, Seattle only; do not repeat Chicago. |
| Carpenter in Chicago; "What about Seattle?" | Carpentry, Seattle only when this clearly requests providers there. |
| Carpenter in Chicago; "Seattle instead" / "only Seattle now" | Carpentry, Seattle only. |
| Carpenter in Chicago; contradictory or unclear Seattle/Chicago wording | Keep the service; ask which single city to search next. |
| Carpenter in Chicago; explicit request for both cities | Explain that this slice searches one city per request and ask which city to search first; no fan-out. |
| Carpenter in Chicago; "Find a tutor in Seattle" | New tutoring topic; no inherited carpentry/Chicago constraints. |
| No usable service context; "What about Seattle?" | Focused service clarification; do not guess a category. |
| Known carpentry context; "What about there?" with no user-evidenced city | Focused location clarification; do not invent a city from assistant text. |

A suitable clarification for the originally reported contradictory wording is:

> "Should I look for another carpenter in Seattle or Chicago?"

It must not reset to "Which single marketplace service would you like to find?"
when the current catalog decision has accepted the inherited carpentry goal.
If the category itself is genuinely unresolved or low-confidence, existing
service clarification/abstention still applies.

Merely repeating a service name during a refinement does not reset its
applicable hard filters. A clear change of service topic separates the new
episode from old locations, rates, ratings and unsupported requirements.
If episode binding or an applicable mandatory constraint is unclear, ask the
relevant focused clarification rather than dropping it to make search succeed.

Only location supersession is introduced here. Numeric filter handling retains
its existing supported types, ranges, evidence, hourly USD units and
hard-versus-soft rules; general numeric editing remains separate work.

## 4. Bounded context and trusted interpretation

Use one request-scoped chronological history window bounded by
`AiChat:HistoryMessageLimit`, plus the current user message. The current message
is not one of the previous history messages. Reuse the existing configured
limit; do not fetch discarded history or introduce durable state.

The main model retains user/assistant context. Category and filter decisions
use the user-evidence view of that same window, rather than a separate unbounded
history scan. Passing assistant replies to those decision/filter calls is not
a requirement of this narrowed slice; their omission is not proof that the
main conversational model has forgotten its preceding answer.

Conceptually, the application assembles an internal context containing:

```text
Current user message and bounded user evidence
Latest applicable user-authored service goal / episode boundary
Current-catalog category decision
One current target location, with user evidence
Applicable existing hard filters and soft preferences for that service
Superseded earlier location, excluded from this request's constraints
```

Rules:

- Interpret the service semantically through the existing category provider and
  acceptance policy, not a new keyword mapping or an assistant-written category.
- Resolve the goal against the captured current catalog; never trust historical
  category IDs or model-supplied tool arguments.
- Every forwarded hard filter retains supporting user-turn evidence in memory.
  The new target must come from user-authored text.
- An explicit new location supersedes the older same-episode location for the
  current request only; it does not retroactively change earlier results.
- Validate preserved active constraints for omission, but do not require an
  explicitly superseded location or an unrelated episode's constraints to
  remain in the current query.
- Do not simply disable the existing hard-filter preservation checks or accept
  an arbitrary model-generated active-state snapshot.
- Client-supplied history remains untrusted conversation input: it cannot
  authorize mutations, prove provider facts or grant tool permissions.
- Keep prompts, history, evidence, interpreted goals, locations, arguments,
  results and completions out of assistant diagnostics and metric labels.

Service binding and location interpretation must fit the existing category and
filter calls. Do not add a mandatory extra context-resolution model round.
The same semantic requirements apply to ChatModel and Jev category paths; Jev
remains intent/category-only.

## 5. Retrieval, answers and compatibility

Retain the existing pipeline:

```text
Current message + bounded relevant user context
  -> resolve current/inherited service against the captured catalog
  -> extract and validate one current location and applicable hard filters
  -> lock arguments
  -> one existing product MCP search
  -> grounded answer for that location
```

Eager and on-demand placements are unchanged. In eager mode this pipeline
precedes conversation; in on-demand mode it runs only when the conversational
model requests search. Both use the same follow-up interpretation.

- Keep the existing one-marketplace-retrieval-per-request limit, tool identity,
  trusted `ToolExecutionContext`, MCP path and tool-call/result IDs.
- No automatic second query for Chicago, repeated search, broader city or
  relaxed filters when Seattle is empty.
- Keep scalar `location`. Do not add `locations`, concatenate city names,
  create a duplicate local product tool or bypass MCP.
- Bare "Seattle" stays a city-only query. Do not infer `WA`, or attach `IL` to
  Chicago, from model knowledge or previous assistant replies.
- Product-service keeps authoritative location/category normalization and
  filtering. Public provider locations may be reported only from live records.
- Keep the existing array response, at-most-ten results and product order.
  No aggregation envelope, grouped-results parser or new allocation policy.
- Answer using fresh Seattle evidence only. Do not restate or compare
  historical Chicago provider facts as newly verified information.
- Preserve existing empty/unavailable/timeout and caller-cancellation behavior.
  Clarification occurs before retrieval when the required context is unresolved.
- `sources` and `mentions` derive only from tools executed for the current
  request; historical providers are not inserted into current metadata.
- Public `ChatRequest`, `ChatResponse` and frontend behavior remain unchanged.

## 6. Budget and proposed rollout boundary

Keep four shared working rounds plus one reserved tool-free final-answer round,
the single shared repair allowance, current timeouts and the original request
deadline. A final-answer round cannot execute search or booking tools.

When implemented after approval, gate this narrow behavior independently and
default it off; the previously proposed `AiChat:FollowUpSearchEnabled` remains
a proposed name, not an existing setting. No configuration is added by this
documentation task. Disabled and legacy behavior remain unchanged.

The feature must work in enabled rich-catalog eager and on-demand paths without
changing `AiChat:OnDemandSearchEnabled` or Jev/model release approvals.
Approval requires focused automated regressions and representative real-service
evaluation of continuity, location selection, preserved filters and grounding.
Keep incomplete/clarification outcomes in the denominator; do not weaken
validation or increase rounds to make the evaluation pass.

## 7. Acceptance cases and future implementation boundary

These are future checks, not tests implemented or executed by writing this spec.

| Case | Expected result |
|---|---|
| Corrected tutor -> carpenter in Chicago -> Seattle follow-up | Accepted carpentry category; exactly one Seattle MCP query; no Chicago query or tutoring contamination. |
| Original contradictory city wording | Location-specific clarification with known service retained; no retrieval. |
| Single clearly named new city, including "too" | New city only; unchanged physical-query bound. |
| Explicit request for both cities | Ask which single city to search first; no grouped answer or multi-city calls. |
| Same-service location refinement with existing valid rate/rating requirements | New location and preserved applicable numeric filters; old location not simultaneously enforced. |
| Explicit change to a different service | No inherited prior-service constraints; normal category validation. |
| Service goal outside the configured window / history disabled | Focused service clarification; no hidden context recovery. |
| Known service but missing/ambiguous target location | Focused location clarification; no invented city or fallback service reset. |
| Assistant/model invents category, state or filters | No ungrounded arguments forwarded. |
| Catalog unavailable, empty results, tool failure or caller cancellation | Existing safe behavior and authorization/metadata boundaries preserved. |
| Repeated search calls or working-budget exhaustion | No second retrieval; at most five decision/model rounds; finalization tool-free. |
| Feature disabled or legacy mode | Existing behavior, contracts and response shapes unchanged. |

Expected future changes are limited to assistant-owned bounded context,
service-episode/location binding, category/filter prompts/internal contracts,
focused clarification and existing regression fixtures. No retrieval fan-out,
partial-group finalizer, result aggregation, product API, database or frontend
changes are required by this proposal.

Related contracts:

- [On-demand search and wider Phase 2 discussion](AI_SEARCH_ON_DEMAND_DISCUSSION.md)
- [Matching/filter/grounding pipeline](TASKMASTER_MATCHING_PIPELINE_SPEC.md)
- [Category acceptance policy](TASKMASTER_CATEGORY_RESOLUTION_SPEC.md)
- [Product-owned location normalization](<TASKMASTER_LOCATION_NORMALIZATION_PLAN (Completed).md>)
- [Deployment and existing gates](AI_ASSISTANT_DEPLOYMENT.md)

**Documentation only: no application code, configuration, deployments or tests
are implemented by this specification update.**
