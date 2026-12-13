# AI assistant live verification scenarios

These files drive `scripts/verify-ai-assistant.ps1`, the live verification run that a completed
`ai-assistant-service` task must pass (see the Definition of Done in `.github/copilot-instructions.md`
and `.github/skills/verify-ai-assistant/SKILL.md`).

> **Read-only during fix loops.** Agents must not edit `scenarios.v1.json` or `log-allowlist.json` to make a
> run pass. Adding, removing or relaxing an expectation requires explicit human approval.

## How a run works

1. Takes a machine-wide lock, rebuilds changed images (`taskmaster.source` label = git tree hash), and starts
   the stack with `docker compose` (OpenRouter overlay by default).
2. **Tier 1 smoke:** readiness of ai-assistant, auth, product and calendar; anonymous chat is rejected (401);
   a fresh account is registered; an authenticated chat succeeds; its `ai.chat.summary` log line is found by
   trace ID; MCP discovery registered every `tier1.expectedTools` entry.
3. **Seeds** are created through the real application + admin-acceptance APIs (never direct database
   writes). Product-service has no TaskMaster delete API, so a seed with the same name, location and
   categories is reused across runs.
4. **Tier 2 scenarios** run for the stack's current `CategoryResolution__Mode`, `repeats` times each, and
   pass when `passes / repeats >= passThreshold`.
5. Logs for the run window are captured for every service and scanned for error-level lines (`fail:`/`crit:`,
   Spring `ERROR`, unhandled exceptions). Any line not matched by the allowlist fails the run.

## Correlation

The harness sends a fresh W3C `traceparent` with every chat request. The assistant writes one metadata-only
`ai.chat.summary` log line per request containing that trace ID, the outcome, rounds, search outcome and each
tool call's name, outcome, argument **keys** (never values) and resolved catalog category. Assertions run against
that line plus the HTTP response, so they stay structural rather than depending on model wording.

## Scenario format (`scenarios.v1.json`)

Unknown properties are rejected so typos never silently disable a check.

| Field | Meaning |
|---|---|
| `defaults` | `repeats`, `passThreshold`, `status`, `outcome`, `maxLatencyMs`, `maxRounds` applied when a scenario omits them |
| `tier1.expectedTools` | MCP/local tools that must be registered |
| `seeds[]` | Fixtures created through service APIs; reference them as `{{seed.<key>.id}}` / `{{seed.<key>.name}}` |
| `scenarios[].modes` | Optional subset of `legacy`, `catalog-llm`, `hybrid`; other modes report `skipped` |
| `scenarios[].request` | `message` plus optional `history[{role, content}]` |
| `scenarios[].regression` | The commit or spec the scenario protects |
| `scenarios[].allowedLogErrors` | Regexes for error lines this scenario is expected to cause |

`expect` fields (all optional):

| Field | Check |
|---|---|
| `status`, `outcome` | HTTP status and summary outcome (`success`/`failure`/`canceled`) |
| `maxLatencyMs` | Wall-clock bound (scaled ×10 for `-Model Ollama`) |
| `maxRounds` | Model rounds used; a reached round limit always fails |
| `toolsCalled[]` | `name` plus optional `outcome` (default `success`), resolved `category`, `argumentKeysInclude`, `argumentKeysExclude` |
| `toolsNotCalled[]` | Tool names that must not run |
| `searchOutcome[]` | Accepted category-first search outcomes (`results`, `needs_clarification`, `no_match`, ...) |
| `minMentions`, `maxMentions` | Number of TaskMaster mentions in the response |
| `mentionsExist` | Every mentioned TaskMaster ID exists in product-service |
| `answerMustContain[]`, `answerMustNotContain[]` | Case-insensitive substrings (placeholders allowed); use sparingly |

## Log allowlist (`log-allowlist.json`)

`patterns[]` entries are `{ "pattern": "<regex>", "service": "<compose service, optional>", "reason": "<why this is benign>" }`.
Every entry needs a reason and human approval.

## Output

`.verification/ai-assistant/<run id>/` (gitignored): `summary.md`, `report.json` (attempts, trace IDs, summaries,
answer excerpts), and `logs/<service>.log`.
