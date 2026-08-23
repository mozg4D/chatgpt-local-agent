# ChatGPT Local Agent v3 clean-room — server preparation handoff

Date: 2026-08-23
Source version: 0.2.0
Protocol: Transport v3

## Scope

This source tree is a clean-room replacement for the old worker/supervisor implementation. Do not copy the old worker, old extension content script, preview4/preview5 binaries, or AGENT_INLINE transport into this tree.

The normal transport contract remains:

- assistant -> machine: `cla-job--<job-id>.aijob` attachment only;
- machine -> assistant: `cla-result--<job-id>.airesult` attachment only;
- worker computes SHA-256 from acquired bytes;
- persistent ledger owns same-ID dedupe/conflict and exactly-once execution;
- whole job/capabilities validate before action 1;
- terminal result is durable before terminal ledger commit;
- STOP is supervisor-owned and out-of-band.

## What has been implemented server-side

- .NET 10 clean-room `Cla.Supervisor`, `Cla.Worker`, `Cla.Shared` source.
- Supervisor-only public loopback control plane on port 17372.
- Private worker loopback API on 17373 authenticated with a random per-launch 256-bit token.
- Fail-safe ARMED lifecycle and supervisor-owned hard STOP using Windows Job Object source.
- Persistent append-only JSONL job ledger with full-record UPSERTs, fsync barriers, compaction that preserves tombstones, torn-tail recovery and fail-closed complete-line corruption handling.
- Immutable per-ingest job snapshot + SHA computation before parse/validation; Downloads is never executed in place.
- Same ID + same SHA duplicate handling; same ID + different SHA `JOB_ID_CONFLICT`.
- Bounded execution admission/queue.
- Whole-job validation before execution.
- Overall and per-action timeout/cancel behavior.
- Result-before-ledger terminal commit order and orphan-result commit-gap recovery.
- Restart -> `INTERRUPTED` for genuinely non-terminal jobs; no action replay.
- Persistent result delivery leases and visible-proof ACK semantics.
- Initial capabilities: `core.sleep`, filesystem actions, `process.run`, `git.run`.
- Bounded subprocess stdout/stderr with partial forensic artifacts retained on timeout/cancel/output-limit.
- Manifest V3 extension with fixed reproducible ID `omcchndkaphjbidejhlgpmkofhbcfanj`.
- Durable extension intake attempts independent of job ID.
- Active-assistant-message replay boundary; historical page content is not an execution backlog.
- Chrome download causal click gate, persistent download ID recovery, slow/interrupted download handling, dangerous-download block, and unique per-download storage path while preserving exact protocol basename.
- Result routing by chat identity, delivery claim/release/ACK, AUTO flood guard, manual SEND fallback, user-draft preservation checks.
- Staged per-user install with SHA256 package verification, rollback, autostart-state restoration and optional supervisor health verification.
- Normal uninstall preserves persistent replay tombstones.

## Server verification boundary

`tests/verify-all.sh` runs every test that this Linux server environment can execute. The source release must include the exact captured output in `SERVER_VERIFY.txt`.

Expected server suites at this handoff are at least:

- transport core: 16 tests;
- extension/static: 44 tests;
- executable MV3 background simulation: 10 tests;
- server/native structural: 46 tests;
- JSON Schema semantic: 11 tests;
- C# lexical scan: all source files.

The earlier independent Transport-v3 reference kit also passed 52/52 tests before the clean-room runtime was built. That is historical reference evidence, not a substitute for compiling this source.

### Explicitly not claimed server-side

This container does not have the .NET 10 SDK and has no outbound network path from the execution container, so a real Roslyn `dotnet build` cannot be executed here. Do not relabel lexical/static checks as compile success.

The first Windows machine must therefore still prove:

1. pinned .NET SDK 10.0.302 bootstrap/build;
2. native C# regression suite;
3. self-contained `win-x64` publish;
4. staged package verification/install;
5. supervisor/worker startup and ports;
6. real Windows Job Object process-tree STOP;
7. ARM-vs-STOP race smoke;
8. Chrome unpacked extension ID and CORS;
9. current ChatGPT DOM/file-card selectors;
10. real page-originated Chrome download behavior;
11. result attachment/manual SEND/message-visible ACK;
12. AUTO state-machine/failure recovery;
13. F5/browser/extension restart fault injection;
14. only after all of the above, a 5-10-turn autonomous acceptance chain.

## First Windows sequence

From the extracted source release:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\scripts\bootstrap-build.ps1
.\scripts\install-local.ps1 -Start
cd "$env:LOCALAPPDATA\Programs\ChatGPT Local Agent v3"
.\native-smoke.ps1
.\native-stop-smoke.ps1
.\native-stop-process-tree-smoke.ps1
.\native-control-race-smoke.ps1 -Iterations 50
```

Stop immediately on the first failure. Do not load the extension until the native smokes pass. Do not enable AUTO until manual result delivery and ACK pass repeatedly.

## Persistent state warning

Normal program uninstall/reinstall deliberately does not delete:

`%LOCALAPPDATA%\ChatGPT Local Agent\data-v3`

That directory contains execution tombstones. Deleting it weakens replay protection: an old attachment identity can become new again if reintroduced. `uninstall-local.ps1 -DeletePersistentData` is therefore explicitly destructive to replay history and must not be used as normal cleanup.

## Upgrade policy for this 0.2.0 pre-Windows source release

Do not build an installer yet. First make the source compile and pass native/browser fault gates. After that, freeze a new version, synchronize component versions, then add an installer as a packaging layer around the already-tested runtime. Installer work must not be used to debug core Transport v3 behavior.
