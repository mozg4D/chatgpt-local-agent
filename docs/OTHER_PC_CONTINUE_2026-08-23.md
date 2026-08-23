# Continue ChatGPT Local Agent v3.1 / app 0.2.0 on another Windows PC

Date: 2026-08-23

## Current confirmed state

- Clean-room agent; do not return to the old worker/AGENT_INLINE transport.
- Native Windows build was compiled successfully with .NET SDK 10.0.302.
- Native regression suite passed 37/37 on the first Windows integration PC.
- Installed supervisor/worker passed native smoke, STOP/recovery, STOP process-tree, and ARM/STOP race 50/50.
- Manual Transport v3 end-to-end passed, including visible-proof ACK.
- Transport v3.1 batch delivery is now the result transport: all pending results for one chat are packed into one `cla-delivery--<delivery-id>.airesult`.
- Manual v3.1 batch delivery was verified with 5 result records in one bundle and ACK reduced that chat to M0.
- AUTO batch mode has not yet been accepted as unattended-safe. Continue testing it; do not leave unattended yet.
- Manual v3.1 batch delivery is confirmed end-to-end, including batch ACK to M0.
- UI/console cleanup is prepared in app version 0.2.0: Chrome strip defaults bottom-right, is draggable with persisted position, idle READY/R/M diagnostics are removed, SEND is one batch button; supervisor console is one extension-path line plus titled task progress finalized as SUCCESS/FAIL.
- Normal jobs should now include `metadata.title` so the supervisor can show a human-readable task name.
- The 0.2.0 UI/console/title changes have passed server verify + stress and were compiled successfully on Windows (0 errors); each new PC should still run `bootstrap-build.ps1` as its local build gate.

## On the other PC

1. Disable the old ChatGPT Local Agent Chrome extension if it is installed. Do not mix old and v3 extension in one ChatGPT tab.
2. Make sure an old supervisor is not occupying localhost ports 17372/17373. Do not uninstall old files yet; just stop/disable the old runtime if necessary.
3. Extract the current source archive to `C:\CLA-v3`.
4. Open normal PowerShell and run:

```powershell
cd C:\CLA-v3
Set-ExecutionPolicy -Scope Process Bypass
.\scripts\bootstrap-build.ps1
```

5. Require `BUILD OK`. Then:

```powershell
.\scripts\install-local.ps1 -Start
```

6. Run native gates before Chrome:

```powershell
cd "$env:LOCALAPPDATA\Programs\ChatGPT Local Agent v3"
.\native-smoke.ps1
.\native-stop-smoke.ps1
.\native-stop-process-tree-smoke.ps1
.\native-control-race-smoke.ps1 -Iterations 50
```

7. Require PASS from all four.
8. In Chrome open `chrome://extensions`, enable Developer mode, Load unpacked from:

```text
%LOCALAPPDATA%\Programs\ChatGPT Local Agent v3\extension
```

9. Open the same ChatGPT conversation. Initially keep AUTO OFF.
10. Continue with a harmless v3.1 batch/AUTO integration smoke before any real work.

## Important invariants

- Normal assistant -> machine transport: `cla-job--<job-id>.aijob` attachment only.
- Normal machine -> assistant transport: one batch `cla-delivery--<delivery-id>.airesult` per delivery cycle.
- Worker ledger remains exactly-once per individual job.
- Same job ID + same SHA: never re-execute.
- Same job ID + different SHA: `JOB_ID_CONFLICT`.
- Whole job validates before action 1.
- STOP is supervisor-owned and out-of-band.
- Do not use old AGENT_INLINE as the main transport.
- AUTO is not yet approved for unattended overnight operation.
