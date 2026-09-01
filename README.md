# ChatGPT Local Agent

An experimental, open-source Windows local execution bridge for ChatGPT.

It lets a ChatGPT conversation hand structured jobs to a local Windows worker,
run file/process/Git/browser-oriented actions, and return compact result bundles
back to the conversation.

> **Unofficial project.** This repository is independent and is not affiliated
> with or endorsed by OpenAI, Google, or Microsoft.

## Current state

The current clean-room implementation uses:

- .NET 10 LTS Supervisor + Worker
- Chrome Manifest V3 extension
- Transport v3/v3.1 attachment-based jobs and batched result delivery
- persistent exactly-once job ledger
- per-job and per-action timeouts
- supervisor-owned ARMED / STOP
- Windows process-tree termination
- compact task-oriented Supervisor console
- manual SEND and experimental AUTO delivery
- structured native capabilities for files, processes, and Git
- durable browser-command and ChatGPT Work lifecycle capabilities
- isolated Git workspaces with checkpoint/rollback semantics

The primary development use case is autonomous engineering work on
[Frame](https://github.com/mozg4D/frame), but the agent itself is general-purpose.

## Safety

This program is intentionally powerful. When armed, AI-generated jobs can execute
local processes and modify files. Review the threat model in [SECURITY.md](SECURITY.md),
keep the localhost services private, and use checkpoints/worktrees for important
repositories.

## Build on Windows

Clone the repository, then run a normal PowerShell:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\scripts\bootstrap-build.ps1
```

The bootstrap pins .NET SDK `10.0.302` and installs it per-user if necessary.

After `BUILD OK`:

```powershell
.\scripts\install-local.ps1 -Start
```

Then load the unpacked Chrome extension:

```text
chrome://extensions/
Dev mode -> Load unpacked
%LOCALAPPDATA%\Programs\ChatGPT Local Agent v3\extension
```

## Transport

Assistant -> machine:

```text
cla-job--<job-id>.aijob
```

Machine -> assistant, batched by conversation:

```text
cla-delivery--<delivery-id>.airesult
```

Worker execution remains exactly-once per job even though result delivery is batched.

See [docs/PROTOCOL.md](docs/PROTOCOL.md) and
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

The browser/session and multi-Work layer is documented in
[docs/ORCHESTRATION.md](docs/ORCHESTRATION.md), with the current UI baseline
in [docs/BASELINE_2026-09-01.md](docs/BASELINE_2026-09-01.md).

## Development status

This is pre-1.0 software. Browser DOM automation depends on the current
ChatGPT product surface and fails closed when selectors or success markers
change. Native command, session, and workspace state is durable and
restart-aware; real Chrome/ChatGPT soak validation remains an integration gate
on a host with the unpacked extension loaded.

## License

MIT. Use it, modify it, fork it, ship it.
