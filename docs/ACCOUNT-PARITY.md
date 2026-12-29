# Native account reads and notifications (#87)

The [Rust 0.180.0 account types](https://github.com/openai/codex/blob/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/app-server-protocol/src/protocol/v2/account.rs)
and [method declarations](https://github.com/openai/codex/blob/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/app-server-protocol/src/protocol/common.rs)
are the reference. The five entries below share the existing global inventory.
Their exact upstream test names, C# methods and offline case IDs are in
[global-parity-reviews.json](global-parity-reviews.json). These are source reviews
with C# test evidence. They do not certify Rust execution, host delivery or live billing.

| Method | Rust declaration and payload | Native transition and boundary |
| --- | --- | --- |
| account/read | L1701, GetAccountResponse | Capture selection. Refresh only a managed ChatGPT login when requested. Recheck ownership after refresh. Other account kinds never trigger a quota read. |
| account/rateLimits/read | L1541, GetAccountRateLimitsResponse | Verify account, user and selection epoch after the read. Return the ordinary bucket separately from metered aliases. A reset time or available credits cannot authorize usage. |
| account/usage/read | L1553, GetAccountTokenUsageResponse | Read an authorized host observation and reject a different thread. Keep estimates, native charges and missing amounts separate. |
| account/updated | L2242, AccountUpdatedNotification | Recheck the captured selection before handing auth mode, plan and optional reason to the host. |
| account/rateLimits/updated | L2244, AccountRateLimitsUpdatedNotification | Recheck the observation and requested bucket. Publish one snapshot. The event does not establish ordinary permission or clear other buckets. |

Register [CodexAccountRpc](../src/libs/tryAGI.Codex/CodexAccountRpc.cs) with
[CodexNativeRpcDispatcher](../src/libs/tryAGI.Codex/CodexNativeRpcDispatcher.cs).
The host supplies authoritative selections, usage readers and an owner-aware notification
sink. It must change the epoch on logout or reselection, including a switch back to the
same account. The sink must enforce ownership at dispatch. The facade has no quota cache.

## Evidence and limits

The [global receipt](global-parity-evidence/77e5e55267622156b7ed9926111d3c0992a6285e-native-contracts.json)
covers 15 distinct offline cases across the five entries. The two notification entries
share one case. [CodexQuotaIdentityTests](../src/tests/tryAGI.Codex.Tests/CodexQuotaIdentityTests.cs)
runs separately in [full CI](https://github.com/tryAGI/Codex/actions/runs/52461020805).
It exercises the HTTP adapter with synthetic responses, including a response that
matches only the new login, zero reset credits, unknown units, and opaque banner fields.
The banner keeps its backend keys. Unknown control units and unknown limit reasons
are represented as null in the typed snapshot. The usage endpoint supplies a count only.

The account facade bounds thread IDs and redacts selection
and observation string representations. Do not log the returned account payload.
Arbitrary unknown fields outside supported extension points do not round-trip through
the native projections. Thread usage requests validate the Rust UUID forms before host selection and send a
lowercase hyphenated ID to the host. These reads return null account-wide totals and
daily buckets. A 403 or 404 from the thread billing adapter yields null thread usage
after an ownership recheck. Other failures propagate. Profile and thread reads have
10 and 60 second deadlines respectively. See the
[pinned Rust handler](https://github.com/openai/codex/blob/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/app-server/src/request_processors/account_processor.rs#L1358).
Account authentication and session ownership are covered by #85 and #116.
Realtime inference accounting belongs to #47.
