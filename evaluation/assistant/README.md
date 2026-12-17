# AI assistant live verification scenarios

These files drive `scripts/verify-ai-assistant.ps1`, the live verification run that a completed
`ai-assistant-service` task must pass (see the Definition of Done in `.github/copilot-instructions.md`
and `.github/skills/verify-ai-assistant/SKILL.md`).

> **Read-only during fix loops.** Agents must not edit `scenarios.v1.json` or `log-allowlist.json` to make a
> run pass. Adding, removing or relaxing an expectation requires explicit human approval.

## How a run works

1. Takes a machine-wide lock, rebuilds changed images (`taskmaster.source` label = git tree hash), and starts
   an isolated stack with `docker compose` (local Ollama by default).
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

## Reuse a pinned `main` baseline

Start with one configuration: local Ollama (`qwen3.5:9b`), legacy categories, `ChatModel`
as the semantic provider, and eager search. In PowerShell, pin the current remote `main`
once and run the comparison-aware verifier against a separate clean checkout:

```powershell
git fetch origin
$pin = git rev-parse origin/main
$source = Join-Path (Get-Location) '.verification\ai-assistant\pinned-main'
git worktree add --detach $source $pin
$env:JEV_CATEGORY_SEMANTIC_PROVIDER = 'ChatModel'
$env:AI_ON_DEMAND_SEARCH_ENABLED = 'false'
$env:AI_CHAT_HISTORY_MESSAGE_LIMIT = '5'
powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1 -SourceRoot $source -Model Ollama -CategoryMode legacy
```

`-SourceRoot` uses the pinned checkout's services, Compose files and scenarios but
runs the current checkout's verifier and writes the report there. Do not edit the
pinned checkout during a run. Keep the **passing, unfiltered** `report.json` from the
printed run directory and its full SHA as the baseline. You can remove the temporary
checkout with `git worktree remove $source`; subsequent comparisons just read reports
and do not need a `main` checkout, network, or Docker. Keep reports out of Git.

Run the candidate from its checkout with the same environment and flags, omitting
`-SourceRoot`. Do not use `-SkipBuild` or `-Scenario` for either report. A candidate
can be dirty, but the baseline must be clean and match the explicitly supplied
pin. The comparator checks the SHA recorded in the report; use the trusted `main`
SHA from capture, not a SHA copied out of an untrusted report.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1 -Model Ollama -CategoryMode legacy
dotnet run --project scripts\AiAssistantVerificationRunner -- compare $baselineReport $candidateReport $pin
```

Set `$baselineReport` and `$candidateReport` to the two saved `report.json` paths and
`$pin` to the saved SHA. The offline command writes one JSON object. Its exit codes
are separate from the standalone verifier's (unchanged) exit codes:

| Exit | Result | Meaning |
|---|---|---|
| 0 | `pass` | Compatible comparison, with no candidate failures or missing coverage. Mode-specific skips are listed. |
| 1 | `regression` | A previously passing check now fails, or there are new unexpected log lines or occurrences. |
| 1 | `fail` | Candidate still fails standalone verification but no new regression was identified. Existing failures are not passes. |
| 2 | `blocked` | An input report records a verifier block, even if some checks failed before it. If setup failed before writing a report, use the verifier's blocked result; there is no report to compare. |
| 2 | `incomparable` | Incompatible settings, an old or unusable report, or coverage insufficient for a pass. An observed smoke regression can still return 1 and list the coverage it prevented. |

Add `--allow-baseline-failures` after `$pin` only to deliberately track an accepted
existing failure with complete baseline coverage. Scenario outcomes use the recorded
pass threshold, not individual failed attempts; recovered checks are marked `fixed`.
Unexpected logs are matched by service and exact recorded line/context, with counts.
Dynamic log text can therefore appear as a new finding; inspect the original reports.

Compatibility checks include the report version, SHA-256 fingerprints of the loaded
scenario manifest and allowlist text, selected chat model/provider, category mode and
semantic provider, routing, allowlisted chat/Jev settings, CPU-only mode, and run parameters. No
endpoint URLs or credentials are fingerprinted; custom active Jev endpoints are
incomparable. Model names are not immutable provider revisions, and matching reports do
not eliminate model nondeterminism, hardware differences, or external provider drift.

Run the synthetic CLI checks without Docker:
`powershell -ExecutionPolicy Bypass -File scripts\test-ai-assistant-baseline.ps1`.

## Nightly and manual live verification

[`Live assistant verification`](../../.github/workflows/assistant-live-verification.yml)
runs nightly at 07:23 UTC and on `workflow_dispatch`, not on pulls or pushes. It runs
the full API verifier and the [headless browser smoke](../../e2e/README.md#opt-in-live-assistant-smoke)
on one disposable stack. The browser check still runs after an API assertion
failure if the stack was not blocked, and cannot turn a failed API run into a pass.
OpenRouter is not used by this workflow; the existing standalone paid mode and
its spend cap are unchanged.

The workflow targets the standard public `ubuntu-24.04` runner
([4 vCPU, 16 GB RAM](https://docs.github.com/en/actions/reference/runners/github-hosted-runners#standard-github-hosted-runners-for-public-repositories))
and removes the GPU reservation for CPU-only Ollama. The preflight requires
18 GiB of **actual free Docker disk space** for cold images and the model download;
GitHub advertises only 14 GB of SSD capacity, so runners with insufficient free
space fail explicitly at preflight. The isolated Ollama init container must pull
`qwen3.5:9b` successfully before starting the assistant. Cold pulls and CPU
inference are slower than a local GPU run; the combined verification step has a
58-minute limit and the job a 70-minute limit. The wrapper removes its project
and volumes on success or failure; the GitHub-hosted VM is disposable if the job
is forcibly canceled.

CI uploads only the seven-day `assistant-live-safe` JSON artifact when available:
run phase, exit codes, smoke counts, scenario IDs/outcomes/attempt counts,
unexpected-log count, browser stage and chat HTTP status. It does not upload raw
API reports, logs, responses, Playwright artifacts, or authentication state.
On a local `-BrowserSmoke` run the wrapper also writes `safe-report.json` beside
the usual API report once a run directory exists; `-SafeReportPath` can retain
sanitized diagnostics for failures before that point.
