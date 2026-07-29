# Finance System Profile

## Contents

1. Scope and operating profile
2. Implemented controls
3. Remaining risks by expansion trigger
4. Verification

## 1. Scope and operating profile

This snapshot describes the v0.8.0 baseline on 2026-07-29. Re-run the scanner and confirm source evidence after security or AI-surface changes.

The current deployment profile is `internal-trusted`: two or three known internal users, one Linux/Nginx/.NET/PostgreSQL cloud instance, plus local Windows development. It is not approved as an untrusted or public service without completing the expansion gates below.

The backend is an ASP.NET Core Minimal API on .NET 10. AI functionality includes non-stream analysis, SSE analysis, slide design, insights, conversations, model configuration, scoped database tools, and subagent dispatch.

The anti-distillation Skill is a review and implementation workflow. Runtime protection comes from the deployed controls listed below; the Skill itself is not a daemon and has no independent running state.

## 2. Implemented controls

| Control | Current implementation |
| --- | --- |
| Server-verifiable identity | `backend/SecurityGuard.cs` validates server sessions, derives user/role/module/data-scope claims from PostgreSQL, and does not trust `X-User` or `X-Role`. |
| Browser session security | Login uses a random `HttpOnly`, `SameSite=Strict` session cookie plus CSRF protection for unsafe cookie-authenticated requests. Logout, password changes, resets, and account disabling revoke sessions. |
| API authorization | All protected `/api` routes require an active identity. Backend module authorization and `DataScopeGuard` enforce permissions and organization scope outside the frontend. Unknown or unscopable restricted data fails closed with stable error codes. |
| Ownership isolation | Conversations and reports record owner and captured data-scope values. Read, append, list, and delete paths enforce the current owner/scope. |
| Model provider key protection | `ModelKeyProtector` encrypts non-empty `llm_config.api_key` values. Model administration returns masks, not submitted keys, and provider failures do not expose secrets. |
| AI rate limit | `/api/ai` uses a per-user token bucket with a default burst and refill rate of 30 requests per minute. Rejections return `429` and retry guidance. |
| AI concurrency limit | Inference endpoints allow at most two active requests per authenticated user on the current backend instance. A third request returns `429`, `Retry-After`, and `AI_CONCURRENCY_LIMITED`; `block_concurrency` and `CONCURRENCY_LIMIT_EXCEEDED` are recorded in the security audit. Slots are released in `finally` after success, failure, or cancellation. |
| Daily usage accounting | Per-user request/input/output counters and stable `AI_DAILY_BUDGET` enforcement exist. For the current small internal deployment, `Security:AiDailyBudget:Mode` is deliberately `disabled`; usage remains visible for review. |
| Privacy-conscious risk audit | `AiAbuseGuard` stores HMAC digests instead of raw prompts, along with endpoint, pseudonymous network/client signals, duration, output size, risk score, decision, and reason codes. |
| Shadow-mode detectors | Velocity, query breadth, template sweeps, extraction intent, and automation signals produce `allow`, `observe`, or `shadow_review`. Concurrency is a deterministic boundary; behavioral scores do not silently corrupt answers. |
| Operator visibility | Admin-only security endpoints report readiness, 24-hour AI activity, blocks, observations, reasons, data-scope denials, configured budget mode, concurrency cap, and current daily usage. |
| Reasoning privacy | Provider reasoning and assembled internal context are not sent to the browser. Only safe status, safe tool names, insights, and final answer content are streamed. |
| Tool and database containment | AI SQL uses a restricted reader role, table/function restrictions, parameterized data-scope predicates, row limits, and fail-closed handling for sources without a reliable organization dimension. |
| Least-privilege operations | The runtime database login, AI reader role, and backup/restore login are separated. Startup readiness checks reject dangerous runtime privileges and report secret/password posture without returning sensitive values. |

## 3. Remaining risks by expansion trigger

These are not immediate blockers for two or three trusted internal users. They become requirements when the named trigger occurs.

### Keep for the current internal deployment

1. Review security summaries and failed-login/AI block events periodically.
2. Keep account membership small, named, and promptly revoked when staff changes.
3. Define and enforce a retention period for AI security and usage events.
4. Confirm readiness reports show no plaintext model keys, known default passwords, or unsafe production cookie/origin settings.

### Required before more employees, contractors, or automated clients

1. Enforce daily model-token, provider-cost, tool-call, and subagent budgets. Current request/input/output accounting is not equivalent to provider billing.
2. Add session/device administration, temporary account blocks, operator review, and false-positive overrides.
3. Calibrate behavioral thresholds from real legitimate traffic before turning shadow findings into automatic blocks.
4. Add organization/tenant dimensions to production, payroll, and any other currently unscopable source before granting restricted users access.

### Required before multiple backend instances

1. Replace the in-memory per-user rate and concurrency counters with a shared/distributed limiter.
2. Version enforcement rules and include the rule version in every security decision.
3. Aggregate model cost and tool activity across all instances.

### P0 before untrusted or public access

1. Enforce hard daily token/cost/tool budgets and progressive throttling, challenge, temporary block, and appeal/review paths.
2. Use production HTTPS and secure cookies at the trusted edge, with explicit origins and tested proxy-header handling.
3. Use a managed secret store or certificate-protected shared key ring appropriate to Linux/multi-host recovery; do not depend on a Windows DPAPI-only operational description.
4. Resolve or archive every legacy conversation/report row missing owner or scope metadata.
5. Complete external abuse, cross-account, credential-sharing, incident-response, and false-positive exercises.

### Low-priority attribution

1. Non-sensitive per-account presentation fingerprints that never change financial facts.
2. A private synthetic evaluation suite for suspected copied behavior.
3. A richer operator dashboard for risk reasons, challenges, overrides, false positives, and model cost.

## 4. Verification

Run the static scanner:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File '.\.codex\skills\anti-distillation-guard\scripts\scan-ai-surface.ps1' -ProjectRoot '.'
```

Run the project smoke tests after starting the backend and frontend:

```powershell
& 'C:\Users\Administrator\.workbuddy\binaries\node\versions\22.22.2\node.exe' '.\tests\run-smoke-tests.mjs'
```

Verify after every relevant security change:

- Forged `X-User` and `X-Role` requests cannot create or elevate an identity.
- The login response exposes no session token; the session cookie is `HttpOnly`.
- Cookie-authenticated writes without a valid CSRF token return `403/CSRF_INVALID`.
- Server-side module and data-scope checks reject hidden navigation, another organization, raw detail for summary-only users, and unscopable restricted sources.
- Users cannot list, read, append to, or delete another user's conversation or report.
- `/api/ai/stream` exposes no provider reasoning, hidden prompt, raw tool argument, or internal context.
- Keep two requests active for one user, submit a third, and expect `429`, `Retry-After`, and `AI_CONCURRENCY_LIMITED`.
- After either active request succeeds, fails, disconnects, or is cancelled, a later request can acquire the released slot.
- AI audit tables contain no raw prompts, session tokens, model API keys, passwords, or chain-of-thought.
- Every non-empty `llm_config.api_key` is encrypted and `/api/llm` never returns the submitted key.
- `/api/security/readiness` reports zero plaintext model keys and zero known-default password accounts before production use.
- For the current `internal-trusted` profile, the security summary reports daily budget mode `disabled`, rate limit 30/minute, and concurrency 2.
- If access expands beyond the current profile, switch daily/token/cost budgets to enforced mode and complete the matching expansion gates before launch.
