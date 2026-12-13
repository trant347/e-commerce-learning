---
name: verify-ai-assistant
description: Live verification loop for ai-assistant-service. Use before declaring done any completed task that changes ai-assistant-service, the product/calendar MCP tools it consumes, their contracts, or the assistant's Compose configuration. Runs the real Docker stack with fresh test accounts, structural scenarios and log scanning, then guides a bounded fix-and-rerun loop.
---

# Verify AI assistant

Unit tests are enough for subtasks. A **completed** task that touches the assistant must also pass live
verification against a disposable Compose stack, because most assistant regressions only appear with a real model,
real MCP tool discovery and real product/calendar data.

## Run

From the repository root (Windows PowerShell 5.1 or PowerShell 7):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1
```

- Default model: local Ollama `qwen3.5:9b` (slow; latency bounds are scaled ×10). This mode never uses OpenRouter or hosted Jev.
- With explicit approval, use `-Model OpenRouter` for a paid run (default `-MaxSpendUsd 0.5`).
- `-CategoryMode legacy|catalog-llm|hybrid` overrides `JEV_CATEGORY_MODE` for this run only.
- While iterating, narrow the run with `-Scenario <id>,<id> -Repeats 1`; the **final** run must be the full default run.
- `-SkipBuild` only when the dedicated verification images already match source.
- Use Docker Compose v2.24.4+. The harness creates its own project, ephemeral loopback ports, credentials, and volumes, and tears it down on exit. Never point the harness or runner at the app stack or publish its verification ports through the app.
- The harness does not read the app `.env`. Explicit `-EnvFile` or process values may supply model settings; never print or commit secrets.
- A machine-wide lock serializes image builds and GPU use; a second run waits (up to `-LockTimeoutMinutes`).

Exit codes: `0` pass · `1` verification failure (fix it) · `2` blocked (environment, lock, key, spend cap) — report the exact reason, do not claim success.

## Read the evidence

Each run writes `.verification\ai-assistant\<run id>\`:

1. `summary.md` — Tier 1 smoke checks, per-scenario pass rates with failure reasons, unexpected log errors, spend.
2. `report.json` — every attempt with its trace ID, HTTP status, latency, answer excerpt, mentions and the
   assistant's `ai.chat.summary` metadata (tools called, argument keys, resolved category, search outcome, rounds).
3. `logs\<service>.log` — `docker logs` for the run window. Search a failing attempt's `traceId` in
   `logs\ai-assistant-service.log` to see what happened around that request.

## Fix loop

1. Run verification. If it passes, you are done: include `summary.md` in your final report.
2. On exit 1, diagnose from the report and logs, form a hypothesis, and fix the **product code** (add or adjust a unit test reproducing it when practical).
3. Rerun the failing scenarios with `-Scenario`, then the full run.
4. Stop after **3 fix attempts** that still fail. Report the remaining failures, what you tried, and your best diagnosis instead of continuing.

A single failed repeat in a scenario that still meets its pass threshold is model noise, not a reason to change code.

## Anti-gaming rules

- `evaluation/assistant/scenarios.v1.json` and `evaluation/assistant/log-allowlist.json` are **read-only during the fix loop**.
  Do not weaken, delete, skip or re-scope scenarios, raise latency bounds, lower thresholds, or allowlist new
  log errors to make a run pass. If you believe an expectation is wrong, stop and ask a human, explaining why;
  change it only after explicit approval.
- Do not change the harness (`scripts/verify-ai-assistant.ps1`, `scripts/AiAssistantVerificationRunner/`) to turn a failure into a pass.
- Do not special-case test accounts, the `Verifier` fixture, or trace IDs in service code.
