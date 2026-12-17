# DDCLI MCP (experimental, post-RC1)

The interactive console remains the default:

```powershell
python -u P:\Vault\DD2AgentHost\host.py
```

The opt-in MCP transport is:

```powershell
python -u P:\Vault\DD2AgentHost\host.py --mcp
```

It uses the **same bridge-native JSON commands** and the same `\\.\pipe\dd2-agent` connection. No C# changes, save-file access, hidden engine observations, network listener, or extra controller process. **Note:** RC1 bridge currently rejects `state` in `inn` with `no stable decision boundary is available`. Use `ddcli_snapshot` for the last emitted READY and avoid treating it as a fresh query. The `implemented: false` field in that READY originates from `BuildInnReadyMessage` and does not imply the listed actions are unimplemented.

## Requirements

- Windows with the Darkest Dungeon II bridge running.
- Python **3.11+**.
- MCP Python SDK **2.x**: `python -m pip install "mcp>=2,<3"`.
- The same Windows user/SID permissions required by the existing DDCLI Named Pipe.
- Both `host.py` **and** `ddcli_mcp.py` in the deployed host directory.

MCP stdout contains protocol traffic only. Unlike the interactive CLI, MCP mode does **not** create a transcript in the user's Documents folder; use the agent's own run notes or MCP client logs. Do not start a second host process while another controls the bridge.

## Codex CLI setup

After deploying the updated host files:

```powershell
codex mcp add ddcli -- python -u "P:\Vault\DD2AgentHost\host.py" --mcp
codex mcp list
```

Restart Codex and check `/mcp`. Codex will launch the server process over stdio; the agent calls MCP tools rather than typing into a terminal.

Equivalent `config.toml` entry:

```toml
[mcp_servers.ddcli]
command = "python"
args = ["-u", "P:\\Vault\\DD2AgentHost\\host.py", "--mcp"]
startup_timeout_sec = 20
tool_timeout_sec = 60
```

If the current Codex environment restricts access to the Windows Named Pipe, MCP does **not** bypass that restriction: diagnose the MCP server process permissions separately. Do not loosen DD2Bridge ACLs without review.

## Tools

- `ddcli_status()` — process connection status, last observed frontend, bridge version and latest message cursor. Connects on first use and reports errors if the pipe is inaccessible.
- `ddcli_state()` — sends the bridge-native `state` command. When the bridge rejects a refresh (for example, the game is transitioning or a modal screen has not been supported), the result explicitly reports `refresh_succeeded: false`, the error, and `frontend_state_source: last_observed`.
- `ddcli_command(action, arguments={})` — sends `{"type":"command","action":"..."}` with the provided action arguments directly to the existing bridge. This is **not** the human CLI's text alias parser. For combat, the bridge accepts **`action="skill"`** and `arguments={"performer_guid":<current_actor_guid>,"skill_id":"<skill_id>","target_guid":<one of targets>}`. Combat `available_actions` currently lists the skill and eligible targets, **not** the command envelope; see the example below.
- `ddcli_snapshot()` — return the most recent bridge-emitted READY/state snapshot without sending a new command. **Cached, not a live refresh**; use when the bridge does not support `state` in the current frontend.
- `travelogue` while at `inn` is a **read-only journal query**, returning `inn_travelogue_state`. It does **not** change the frontend or require a back action. The MCP adapter keeps the last `inn` READY as the decision snapshot and labels the response `read_only_query: true`. This is distinct from the actual `inn_travelogue` UI decision boundary, whose READY advertises `continue_travelogue` when applicable.
- `ddcli_events(since=0, limit=100)` — retrieve observed bridge messages in sequence order. Cursor paging and a `history_gap` flag expose bounded history.

Each tool call is serialized against the same pipe connection. The bridge continues to validate game actions; no tool bypasses player-visible DDCLI rules. An action waits for a response boundary (READY, state, error or driving status), with a bounded timeout.

## Inn reserve recruitment (v0.0.57)

This is the ordinary reserve-hero screen behind an empty inn chair, **not** bounty-hunter hire. Supported only in Confessions/Expedition and at the normal stable inn decision boundary. READY/state contains a `replacement` object with the four zero-based chair slots, occupant GUIDs, recruitability, the candidates actually offered by the game's replacement roster, and allowed command combinations. A blocked or full party exposes no recruit commands.

| Human CLI | Bridge/MCP action | Arguments |
|---|---|---|
| `replacement` | `replacement` (alias `inn_replacement_state`) | {} |
| `inspect_replacement <guid>` | `inn_replacement_inspect` | {"actor_guid": GUID} |
| `recruit <guid> <slot>` | `inn_replacement_recruit` | {"actor_guid": GUID, "slot": SLOT} |
| `recruit_random <slot>` | `inn_replacement_recruit` | {"actor_guid": 0, "slot": SLOT} |

The query and inspection do not move the frontend and are retry-safe; no back/confirm step is needed. Recruitment is a committing action. It validates the offered candidate/chair again on the game thread and only permits random when the real screen would offer it (>1 candidates). It uses the game's native `AddReplacementActorToParty(guid, 0, slot)` and the selected chair's native spawn/refresh path. A result includes the actually added GUID, slot, roster GUIDs and roster/position confirmation; wait for the following inn READY before proceeding. If READY is missing, do not blindly retry; inspect events, request `ddcli_state` at the stable normal inn and check the party. A failed presentation refresh is not proof recruitment failed.

The bridge does not change saves directly, invent reserve heroes, inspect IDLE/HIRE candidates or remove surviving heroes. Kingdoms and replacement of a living hero are deliberately out of scope.

### Live acceptance checklist (not yet executed)

Use a separate test run or backup outside the research expedition; do not make test recruits in a live agent run.

1. Stable inn with one or more vacant seats and a reserve offer: compare all four slots and candidate GUIDs/classes with the native plus screen. Query repeatedly; the roster must not change.
2. Inspect an offered candidate. Inspect a party/unknown GUID and submit an occupied/out-of-range chair; each invalid command must be rejected without roster changes.
3. Recruit to a non-first vacant seat. Verify the same exact chair, the actual new GUID and position, one added party member, no displaced survivors, and the next READY (then live state). Check the native UI/skills/equipment.
4. Repeat recruitment until full or reserve exhausted. Previously recruited GUIDs and occupied seats must not remain in available actions. Verify no fifth hero can be added.
5. Where two or more candidates exist, test random recruit and verify the actual returned hero was offered; where only one exists, verify random is absent and rejected. Verify bounty-hunter hire remains separate.
6. Restart/reconnect at the inn after recruitment; verify native roster and current snapshot agree, and normal rest, route, mastery and embark remain usable.

## Roadside store recovery (v0.0.58)

At an open ordinary roadside store, `ddcli_state()` now returns the active
store's current items and actions as a canonical `state` snapshot. The
`store_state` query and a purchase also return a complete store snapshot
marked `frontend_state: "store"`; MCP updates the decision cache from this
explicit boundary, not from a legacy unlabelled store event. The text CLI
also sends a live `state` request in the store.

The verified read-only commands `map`, `equipment_state`, `inspect_hero`,
`inn_hire_inspect` and `store_state` do not independently invalidate the latest
decision boundary. Detached observations cannot clear an already stale
snapshot; use a live `state` or the explicit active store snapshot. Purchase
remains non-retryable on uncertain outcomes.

Live regression (RUN-002 blocker): at the roadside store, request `state`,
then read-only queries, then `state` again; confirm the frontend is store and
the action list is fresh. Make a normal purchase only if chosen by the agent;
verify the updated stock/actions and leave without a stale snapshot.

## Command outcome and recovery semantics (post-RC1 experimental)

The v0.0.58 bridge protocol **does not** echo a command ID, and therefore the host **cannot prove** that a later READY or gameplay event was caused by a particular command. In particular a skill may execute but the MCP wait for the next READY can time out. The adapter deliberately does **not** claim exactly-once execution.

`ddcli_command` now returns a structured object even when the **post-send** wait times out or the Named Pipe disconnects:

- `response_kind: "unknown"`, `error.code: "command_outcome_unknown"`, `retry_safe: false`: command may have executed; **never blindly retry**. The tool result includes any messages already received, `start_sequence` and `latest_sequence`.
- `response_kind: "bridge_rejected"`: an explicit bridge error arrived; inspect `error.code`, and correct the command rather than assuming a transport failure.
- `response_kind: "ready_observed"` or `"state_observed"`: the host saw a boundary/state after the write. This is observation, **not a correlated execution ACK**.
- `response_kind: "activity_observed"`: an interruptible activity such as driving has started; this is not a completed action.
- `command_completion_confirmed: false` is intentional until the protocol supports request IDs and correlated terminal results.
- `snapshot_stale: true` means an action was sent after the cached READY/state and no new bridge-emitted READY/current state has refreshed that cache. `ddcli_snapshot` remains historical even when `snapshot_stale: false`; a snapshot cannot promise its information is current at the instant of use.

### Combat example

Given a **fresh** combat READY with `current_actor_guid: 247`, skill `hel_iron_swan` and eligible target `266`:

```json
{"action":"skill","arguments":{"performer_guid":247,"skill_id":"hel_iron_swan","target_guid":266}}
```

The skill name is **not** the `action` value; `use_skill` is also not a supported action. Use the current player-visible actor and allowed target IDs, not the example values above.

### On uncertain execution

1. Do not resubmit the same side-effecting call.
2. Read `ddcli_events(since=<start_sequence>)`, page if `has_more`, and check `history_gap`.
3. Call `ddcli_state()` where supported; compare the fresh result with the cached boundary. `ddcli_snapshot()` alone cannot reconcile a timeout.
4. If observed state/events still cannot establish a safe next action, stop and report an unresolved outcome. A future bridge-side command-ID protocol is required for strict command-result correlation.

A failed pipe **open / initial handshake** may still throw, because no write has been attempted. Invalid local action arguments are rejected before sending. Post-send transport loss, however, is an unknown outcome.

## Test before autonomous play

1. Keep the existing RC1 client and bridge available; update only the Python host files in the deployed directory.
2. Run `python -m unittest test_ddcli_mcp.py` from the deployed host directory.
3. Start Darkest Dungeon II, then start Codex and confirm `ddcli_state` reports the correct menu or expedition state.
4. Call `ddcli_events` and `ddcli_status`, then test a **read-only** command such as `inspect_hero` using an actual available actor GUID.
5. Validate an ordinary game transition only after checking authorization and state handling. Confirm that Codex does not request per-action terminal `write_stdin` approvals.
6. Run several live regression scenarios before merging this PR.

**Unverified in this PR:** live Windows Named Pipe connectivity through a Codex-managed MCP process, the full range of DD2 frontend response boundaries, and extended unattended expeditions. Do not mark these as PASS without in-game testing.

The fixed RC1 snapshot is the `rc1` branch at commit `6dcfa87c9bdbb24df368a9910a0af1f1ca9fccf5`; this feature is post-RC1.
