---
name: anti-distillation-guard
description: Audit and harden AI-backed systems against black-box model distillation, systematic output harvesting, prompt extraction, credential sharing, and capability cloning. Use when reviewing or implementing authentication, rate limits, abuse telemetry, risk scoring, response controls, canary or fingerprinting strategies, incident response, and public-launch readiness for an LLM application, especially this finance analysis system's ASP.NET Core backend.
---

# Anti-Distillation Guard

## Goal

Raise the cost of systematic capability extraction while preserving accurate, useful responses for legitimate users. Treat anti-distillation as layered abuse prevention, not as a prompt-only guarantee.

Never claim complete prevention. Never intentionally corrupt facts, financial figures, calculations, or recommendations. Never place secrets in system prompts or rely on prompt secrecy as a security boundary.

This Skill is an audit and implementation workflow, not a resident runtime control. Its presence in a repository does not mean it is "running"; report runtime protection only when the corresponding application, edge, identity, telemetry, and enforcement controls are deployed and verified.

## Workflow

### 1. Establish scope

Identify the protected AI endpoints, intended users, deployment boundary, identity provider, tenant model, data sensitivity, expected request volume, and acceptable false-positive rate.

Classify the deployment profile before assigning priorities:

- `internal-trusted`: a small, known team; prioritize accidental duplicate submission, credential hygiene, auditability, and low operational overhead.
- `internal-broad`: a larger workforce or contractors; add enforceable quotas, stronger session/device controls, and calibrated risk response.
- `untrusted`: customers, partners, or public access; all P0 release gates and hard token/cost/tool budgets are mandatory.

Classify the suspected behavior before choosing controls:

- Systematic output harvesting or benchmark sweeping
- Prompt, policy, rubric, tool-schema, or hidden-context extraction
- Credential sharing or account resale
- High-concurrency automation and scraping
- Business-data exfiltration disguised as model extraction

Do not label ordinary heavy use as distillation without supporting signals.

### 2. Inventory the attack surface

Run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/scan-ai-surface.ps1 -ProjectRoot <project>` for a read-only first pass. Confirm every finding in source before reporting it.

Interpret scanner output by category:

- `releaseBlockers`: structural evidence of a missing P0 trust boundary.
- `findings`: indicators that need source review; they are not confirmed vulnerabilities.
- `inventory`: endpoints, tools, and sensitive surfaces that need coverage, not defects.
- `passes`: static evidence that expected controls are present.

Do not use the raw finding count as a security score and do not report inventory entries as vulnerabilities.

Map this flow for each endpoint:

`caller -> authentication -> authorization -> quota -> risk decision -> prompt/context assembly -> model/tool call -> output filter -> audit event`

Record streaming endpoints, conversation/history endpoints, model configuration endpoints, tool calls, data retrieval paths, and any client-visible reasoning or internal context.

For this repository, read `references/project-profile.md`. Refresh its evidence if the code has changed.

### 3. Fix trust-boundary blockers first

Require server-verifiable identity on every AI, conversation, report, configuration, and monitoring endpoint. Never trust a username, role, tenant, or entitlement asserted only by a client-controlled header.

Before adding behavioral detection, require:

1. Password hashing or external identity; signed server sessions or validated JWTs
2. Per-record ownership and tenant filters for conversations, messages, reports, and data tools
3. Explicit CORS origins and production HTTPS
4. Server-side API-key and secret protection
5. Per-principal quotas, concurrency caps, and cost budgets

Treat a missing item above as a release blocker for untrusted external access.

### 4. Add privacy-conscious telemetry

Instrument request, model, tool, and decision events before enforcing complex rules. Prefer keyed hashes, coarse network data, and derived features over raw prompts or full IP addresses. Define retention and access controls.

Capture enough data to calculate velocity, breadth, prompt-template similarity, automation timing, extraction intent, account sharing, token cost, tool breadth, and repeated denied actions. See `references/control-catalog.md` for the event fields and scoring model.

Exclude secrets and chain-of-thought from logs. Do not expose raw model reasoning to clients; stream only user-facing status, tool names that are safe to reveal, and final answer content.

### 5. Score risk with multiple signals

Use a weighted score as decision support, not proof. Establish a legitimate-usage baseline before enabling blocks. Require at least two independent signal families for an automatic hard block unless the request violates an explicit security rule.

Apply the default bands from `references/control-catalog.md`, then tune thresholds from observed data. Keep reason codes for every decision.

### 6. Apply proportionate controls

Apply controls in this order where practical:

1. Allow and observe
2. Reduce burst rate or concurrency
3. Enforce daily token, tool-call, and cost budgets
4. Require reauthentication or an interactive challenge
5. Restrict high-value tools, bulk exports, long context, or detailed internals
6. Temporarily block and queue for review
7. Revoke credentials only with documented evidence and an appeal path

Return stable error codes and retry guidance. Do not silently return lower-quality or false answers.

Use canaries or fingerprints only when they cannot change business facts. Prefer signed server logs, per-account presentation variants, synthetic evaluation records, and non-sensitive formatting fingerprints. Obtain legal and privacy review before covert tracking.

### 7. Verify against realistic abuse patterns

Test at least:

- Burst harvesting across many unrelated topics
- Slow-and-low systematic coverage
- Template mutations that ask equivalent questions
- Direct and indirect prompt-extraction attempts
- Parallel sessions using one account
- Conversation-ID substitution and cross-user access
- Token-budget, concurrency, retry, and SSE disconnect behavior
- False positives from legitimate analysts and scheduled reports

Verify enforcement at the server boundary. A disabled frontend button is not a control.

### 8. Roll out safely

Deploy new detectors in shadow mode first. Compare decisions with known legitimate traffic, then enable throttling before blocking. Provide dashboards for request volume, token cost, risk reasons, challenges, blocks, overrides, and false positives.

Document incident steps: preserve minimal evidence, rotate affected credentials, contain abusive accounts, review related access, notify owners, and tune the rule that fired.

## Required output

When auditing, produce:

1. Scope and assumptions
2. Threat model and endpoint inventory
3. Findings with source evidence and severity
4. P0/P1/P2 remediation backlog
5. Data model and enforcement points
6. Tests and measurable acceptance criteria
7. Shadow-mode and rollback plan

When implementing, make the smallest coherent change, preserve unrelated work, add tests, and distinguish completed controls from recommendations. Do not describe a SKILL or system prompt as sufficient protection by itself.

## Resources

- `references/control-catalog.md`: control requirements, risk score, telemetry fields, and acceptance tests
- `references/project-profile.md`: repository-specific evidence and recommended order of work
- `scripts/scan-ai-surface.ps1`: read-only static scanner for common AI security gaps
