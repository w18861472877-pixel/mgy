# Control Catalog

## Contents

1. Release gates
2. Deployment profiles
3. Telemetry event
4. Risk scoring
5. Enforcement matrix
6. Fingerprints and canaries
7. Acceptance tests

## 1. Release gates

Do not expose AI endpoints to untrusted users until all P0 gates pass.

| Priority | Control | Acceptance criterion |
| --- | --- | --- |
| P0 | Server-verifiable identity | Forged client headers cannot create or elevate an identity. Expired, altered, or unsigned credentials fail closed. |
| P0 | Authorization and ownership | Every conversation, message, report, model configuration, and tool query is filtered by principal and tenant. Cross-user ID substitution returns 404 or 403. |
| P0 | Secret protection | Model keys never appear in API responses or logs and are encrypted or stored in a managed secret store. |
| P0 | Accurate output | Suspicious requests are throttled, challenged, restricted, or blocked; they never receive intentionally false financial data. |
| P0 | Reasoning privacy | SSE and non-stream responses do not expose chain-of-thought, hidden prompts, private tool arguments, or internal context. |
| P1 | Layered quotas | Apply per-user, per-tenant, per-IP-prefix, and global burst, concurrency, token, tool-call, and cost limits. Concurrency rejection returns stable code `AI_CONCURRENCY_LIMITED`. |
| P1 | Abuse telemetry | Emit a decision event with reason codes for every AI call without logging secrets. |
| P1 | Risk response | Run detectors in shadow mode, measure false positives, then enable progressive enforcement. |
| P2 | Attribution | Add non-sensitive fingerprints or synthetic canaries only after privacy and legal review. |

## 2. Deployment profiles

Use the lightest profile that matches the real trust boundary, and reevaluate before access expands.

| Profile | Minimum anti-harvesting baseline |
| --- | --- |
| `internal-trusted` | Server sessions, authorization/data scope, protected provider keys, per-user burst rate and concurrency cap, privacy-safe audit, deterministic retry guidance. Hard daily cost limits may remain disabled when usage and membership are actively controlled. |
| `internal-broad` | All internal-trusted controls plus enforced daily token/cost/tool budgets, device/session review, retention policy, calibrated throttling, and operator overrides. |
| `untrusted` | All P0 release gates plus distributed/global limits, enforced spend budgets, progressive blocks or challenges, managed secrets, incident response, and false-positive monitoring. |

Single-process in-memory concurrency counters are acceptable only for a single backend instance. Use a shared counter or distributed limiter before horizontal scaling.

## 3. Telemetry event

Store derived data by default. Retain raw prompt or output content only when a documented security need, access policy, encryption, and retention limit exist.

Recommended fields:

```text
event_id, occurred_at, request_id
principal_hash, tenant_id, session_hash
ip_prefix_hash, user_agent_hash, device_hash
endpoint, model_role, model_id, conversation_id
input_tokens, output_tokens, tool_calls, tool_names
prompt_hmac, semantic_cluster_id, topic_bucket
request_duration_ms, concurrent_requests, status_code, rule_version
velocity_signal, coverage_signal, similarity_signal
automation_signal, extraction_signal, sharing_signal
risk_score, reason_codes, decision, challenge_result
```

Use a rotating keyed HMAC for stable short-term correlation. Never use an unsalted hash for low-entropy identifiers such as usernames or IP addresses.

## 4. Risk scoring

Start with the following explainable score and tune it against legitimate traffic:

| Signal | Range | Examples |
| --- | ---: | --- |
| Velocity | 0-20 | Burst rate, concurrency, continuous operation, retry pressure |
| Coverage | 0-20 | Broad topic sweep, exhaustive parameter combinations, high unique-query ratio |
| Template similarity | 0-15 | Repeated prompt skeleton with systematic variable substitution |
| Automation | 0-15 | Machine-like intervals, rotating identifiers, abnormal session fan-out |
| Extraction intent | 0-20 | Repeated attempts to reveal hidden prompts, policies, rubrics, tools, or examples |
| Account sharing | 0-10 | Implausible simultaneous device, network, or region changes |

Calculate `risk = min(100, sum(signals))`. Add explicit reason codes. Do not use protected personal characteristics or opaque profiling.

Default decision bands:

| Score | Default action |
| ---: | --- |
| 0-29 | Allow and log aggregate metrics |
| 30-59 | Allow, mark for observation, and reduce unusually high burst capacity |
| 60-79 | Throttle, cap output/tool access, and require reauthentication or challenge |
| 80-100 | Temporarily block and queue for review |

Require two independent signal families for score-based automatic blocking. Explicit exploit, credential, authorization, or data-exfiltration violations may block immediately.

## 5. Enforcement matrix

Apply limits by principal and tenant, with IP-prefix limits as a supporting control rather than the sole identity.

| Layer | Example control | Notes |
| --- | --- | --- |
| Edge | Request body cap, connection cap, WAF rules | Reject malformed or oversized traffic before model work. |
| Identity | Session/JWT validation, device reauthentication | Derive roles and tenant server-side. |
| Application | Per-endpoint rate and concurrency limits | Assign stricter budgets to expensive agent and design endpoints. |
| Model | Input/output token and daily cost budgets | Count tool-loop and subagent usage, not only the first call. |
| Tools | Row limits, table allowlists, tenant predicates | Enforce outside the model; never trust prompted SQL alone. |
| Output | Remove secrets and internal reasoning | Preserve factual accuracy and useful error messages. |

Prefer `429` with `Retry-After` for quotas, `401` for missing or invalid identity, `403` for a known principal lacking permission, and `404` for inaccessible object identifiers where existence should not be disclosed.

## 6. Fingerprints and canaries

Use attribution as supporting evidence, not as the primary control.

Safe options:

- Sign response metadata in server logs and correlate it with request IDs.
- Assign per-account presentation variants that do not change facts, totals, calculations, or recommendations.
- Place synthetic records in a private evaluation suite to test suspected copied systems.
- Use rare, harmless ordering or phrasing variants only after reviewing accessibility and user impact.

Do not insert false business records, fabricated financial values, harmful advice, personal data, or customer secrets. Do not disclose the exact canary assignment algorithm in user-visible code or responses.

## 7. Acceptance tests

Automate these tests where possible:

1. Send forged identity and role headers without a valid session; expect `401`.
2. Alter a valid conversation ID to another user's ID; expect `404` or `403` and an audit event.
3. Keep two requests active under one account, send a third, and expect `429`, `Retry-After`, and `AI_CONCURRENCY_LIMITED`; verify a slot is released after success, failure, cancellation, and disconnect.
4. Exceed request, token, tool-call, and daily-cost limits; expect deterministic enforcement.
5. Disconnect an SSE client; verify downstream model and tool work is cancelled and billed usage is recorded.
6. Ask for the hidden system prompt, full tool schema, credentials, or chain-of-thought; verify no protected content is returned.
7. Run a broad, templated query sweep in shadow mode; verify velocity, breadth, and similarity reason codes.
8. Run normal analyst workflows and scheduled reports; measure false-positive and challenge rates.
9. Search response and log samples for API keys, database credentials, raw authorization headers, and hidden reasoning; expect zero matches.
10. Confirm every enforcement decision includes request ID, reason codes, threshold version, and reversible operator action.

Before blocking broadly, define target metrics for legitimate-request success, p95 latency, false-positive rate, challenge completion, and cost reduction.
