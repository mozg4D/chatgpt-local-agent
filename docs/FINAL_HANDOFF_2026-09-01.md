# ChatGPT Local Agent — final implementation handoff

**Date:** 2026-09-01  
**Baseline:** `07f4b0a78c68e3d7abff35f4e5f2baa9abcd8f24`  
**Implementation commit:** `df3518b` (`Add durable Work orchestration and workspace lifecycle`)  
**Scope:** implementation of `CHATGPT_LOCAL_AGENT_COMPLETION_HANDOFF_2026-09-01.md`

## Current status

The generic orchestration implementation is complete and locally verified:

| Area | Status | Evidence |
|---|---|---|
| Transport v3.1 invariants | PASS | Existing transport, ledger, delivery, STOP and restart tests remain green |
| Unattended AUTO state machine | PASS in simulated fault soak | 100 randomized cycles; zero duplicate execution/delivery, loss, corruption or draft overwrite |
| Browser command plane | PASS locally | Durable idempotent command journal, leases, bind/complete/fail and restart reconciliation |
| Work lifecycle | PASS locally | `work.spawn/status/send/wait/collect/stop/close`, durable registry, max three active sessions |
| Workspace isolation | PASS locally | Git worktrees, checkpoint, explicit rollback/dispose confirmation, no silent discard |
| Result contract | PASS locally | `.agent/RESULT.md` and `.agent/STATE.json` required by `work.collect` |
| Extension recovery | PASS statically/simulated | MV3 alarm polling, restore/report handlers, delivery state machine |
| Documentation | PASS | Architecture, protocol, baseline and orchestration runbooks updated |
| Real Chrome/ChatGPT Work soak | BLOCKED externally | See below |

## Implemented surface

- `BrowserCommandStore` persists browser command identity and lifecycle in an append-only journal. Repeating an idempotency key returns the original command; stale claimed/running commands reconcile as interrupted/retryable.
- `WorkSessionRegistry` persists normalized Work states, model/reasoning, tab/conversation metadata, workspace association, activity, errors and result path.
- The supervisor exposes authenticated browser-command and Work report/file APIs on the existing localhost control plane.
- The extension creates fresh Work tabs with an idempotency marker, selects the observed Work/model/reasoning controls, stages `/goal` plus the worker contract, verifies a real user turn/generation boundary, and reports state after reload/restart.
- The worker contract requires every long task to write `.agent/RESULT.md` and `.agent/STATE.json`; collection does not trust chat prose alone.
- Workspace operations use Git worktrees and branches, durable checkpoints, dirty-state refusal, explicit rollback confirmation, and explicit dispose confirmation.
- The existing Transport v3.1 protocol remains the execution/result transport. The orchestration layer is additive and does not replace exact-once identity or visible-proof delivery ACKs.

## Verification evidence

All commands were run from the repository root on Windows after installing the pinned per-user .NET SDK through `scripts/bootstrap-build.ps1`:

```text
transport-core              16/16 PASS
extension/static            70/70 PASS
background simulation       10/10 PASS
auto-soak                   100 cycles PASS
server/static               57/57 PASS
schema semantic             18/18 PASS
C# lexical                  38 files PASS
native regression           42/42 PASS
native round-trip smoke     PASS
native STOP/recovery smoke  PASS
native process-tree smoke   PASS
ARM/STOP race smoke         20/20 PASS
worker/supervisor publish   PASS
package verification       PASS
```

The full bootstrap build completed successfully and produced `out/ChatGPT Local Agent v3`.

## Live-validation boundary

The connected Chrome profile was inspected on 2026-09-01. The current ChatGPT Work UI exposed the expected Work surface, model menu and MAX reasoning control, and those selectors are recorded in `docs/BASELINE_2026-09-01.md`.

No real prompt was sent and no file was uploaded during this handoff. The connected Chrome session had no loaded copy of this unpacked extension. Loading it would require navigating to `chrome://extensions/`, but the available browser-control surface rejected that URL under its security policy. The policy also prohibits bypassing the rejection through another browser-control surface. Therefore these requirements are not honestly claimed as passed:

- 20 sequential real fresh Work sessions;
- repeated three-worker real parallel rounds;
- real Chrome/extension/supervisor restart fault injection;
- multi-hour or 24-hour real ChatGPT Work soak.

This is an external environment/product-control blocker, not a silent implementation assumption. The code and simulated/native acceptance coverage are in place for the live gate once an authorized Chrome environment can load the unpacked extension.

## Runbook

1. Build and verify the package:

   ```powershell
   .\scripts\bootstrap-build.ps1 -Runtime win-x64
   .\scripts\verify-package.ps1 -PackagePath '.\out\ChatGPT Local Agent v3'
   ```

2. Start the supervisor and load the unpacked `extension` directory in a Chrome profile already signed in to ChatGPT. Keep extension ID and session authentication configured by the normal startup flow; do not expose the supervisor beyond loopback.

3. From a job action, call `work.spawn` with a fresh prompt, `goal: true`, requested `model`/`reasoning`, `workspace_id`, optional allowlisted `handoff_files`, `title`, and an idempotency key. The default registry guard allows three active Work sessions.

4. Poll `work.status` or use `work.wait`; call `work.collect` only after both machine-readable handoff files exist. Inspect `workspace.diff` and checkpoint data before integrating any branch.

5. Call `work.close` after collection. Use `workspace.rollback` or `workspace.dispose` only with explicit confirmation fields. Never auto-merge a worker branch solely because the worker reports success.

## Restart recovery

Restarting the supervisor reloads the durable journals. Restarting/reloading the extension reconciles browser commands by command ID and Work marker; ambiguous tabs are reported as `UNKNOWN` rather than guessed. Nonterminal native jobs retain existing interrupted/recovery semantics. Re-run `work.status`, inspect the workspace journal, and collect only from the recorded workspace/result contract.

## Known risks and next work

- ChatGPT may change Work/model/reasoning DOM structure or wording. The adapter fails closed when required controls are not observable; update selectors only after a new UI audit.
- A Work tab paused for sign-in, CAPTCHA, quota, or an unexpected product dialog is reported as waiting/unknown/failure and requires environment remediation.
- Frame-specific `window.frameAI` integration is intentionally not hard-coded into the generic runtime and remains the next product-specific milestone.
- The real Chrome live gate and long-duration soak remain the only acceptance items not executed in this environment.
