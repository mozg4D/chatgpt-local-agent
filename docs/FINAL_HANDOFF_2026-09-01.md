# ChatGPT Local Agent — final implementation handoff

**Date:** 2026-09-02
**Baseline:** `07f4b0a78c68e3d7abff35f4e5f2baa9abcd8f24`  
**Implementation commits:** `d93ccac` (`Add durable Work orchestration and workspace lifecycle`), `90356ad` (`Harden Work command delivery and lifecycle`)
**Scope:** implementation of `CHATGPT_LOCAL_AGENT_COMPLETION_HANDOFF_2026-09-01.md`

## Current status

The generic orchestration implementation is complete and locally verified:

| Area | Status | Evidence |
|---|---|---|
| Transport v3.1 invariants | PASS | Existing transport, ledger, delivery, STOP and restart tests remain green |
| Unattended AUTO state machine | PASS in simulated fault soak | 100 randomized cycles; zero duplicate execution/delivery, loss, corruption or draft overwrite |
| Browser command plane | PASS locally | Durable idempotent command journal, leases, bind/complete/fail and restart reconciliation |
| Work lifecycle | PASS locally + live proof | `work.spawn/status/send/wait/collect/stop/close`, durable registry, max three active sessions; standalone Luna spawn/close and 15 sequential live jobs completed |
| Workspace isolation | PASS locally | Git worktrees, checkpoint, explicit rollback/dispose confirmation, no silent discard |
| Result contract | PASS locally | `.agent/RESULT.md` and `.agent/STATE.json` required by `work.collect` |
| Extension recovery | PASS statically/simulated | MV3 alarm polling, restore/report handlers, delivery state machine |
| Documentation | PASS | Architecture, protocol, baseline and orchestration runbooks updated |
| Real Chrome/ChatGPT Work acceptance | PARTIAL; rate-limited externally | 15 sequential fresh jobs completed and closed; further UI requests hit ChatGPT's explicit “Too many requests” gate |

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
extension/static            79/79 PASS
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

The freshly built package was installed to `C:\Users\mozg4\AppData\Local\Programs\ChatGPT Local Agent v3`; Supervisor was restarted and `/health` returned protocol 3 healthy. The unpacked extension loaded for live validation was `C:\Users\mozg4\Downloads\ChatGPTLocalAgent`, extension id `omcchndkaphjbidejhlgpmkofhbcfanj`, version `0.2.0`. Source, loaded-extension, and packaged hashes matched for `background.js`, `chatgpt-adapter.js`, and `content.js`.

## Live-validation boundary

The connected Chrome profile was loaded with the unpacked extension and the current Work surface was observed on 2026-09-02. The live UI exposed `What should we work on?`, `5.6 Luna Max`, and the extension `ARMED` strip. The adapter now waits for these controls and treats the observed Luna/MAX default as already selected, avoiding a transient nested-selector race.

Live evidence:

- standalone proof: `work.spawn` job `live-spawn-20260902-0220` completed as Work `work-127dde9b346a44a4bc8dfe92740d01f4`; the child visibly answered `CHILD_WORK_LUNA_OK — использована модель 5.6 Luna`; the independent `work.close` job also completed and the registry ended `CLOSED`;
- sequential proof: jobs `live-seq-01` through `live-seq-15` each created a fresh Work tab, completed with model `gpt-5.6-luna`, and ended `CLOSED`; UI markers were directly observed for 13 of those runs plus the standalone proof. `live-seq-16` completed at the local job layer but its UI marker was deliberately not counted; `live-seq-17` encountered the product rate-limit page and was cleaned up as an explicit blocked diagnostic;
- no duplicate Work idempotency keys, durable result loss, or cross-tab misrouting was observed in the completed runs.

The remaining live gates are not claimed as passed: 20 fully UI-proven sequential sessions, repeated three-worker parallel rounds with isolated workspaces, browser/extension restart injection during live Work, and multi-hour/24-hour soak. During the 17th live attempt ChatGPT displayed its own `Too many requests` page instructing the operator to wait; this is a genuine account/product rate limit, not a local runtime failure. The local runtime was left with no active Work sessions from the acceptance run.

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

- ChatGPT may change Work/model/reasoning DOM structure or wording. The adapter fails closed when required controls are not observable; current observed selectors are the Work radio/heading, composer model button `5.6 Luna Max`, and the `ARMED` strip. Update selectors only after a new UI audit.
- ChatGPT account throttling can prevent repeated live Work acceptance. Resume after the product rate-limit window clears; do not interpret a rate-limit page as a successful Work result.
- A Work tab paused for sign-in, CAPTCHA, quota, or an unexpected product dialog is reported as waiting/unknown/failure and requires environment remediation.
- Frame-specific `window.frameAI` integration is intentionally not hard-coded into the generic runtime and remains the next product-specific milestone.
- The remaining real Chrome gates are the full 20-run UI-proof target, parallel isolated-workspace rounds, restart/fault injection, and long-duration soak. Native/static coverage and the completed live subset are in place for continuation after the account throttle clears.
