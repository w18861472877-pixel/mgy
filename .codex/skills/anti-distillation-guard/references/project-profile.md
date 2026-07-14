# Finance System Profile

## Contents

1. Scope
2. Implemented controls
3. Remaining risks
4. Verification

## 1. Scope

This snapshot describes the v0.5.0 security baseline after the fourth hardening pass on 2026-07-14. Re-run the scanner and confirm source evidence after code changes.

The backend is an ASP.NET Core Minimal API on .NET 10. AI functionality includes non-stream analysis, SSE analysis, slide design, conversations, model configuration, database tools, and subagent dispatch.

## 2. Implemented controls

| Control | Current implementation |
| --- | --- |
| Browser session security | Login sets a random session in an `HttpOnly`, `SameSite=Strict` cookie and a separate readable CSRF cookie. Unsafe cookie-authenticated requests require a matching `X-CSRF-Token`. The login response never exposes the session token to JavaScript. |
| Server-verifiable identity | `backend/SecurityGuard.cs` stores only SHA-256 session-token hashes in `app_session`, derives user, role, modules, and data-scope claims from PostgreSQL, and ignores `X-User` or `X-Role`. Bearer authentication remains available for explicitly provisioned non-browser clients. |
| API authentication | All `/api` routes except `/api/health` and `/api/auth/login` require an active server session. Credentialed CORS is restricted to configured origins. |
| Backend module authorization | Every business API family is mapped to its server-side module permission. `ALL` and the admin role bypass the module filter; frontend menu visibility is no longer the enforcement boundary. |
| Backend data-scope authorization | `DataScopeGuard` resolves trusted database claims into all-data, summary-only, company, site, or unknown policies. Company requests are narrowed server-side, summary-only accounts cannot reach raw detail, unknown policies fail closed, and sources without a verifiable organization dimension return stable `DATA_SCOPE_UNSUPPORTED` errors. |
| Site-filtered outsourcing | The site policy maps `丹阳厂区` to the `丹阳%` warehouse prefix and applies a parameterized predicate to every outsourcing aggregate, exception, and detail query. Production and AI tool paths without a reliable site dimension remain blocked. |
| Scope denial audit | Every rejected scope request records user ID, configured scope, endpoint, method, and a non-sensitive reason code in `data_scope_security_event`; the admin security summary aggregates these events. |
| Password storage and rotation | Passwords use PBKDF2-SHA256 with 210,000 iterations. New, reset, and self-service replacement passwords require at least 12 characters and reject configured known defaults. A password change revokes every active session and requires reauthentication. |
| Model provider key protection | `ModelKeyProtector` encrypts every non-empty `llm_config.api_key` with ASP.NET Core Data Protection. The persistent key ring is stored under the ACL-restricted `C:\ProgramData\FinanceApi\security-keys`, protected by Windows DPAPI, and backed up as a verified archive under `C:\ProgramData\FinanceApi\backups`. Existing plaintext rows migrate at startup, saves write only `enc:v1:` ciphertext, and model calls decrypt only at the provider-call boundary. |
| Secret-safe model administration | Model list/save endpoints return only key-presence masks. Provider test failures return a generic message and log only configuration ID plus exception type, never the provider response or key. |
| Security readiness report | Admin-only `/api/security/readiness` reports plaintext model-key count, known-default password count, cookie/origin transport posture, persistent audit-HMAC status, and DPAPI key-ring status without returning secrets. Local HTTP development correctly remains not ready for untrusted users. |
| Conversation isolation | New conversations store both `owner_user_id` and a data-scope snapshot. List, read, append, and delete paths filter by owner and current scope; admins may inspect their own legacy-scope records. |
| Report isolation | New reports store both `owner_user_id` and a data-scope snapshot. List and delete paths filter by owner and current scope; admins may inspect their own legacy-scope records. |
| AI rate limiting | A per-user token bucket protects `/api/ai` endpoints. Defaults are 30 burst requests and 30 replenished requests per minute, returning `429` and `Retry-After`. |
| AI daily budgets | Inference endpoints increment per-user daily request, input, and output counters. Defaults are 200 requests, 500,000 input characters, and 2,000,000 output bytes; exhausted budgets return stable code `AI_DAILY_BUDGET`. |
| Privacy-conscious risk audit | `AiAbuseGuard` stores HMAC digests rather than raw prompts, plus endpoint, pseudonymous network/client signals, duration, output size, risk score, decision, and reason codes. `Security:AuditHmacKey` is supplied through a persistent machine-level environment setting, so correlation remains stable across service restarts without committing the secret. |
| Shadow-mode detectors | Velocity, query breadth, template sweeps, extraction intent, and automation signals produce `allow`, `observe`, or `shadow_review`. Only an exhausted hard budget blocks requests. |
| Operator visibility | Admin-only `/api/security/ai-summary` reports 24-hour AI requests, blocks, observations, risk values, reason counts, data-scope denials, and current daily usage. |
| Reasoning privacy | Provider reasoning and assembled internal context are not sent to the browser. Only safe status, tool names, insights, and final answer content are streamed. |
| Session revocation | Logout, password reset, and account disabling revoke server sessions. Session lifetime defaults to 12 hours. |

## 3. Remaining risks

### P0 before untrusted multi-user launch

1. Add explicit company/site dimensions or mapping tables to production, payroll, and other currently unscopable sources before re-enabling those endpoints for restricted users. Current behavior is secure fail-closed but intentionally limits functionality.
2. Assign or archive legacy `ai_conversation` and `ai_report` rows whose owner or data-scope snapshot is missing.
3. Rotate the three accounts still using the known demo/default password through the new self-service or administrator reset flow.
4. Terminate TLS at the application or trusted proxy and set `Security:Cookies:Secure=true` outside local HTTP development.

### P1 anti-harvesting and operations

1. Replace the in-memory token bucket with a distributed limiter before running multiple backend instances.
2. Add concurrent-request, actual model-token, model-cost, tool-call, and subagent budgets; current output accounting is response-byte based.
3. Before changing the Windows service account, migrate `Security:AuditHmacKey`, the key-ring ACL, and DPAPI protection to the new identity in one controlled maintenance window.
4. For multi-host production, replace the local Windows-DPAPI key ring with a managed secret store or certificate-protected shared key ring; the current ProgramData archive is a single-host recovery copy and does not make DPAPI keys portable to another machine or identity.
5. Add temporary account/session blocks, device/session administration, key rotation, operator review, and false-positive overrides.
6. Add step-up challenges only after shadow-mode thresholds are calibrated from real traffic.

### P2 attribution

1. Add non-sensitive per-account output fingerprints that never modify financial facts.
2. Maintain a private synthetic evaluation suite for suspected copied behavior.
3. Add a frontend dashboard for risk reasons, challenges, blocks, overrides, false positives, and model cost.

## 4. Verification

Run the static scanner:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File '.\.codex\skills\anti-distillation-guard\scripts\scan-ai-surface.ps1' -ProjectRoot '.'
```

Run the project smoke tests after starting the backend and frontend:

```powershell
& 'C:\Users\Administrator\.workbuddy\binaries\node\versions\22.22.2\node.exe' '.\tests\run-smoke-tests.mjs'
```

Verify after every security change:

- Forged `X-User` and `X-Role` requests return `401`.
- The login response contains no session token; the session cookie is `HttpOnly`.
- Cookie-authenticated writes without a valid CSRF token return `403/CSRF_INVALID`.
- Server-side module permissions reject hidden or forged frontend navigation.
- Summary-only accounts cannot read raw detail; company/site accounts cannot request another organization or an unscopable source.
- An `all` company request from a company-scoped account produces the same totals as an administrator explicitly selecting that company.
- Site-filtered outsourcing returns a strict subset of administrator-visible rows, while unscopable production and AI paths fail closed.
- Users cannot list, read, append to, or delete another user's conversation or report.
- `/api/ai/stream` exposes no provider reasoning or internal context.
- AI rate and daily-budget thresholds return `429` with stable error codes.
- AI audit tables contain no raw prompts, session tokens, model API keys, passwords, or chain-of-thought.
- Every non-empty `llm_config.api_key` starts with `enc:v1:` and `/api/llm` never returns the submitted key.
- `/api/security/readiness` reports zero plaintext model keys and identifies known-default password accounts without disclosing usernames or hashes.
- Password policy rejects known defaults, and successful password changes revoke existing sessions.
- Disconnected streams cancel tool loops and subagents.
