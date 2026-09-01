# ChatGPT Local Agent v3 — clean-room architecture

## Trust/control split

```text
ChatGPT page / assistant attachments
        |
        | only new-generation .aijob cards
        v
Chrome MV3 extension
        |
        | HTTP loopback; exact fixed extension Origin
        | + short-lived supervisor session token
        v
Supervisor :17372
   ARMED / heartbeat / AUTO-facing API / emergency STOP
        |
        | loopback + random 256-bit token generated per worker launch
        v
Worker :17373
   strict validation / durable ledger / capabilities / results
        |
        +-- %LOCALAPPDATA%\ChatGPT Local Agent\data-v3\ledger\jobs.jsonl
        +-- ...\spool\
        +-- ...\results\
        +-- ...\artifacts\
```

The extension never calls the worker directly. Every worker request, including health, requires the random launch token known only to the supervisor and worker process. Both servers bind to `127.0.0.1` only.

## Native implementation

Supervisor and worker are independent .NET 10 executables. The default publish is self-contained Windows single-file, so the target installation does not require a separately installed .NET Runtime. The SDK is only a build prerequisite.

No external NuGet library is used by the source code for ledger/schema/state-machine behavior. The durable ledger and protocol validator are implemented in-tree.

## Durable exactly-once ledger

The recommended production candidate is an append-only JSONL journal. Every line is a complete `UPSERT` containing the full current ledger record. Each append is opened write-through and flushed to disk before the in-memory record is advanced.

A record contains the tested v3 ledger fields: ID, computed job SHA-256, lifecycle state, timestamps, current action, result identity and delivery lease state.

Important invariants:

1. The first receive performs an exclusive in-process durable claim of `job_id + SHA`.
2. Same ID/same SHA is a duplicate forever and is not enqueued again.
3. Same ID/different SHA is rejected as `JOB_ID_CONFLICT`.
4. Whole-job envelope + all capability parameter validation completes before action 1.
5. Immediately before every external capability call the worker persists `RUNNING`, action index and action ID and fsyncs.
6. An unfinished job found after restart is `INTERRUPTED`, not restarted.

The supervisor enforces one worker process. The ledger serializes mutation inside the worker so simultaneous duplicate HTTP deliveries cannot both become new.

### Power-loss journal behavior

A power loss may leave only the last journal line truncated. Startup preserves that torn tail for forensics, truncates back to the last complete newline and replays the durable prefix. A malformed **complete/interior** line is not ignored: startup fails closed with ledger corruption.

## Terminal result commit order

Terminal commit deliberately uses:

```text
build result object
 -> atomic write + fsync cla-result--<id>.airesult
 -> append+fsync terminal ledger UPSERT pointing at result SHA/path
```

If the process dies between those two durable writes, startup validates the orphan result against the ledger `job_id + job SHA`. A trustworthy `COMPLETED/FAILED/TIMED_OUT/CANCELLED` result closes the commit gap; otherwise the non-terminal job becomes `INTERRUPTED`. No action is replayed.

## Cancellation and STOP

Normal per-job cancellation is cooperative but has a latch: cancellation requested after validation but before the queue invokes the job is remembered and applied immediately when execution starts.

Emergency STOP is not a worker action. The supervisor first persists `ARMED=false`, then terminates its Windows Job Object. The worker and normal child processes are assigned beneath that Job Object, so STOP does not require a healthy worker HTTP loop.

On the next explicit arm/start, the new worker performs restart recovery and the unfinished job becomes `INTERRUPTED`.

## Result delivery exactly-once layer

Execution exactly-once and **delivery** exactly-once are separate problems. Terminal results use persistent delivery state:

```text
PENDING -> IN_FLIGHT(session_id, lease_expires_at) -> DELIVERED
              |
              -> ERROR / lease expiry -> PENDING-equivalent retry
```

The extension claims a lease immediately before retrieving/attaching the result. Competing sessions are rejected while the lease is alive. If ChatGPT already visibly contains `cla-result--<id>.airesult`, the extension may ACK with visible proof instead of resending.

This closes the common crash window: "message was submitted, browser died before local ACK".

## Attachment intake / old-chat replay boundary

The initial DOM is deliberately **not** an execution backlog. The content script only recognizes new job attachments while it observes an active ChatGPT generation epoch, plus a short grace period after generation ends. Opening an old conversation, F5 and DOM virtualization therefore do not make historical attachments new jobs.

The extension persists intake state **before** clicking a job card. Once Chrome produces a `DownloadItem.id`, that ID is persisted and becomes authoritative. The background service worker recovers the same download across its own/browser restarts.

For an active slow download the extension waits; it never re-clicks merely because time elapsed. An actually interrupted download may be resumed after a 15-second backoff when Chrome reports it as resumable. Dangerous downloads are not automatically accepted.

The worker ledger remains authoritative even if the extension replay filter fails.

## AUTO and SEND

AUTO is implemented around the v3 state-machine invariants rather than "always click Send":

- do not touch a non-empty user draft;
- do not send while ChatGPT is generating;
- claim result delivery before attach;
- attach `.airesult`;
- submit;
- verify exact filename appears in a user message;
- ACK;
- on error retain/re-expose pending result;
- flood guard pauses after abnormal rapid sends.

`SEND` is hidden when there is no result. With healthy AUTO it is normally hidden; it becomes a fallback when AUTO is off or blocked/errored.

## Assistant emergency control

`LOCAL_AGENT_STOP` is reserved as tiny control-plane traffic, not normal job transport. It is considered only when observed in a newly generating assistant message; historical messages are not scanned for STOP on page load.

## Initial capability surface

The clean-room base intentionally starts smaller than the long-term agent:

- filesystem read/write/list/mkdir/delete/copy/move;
- `process.run` with an argument vector;
- `git.run`;
- `core.sleep` for deterministic timeout/STOP tests.

Browser/CDP, `window.frameAI`, HWND/input, checkpoint/rollback, installer/self-update and richer workspace actions are later modules. They should extend the capability registry without changing the Transport v3 envelope or weakening exactly-once semantics.

## UI and supervisor console

The Chrome control strip is intentionally small. It defaults to the bottom-right, can be dragged by its empty background, and persists its position in `chrome.storage.local`. Idle `READY` and result-count diagnostics are not shown. `SEND` appears only when the current chat has pending results; because v3.1 batches them, one `SEND` means one delivery attachment regardless of member count. Runtime/error text is shown only when it carries actionable information.

The supervisor console is also intentionally minimal. Its first and only startup line is:

```text
chrome://extensions/
Dev mode -> Load unpacked
<installed extension path>
```

All routine diagnostics go to rotating log files. Below the extension line the console displays jobs. Normal jobs should provide `metadata.title`; while running the same console row is updated with progress/action, then finalized in-place as `SUCCESS` or `FAIL`.

## Browser/session orchestration plane

The v3.1 transport remains the only assistant-to-machine job transport. The
additional browser plane is a durable semantic command registry stored under
`control/browser-commands.jsonl`. `work.*` capabilities create commands in the
worker process; the public supervisor exposes authenticated pending/claim/bind/
complete/fail/reconcile endpoints; and the MV3 background worker is the only
component that creates tabs or invokes content scripts. Each command has a
stable idempotency key, a short claim lease, a persisted tab/conversation
binding, and a retryable `INTERRUPTED` state. Extension restart reconciliation
immediately releases commands owned by the old extension session.

The Work registry is stored separately in `control/work-sessions.jsonl` and is
updated by the supervisor whenever a browser command or content script reports
activity. The public normalized states are `CREATING`, `RUNNING`,
`WAITING_FOR_USER`, `COMPLETED`, `FAILED`, `STOPPED`, `CLOSED`, and `UNKNOWN`.

For Git repositories, `workspace.create` uses a separate worktree and branch;
checkpoint and rollback records are durable and explicit. Worker branches are
never merged automatically. See [ORCHESTRATION.md](ORCHESTRATION.md) for the
operator runbook and current ChatGPT UI observations.
