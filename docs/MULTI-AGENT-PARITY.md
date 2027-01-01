# Multi-agent contracts at Rust 0.180.0

Tracking [#149](https://github.com/tryAGI/Codex/issues/149) and [#72](https://github.com/tryAGI/Codex/issues/72).
This is a source inventory and offline test map. It grants no global matrix passes.

The pinned [registry](https://github.com/openai/codex/blob/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/core/src/tools/spec_plan.rs#L1830-L2059)
checks collaboration availability for the turn and model, then selects the tool family.
The [tool definitions](https://github.com/openai/codex/blob/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/core/src/tools/handlers/multi_agents_spec.rs)
are model function calls. Do not derive App Server method names from controller functions.
The SDK host selects the enabled family, applies its policy and binds the original
CodexThreadAgent dispatch to one account, store, root, caller, turn and call ID.

## V1

The namespace is `multi_agent_v1`. The [Rust handlers](https://github.com/openai/codex/tree/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/core/src/tools/handlers/multi_agents)
use thread IDs. See [NamedAgentSpawnTests](../src/tests/tryAGI.Codex.Tests/NamedAgentSpawnTests.cs)
for admitted model calls, denials and activity. An adapter only handles its own tool.

| Function | Arguments and response | Native behavior and boundary |
| --- | --- | --- |
| spawn_agent | message or items, optional fork_context, agent_type, model, reasoning_effort, service_tier → agent_id, nickname | CodexAgentSpawnToolV1 uses an authorized immutable child configuration, atomic initial wake and readback on lost acknowledgement. Supports one text item. Uses named-agent activity. |
| send_input | target, message or items, optional interrupt → submission_id | CodexAgentSendInputToolV1 persists text follow-ups with initiating dispatch provenance. An explicit host adapter handles ordered structured input or interrupt. Acknowledgement confirms submission only. |
| wait_agent | targets, optional timeout_ms → status, timed_out | CodexAgentWaitToolV1 observes final recorded turns. Missing targets return not_found. The SDK clamps positive timeouts to 10,000–3,600,000 ms and defaults to 30,000 ms. |
| close_agent | target → previous_status | CodexAgentCloseToolV1 checks the host grant and graph revision. The atomic storage operation requires a settled subtree. A conflict returns an unsuccessful result. |
| resume_agent | id → status | CodexAgentResumeToolV1 requires the original named identity, active parent, host authorization and current graph revision. It restores the existing edge without spawning or executing. |

Send, wait, close and resume use collabAgentToolCall with sendInput, wait, closeAgent
and resumeAgent respectively. Validate sender, targets, original call and stage on
journal replay. Pre-admission errors have no started activity. A lost write reply
can leave the effect unknown. Inspect the original dispatch before any retry.

## V2

The [Rust V2 handlers](https://github.com/openai/codex/tree/cc8ab2ea5654c15673ca3095fee461c88429a0c3/codex-rs/core/src/tools/handlers/multi_agents_v2)
use a configurable namespace. Bind CodexAgentToolsV2 to the live runtime.
Direct messaging, spawn policy and wait timeout policy are independent host decisions.

| Function | Request | Native outcome |
| --- | --- | --- |
| spawn_agent | task_name, message, optional fork_turns and permitted overrides | task_name and optional nickname |
| send_message | target, message | Queue-only delivery, empty success text |
| followup_task | target, message | Durable follow-up, empty success text |
| wait_agent | optional timeout_ms | Text describing how the wait ended |
| interrupt_agent | target | previous_status for the scoped live target |
| list_agents | optional path_prefix | agents with agent_name and agent_status |

See [runtime tests](../src/tests/tryAGI.Codex.Tests/NamedAgentRuntimeTests.cs)
for sender and ownership fences. NativeRpcProjectsOneSpawnActivityInOrderAndReadsWithoutDispatch
checks V2 activity ordering and replay without redispatch. SQLite runtime tests
require macOS. The V3 stop_agent registration is a separate branch in Rust.

## Remaining verification

The host still owns media resolution, effective exposure, grants and scheduling.
Remaining differences include V1 structured spawn, active subtree shutdown, live
residency, exact Rust status and notification metadata, optional agent model
lookup and end-to-end error equivalence. The initial V1 send receipt omits
unobserved agent states. Never interpret it as a completed child turn.

## Agent message board (#157)

Rust 0.180.0 references at `cc8ab2ea5654c15673ca3095fee461c88429a0c3` include
`agent-message-board-client`, `agent-message-board-host` and `ext/agent-message-board`.
The board stores a shared discussion separately from the per-agent mailbox.

* `CodexAgentBoardOptions.Select` prefers connected boards. Otherwise V2 and either
  the board flag or MCP are required. MCP precedes remote, then memory, then
  persistent local storage. Ephemeral sessions cannot fall back to disk.
* The local host supplies channel rights for an active identity in the account's
  root graph. Read, post, reply, channel creation, metadata editing and managing
  subscriptions are separate grants. A delegated subscription needs management
  rights and enabling it also requires recipient read access.
* `PostAsync` publishes discussion. `AppendAsync` records a silent entry without
  implicit subscriptions or delivery. Mode participates in dispatch replay
  checks, including after restoring SQLite snapshots. Older rows default to
  discussion. Root deletion removes the board. Member removal drops subscriptions
  and dispatch authority while preserving the discussion.
* The in-memory watch binds one turn per actor. Previews are best effort in commit
  order, with read access checked again at delivery. SQLite persists subscriptions
  and posts but does not run an independent notification service.
* Remote calls use a bearer credential and a root-scoped endpoint. Host admission
  checks caller identity and graph revision. Root administration covers create,
  register and delete. Calls support `create_channel`, `list_channels`, `post`,
  `list_threads`, `search_posts`, `read_thread`, `read_post` and `set_subscription`.
  Silent append is unsupported remotely. Requests are bounded at 512 KiB and
  responses at 1 MiB. The notification stream requires readiness and filters
  frames by actor and turn before submitting to the active-turn callback.
* `CodexAgentBoardMcp` binds a scoped catalog per caller, refreshes at step
  boundaries and releases bindings on disposal. Host admission remains required.
  Offline coverage lives in `SqliteAgentStorageTests` and `AgentIdentityTests`.
