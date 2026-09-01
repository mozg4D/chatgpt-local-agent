# Transport v3 protocol — clean-room runtime contract

This runtime intentionally preserves the already-tested Transport v3 envelope. Rewriting the worker does **not** change the protocol.

## 1. Assistant -> machine

Normal transport is one attachment only:

```text
cla-job--<job-id>.aijob
```

There is no normal `AGENT_INLINE`, no visible `AGENT_JOB` marker, and no expected SHA-256 in chat. The worker computes SHA-256 from the bytes it actually receives.

`job_id` is case-sensitive and must match:

```regex
^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$
```

The filename ID and payload `job_id` must be identical.

Minimal valid job:

```json
{
  "protocol_version": 3,
  "job_id": "smoke-test-0001",
  "timeout_ms": 60000,
  "actions": [
    {
      "id": "a1",
      "type": "fs.write_text",
      "params": {
        "path": "C:\\Temp\\cla-v3-smoke.txt",
        "text": "hello from v3",
        "overwrite": true,
        "create_parent": true
      }
    }
  ],
  "metadata": {
    "title": "smoke",
    "destructive": false
  }
}
```

Top-level properties are deliberately closed: `protocol_version`, `job_id`, optional `timeout_ms`, `actions`, `metadata`. Old clean-room draft fields such as `protocol` and `created_at` are not part of v3 and are rejected. Actions use `type`, not `kind`.

The authoritative JSON Schema is `schemas/job-v3.schema.json`. The native worker also performs a no-dependency strict envelope check and then validates **every capability and every action before action 1**.

## 2. Exactly-once identity

The persistent worker ledger owns execution identity:

- new `job_id` -> persist `job_id + computed SHA-256` as `RECEIVED`, then validate;
- same ID + same SHA -> duplicate; return prior state/result; never execute again;
- same ID + different SHA -> `JOB_ID_CONFLICT`; never execute;
- a normal cleanup may remove bulky result/log artifacts, but must not erase the persistent ID+SHA tombstone.

Before each external action, the worker durably writes `RUNNING`, the zero-based action index and action ID, then fsyncs the journal **before** invoking the capability.

## 3. Job lifecycle

```text
RECEIVED -> VALIDATED -> RUNNING ->
  COMPLETED | FAILED | TIMED_OUT | CANCELLED | INTERRUPTED
```

After a crash/restart, a non-terminal job is never silently restarted. There is one important commit-gap exception: if a complete terminal `.airesult` was already durably written and matches both `job_id` and the ledger job SHA, startup commits that already-finished result instead of falsely converting the job to `INTERRUPTED`.

## 4. Machine -> assistant

Normal result transport is one attachment:

```text
cla-result--<job-id>.airesult
```

Example shape:

```json
{
  "protocol_version": 3,
  "job_id": "smoke-test-0001",
  "job_sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "status": "COMPLETED",
  "timestamps": {
    "received_at": "2026-08-23T10:00:00Z",
    "started_at": "2026-08-23T10:00:01Z",
    "finished_at": "2026-08-23T10:00:02Z"
  },
  "summary": "1 action(s) completed.",
  "actions": [
    {
      "id": "a1",
      "type": "fs.write_text",
      "status": "COMPLETED",
      "duration_ms": 8,
      "summary": "Wrote 13 UTF-8 bytes to C:\\Temp\\cla-v3-smoke.txt"
    }
  ],
  "artifacts": [],
  "metadata": {
    "elapsed_ms": 13
  }
}
```

The authoritative schema is `schemas/result-v3.schema.json`. Result JSON is intentionally compact. Large stdout/stderr/read/list output is written to local artifacts; bounded useful previews may appear in action summaries.

## 5. Result delivery / ACK

Result delivery itself is persistent state in `schemas/ledger-v1.schema.json`:

```text
NONE -> PENDING -> IN_FLIGHT -> DELIVERED
                     |
                     -> ERROR -> (claim again)
```

Before attaching a result to ChatGPT, the extension claims a delivery lease. Another extension session cannot concurrently send the same result while the lease is live. The current extension requests a 10-minute lease to tolerate a slow network.

After submission, the extension waits until the result message is visible in the conversation DOM and only then ACKs. If the browser crashes after ChatGPT accepted the message but before ACK, restart logic first checks whether the exact result filename is already visible. If it is, the extension sends a `visible_proof` ACK and does **not** submit the result again.

## 6. Timeouts and cancellation

- optional top-level `timeout_ms` applies to the entire job;
- optional action `timeout_ms` applies to one action;
- the clean-room implementation default when top-level timeout is omitted is 2 hours;
- protocol maximum is 7 days (`604800000` ms);
- timeout/cancel preserves result/log/artifact state and produces a terminal `.airesult`;
- a cancellation request is latched so it cannot be lost in the `VALIDATED -> execute` scheduling race.

Emergency `STOP` is separate from job cancellation. It is supervisor-owned, disarms first and kills the Windows Job Object without relying on worker cooperation.

## 7. Initial capability set

These names are implementation capabilities, not extra Transport envelope fields:

- `core.sleep` — harmless delay used by STOP/timeout tests;
- `fs.read_text` — absolute `path`, optional `max_bytes` (default 256 KiB, max 16 MiB);
- `fs.write_text` — `path`, `text`, optional `overwrite=false`, `create_parent=true`;
- `fs.list` — `path`, optional `recursive=false`, `max_entries=1000`;
- `fs.mkdir` — `path`;
- `fs.delete` — `path`, optional `recursive=false`, `require_exists=true`;
- `fs.copy` / `fs.move` — `source`, `destination`, optional `overwrite=false`;
- `process.run` — `file`, optional `args[]`, optional absolute `cwd`; arguments are passed through `ProcessStartInfo.ArgumentList`, not through a shell-quoted command string;
- `git.run` — `repo`, `args[]` and invokes `git` with the repository as working directory.

Complex PowerShell/CMD/JS should normally be written to a `.ps1`, `.cmd` or `.mjs` file using a structured file action and then executed by path. `process.run` is a fallback execution primitive, not the primary data transport.

Browser/CDP, Frame protocol, HWND/input, checkpoint/rollback and self-update are deliberately later capability modules behind the same registry.

The first orchestration modules now sit behind that same registry without
changing the v3 envelope or ledger:

- `work.spawn/status/send/wait/collect/stop/close` create and supervise fresh
  ChatGPT Work sessions through the authenticated durable browser command plane;
- `workspace.create/status/diff/checkpoint/rollback/dispose` manage isolated Git
  worktrees and explicit recovery checkpoints.

Every browser side effect has a durable command idempotency key and every Work
session has a durable `work_id`. The extension is the only Chrome controller;
the worker never receives browser credentials or directly automates the browser.

## 8. Batched result delivery (Transport v3.1)

Execution remains exactly-once **per job**. Batch delivery does not merge execution identities, ledgers, timeouts, or replay protection.

For ChatGPT delivery, the extension may lease every currently deliverable result for one `chat_identity` and package them into one attachment:

```text
cla-delivery--<delivery-id>.airesult
```

The bundle contains a delivery identity plus the individual immutable result records:

```json
{
  "protocol_version": 3,
  "delivery_id": "d-...",
  "chat_identity": "https://chatgpt.com/c/...",
  "created_at": "2026-08-23T17:12:46.549Z",
  "result_count": 3,
  "results": [
    { "job_id": "job-a", "status": "COMPLETED" },
    { "job_id": "job-b", "status": "FAILED" },
    { "job_id": "job-c", "status": "COMPLETED" }
  ]
}
```

The authoritative bundle schema is `schemas/delivery-v3.schema.json`.

ACK is still committed to each member job's delivery record. A visible exact bundle filename is proof for all members leased into that bundle. If attachment/submission fails before visible proof, every acquired member is released/retryable. A browser restart may recover a persisted bundle attempt and ACK its members from visible proof instead of resending them.

Normal result chat traffic should therefore be one bundle per delivery cycle rather than one ChatGPT message per result.
