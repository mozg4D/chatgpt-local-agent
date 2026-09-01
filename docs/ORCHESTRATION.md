# Browser and multi-Work orchestration

The Transport v3.1 execution core remains unchanged. Orchestration is an additive capability/control plane.

## Durable state

The supervisor data root contains three append-only journals:

- `control/browser-commands.jsonl`: browser command identity, idempotency key, type, lease, tab/conversation binding, state, and result/error;
- `control/work-sessions.jsonl`: durable Work registry with `work_id`, role, goal, model, reasoning, workspace association, tab, conversation URL, activity, result path, and normalized state;
- `control/workspaces.jsonl`: isolated Git worktree registry with branch, HEAD, dirty state, and checkpoint metadata.

Every state mutation is a complete UPSERT written with write-through + flush. A cross-process lock file makes worker and supervisor mutations serialize. A torn final line is preserved as a `.torn-*` forensic file; complete malformed lines fail closed.

## Browser command lifecycle

```text
QUEUED -> CLAIMED -> RUNNING -> COMPLETED
                    |             
                    +-----------> FAILED
                    +-----------> INTERRUPTED -> CLAIMED (retry)
```

Commands are created by `work.*` capabilities. The extension polls the
supervisor over the existing session-authenticated localhost API, claims a
command with a short lease, and is the only component that touches Chrome
tabs/content scripts. On extension restart it calls `browser/commands/reconcile`;
commands owned by the previous extension session become retryable `INTERRUPTED`
immediately. Spawn uses a persistent command idempotency key and a persisted
`spawnIntents` map. New tabs carry a temporary `cla_work=<command_id>` marker so
the extension can rediscover a tab created immediately before a service-worker
crash.

## Public semantic capabilities

```text
work.spawn       work.status       work.send       work.wait
work.collect     work.stop         work.close

workspace.create workspace.status  workspace.diff workspace.checkpoint
workspace.rollback workspace.dispose
```

`work.spawn` creates a fresh Work surface, selects the requested model and MAX
reasoning when available, attaches explicitly listed handoff files through the
supervisor allowlist, prepends the worker contract, and starts `/goal` when
requested. It waits for a demonstrable `RUNNING` or terminal state rather than
returning after a DOM click. `work.collect` requires both `.agent/RESULT.md`
and `.agent/STATE.json` in the associated workspace.

## Isolated workspaces

`workspace.create` uses `git worktree add -b agent/<id>` by default and places
the worktree beside the repository. It refuses an existing path and never
reuses a dirty checkout. Checkpoints record HEAD, branch, and dirty summary in
the persistent data root. Rollback refuses dirty work unless
`discard_changes=true`; before an explicit destructive rollback it stores a
pre-rollback snapshot. `workspace.dispose` requires `confirm=true`; the Git
branch is retained.

The master/integrator decides whether to merge or reject a worker branch. No
capability auto-merges a worker result.

## Extension adapter

`background.js` owns command polling, tab creation, command claims, and restart
reconciliation. `content.js` owns the ChatGPT DOM adapter and reports normalized
Work states. It never overwrites an existing composer draft. The adapter's
current product assumptions are captured in `BASELINE_2026-09-01.md`.

## Runbook

1. Build and install the unpacked extension with the normal scripts.
2. Arm the supervisor and keep AUTO off until manual v3.1 delivery passes.
3. Submit a v3 job with `workspace.create` or `work.spawn` and a unique `idempotency_key`.
4. Poll the returned result; use `work.status`/`work.wait` for long sessions.
5. Require `.agent/RESULT.md`, `.agent/STATE.json`, tests, and diff evidence before integration.
6. Run `work.close`, then create a new `work.spawn` idempotency key for the next stage.

If a browser session disappears, inspect `work.status` and the browser command
journal. A command in `INTERRUPTED` is retryable; an existing `work_id` remains
the source of truth and must not be replaced by a second spawn unless the
master intentionally chooses a fresh worker.
