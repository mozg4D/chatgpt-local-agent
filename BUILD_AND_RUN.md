# Build and run on a fresh Windows PC

This is intentionally a **clean-room v3** installation. Do not copy the old worker into it.

## 1. Build prerequisite

The source targets **.NET 10 LTS** and pins SDK **10.0.302** for reproducible builds. Only the build machine needs the SDK; the produced default executables are self-contained.

The easiest no-UAC path is to let the included bootstrap install the official SDK into `%LOCALAPPDATA%\Microsoft\dotnet` if the pinned .NET SDK 10.0.302 is absent:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\scripts\bootstrap-build.ps1
```

It downloads Microsoft's official `dotnet-install.ps1`, installs the pinned SDK 10.0.302 per-user, then calls the normal build.

If .NET 10 is already installed, you can instead check:

```powershell
dotnet --version
```

and run `scripts\build.ps1` directly. The required SDK is `10.0.302` (see `global.json`). Node.js is optional and is used only for extension syntax/static checks; it is not used by the installed agent.

## 2. Build

The bootstrap above performs the build automatically. To build manually:

```powershell
.\scripts\build.ps1
```

The script first builds and runs the native regression tests, optionally runs extension static tests if Node is present, and only then publishes self-contained Windows executables.

Expected output directory:

```text
out\ChatGPT Local Agent v3\
  Cla.Supervisor.exe
  Cla.Worker.exe
  extension\
  schemas\
  SHA256SUMS.txt
  VERSION.txt
  verify-package.ps1
  native-smoke.ps1
  native-stop-smoke.ps1
  native-stop-process-tree-smoke.ps1
  native-control-race-smoke.ps1
```

Do **not** continue if any test or build step fails.

## 3. Install per-user, no UAC

For the first integration test I recommend no autostart yet:

```powershell
.\scripts\install-local.ps1 -Start
```

It copies the new build to:

```text
%LOCALAPPDATA%\Programs\ChatGPT Local Agent v3
```

Persistent v3 state is kept separately at:

```text
%LOCALAPPDATA%\ChatGPT Local Agent\data-v3
```

Uninstall intentionally leaves that data/ledger in place so that reinstalling program files cannot erase replay tombstones.

## 4. Native smoke before Chrome

Before loading the extension, test the new native stack in isolation. From the installed directory:

```powershell
cd "$env:LOCALAPPDATA\Programs\ChatGPT Local Agent v3"
.\native-smoke.ps1
.\native-stop-smoke.ps1
```

Both must print `PASS`. The second test verifies STOP/restart recovery to `INTERRUPTED`. If either fails, stop here; Chrome is not involved yet.

Then run the stronger Windows-only control-plane checks:

```powershell
.\native-stop-process-tree-smoke.ps1
.\native-control-race-smoke.ps1 -Iterations 50
```

The process-tree smoke proves that a child process cannot survive supervisor STOP. The control-race smoke repeatedly races ARM against STOP and requires STOP to win every iteration. These are deliberately not claimed by the server-side test suite because they depend on real Windows Job Object/process behavior.

## 5. Load the Chrome extension

Open:

```text
chrome://extensions
```

Turn on **Developer mode** -> **Load unpacked** -> choose:

```text
%LOCALAPPDATA%\Programs\ChatGPT Local Agent v3\extension
```

The clean-room extension has a fixed development ID:

```text
omcchndkaphjbidejhlgpmkofhbcfanj
```

The fixed ID is deliberate: supervisor CORS accepts only that extension origin. Chrome documents the manifest `key` field specifically as a way to preserve an extension ID during development.

## 6. First safe check — no jobs yet

Open ChatGPT. You should see the small v3 strip near the upper-right corner. Initially it should be `DISARMED` / `WAITING` or `LOCAL OFFLINE` for a few seconds while the session is established.

Click the ARMED/DISARMED button once. Expected state:

```text
ARMED | AUTO OFF | READY
```

At this point only confirm connectivity. **Do not use AUTO yet.**

You can separately inspect:

```text
http://127.0.0.1:17372/health
```

Expected JSON includes `"ok":true` and `"protocol":3`.

## 7. First job integration test

The first browser integration job should be deliberately harmless: create a new file in `%TEMP%`, read it back, and return a result. It should use an attachment named exactly `cla-job--<id>.aijob` generated mechanically from the v3 schema.

The intended chain is:

```text
new assistant response while ChatGPT is visibly generating
 -> new .aijob card
 -> extension persists DISCOVERED
 -> exactly one card click
 -> chrome.downloads gets persistent downloadId
 -> exact filename in Downloads\ChatGPTLocalAgent
 -> supervisor (must be ARMED)
 -> worker durable claim + whole-job validation
 -> execute
 -> cla-result--<id>.airesult pending
 -> SEND appears
```

For the first smoke, leave **AUTO OFF** and press **SEND manually**. Only after result attachment + message-visible + ACK works repeatedly should AUTO be tested.

## 8. STOP test before anything destructive

Run a harmless long `process.run` job (for example a wait/sleep), confirm `RUNNING`, then press **STOP**.

Expected behavior on Windows:

- supervisor terminates the worker Job Object/process tree;
- ARMED becomes false;
- after the worker is next started, the unfinished job becomes `INTERRUPTED`;
- the job is not automatically rerun.

Do not use the agent for destructive work until this has been verified on the actual Windows machine.

## 9. Optional autostart only after smoke tests

After the browser/download/result/STOP checks pass:

```powershell
.\scripts\install-local.ps1 -EnableAutostart -Start
```

This uses the current user's HKCU Run key and does not require UAC.

## What is intentionally not claimed yet

The native code is designed and server-tested around Transport v3, but these pieces require real integration validation on Windows/Chrome and may need small adapter fixes:

- current ChatGPT file-card DOM shape;
- exact ChatGPT file input/send-button selectors;
- attachment-only result submission behavior;
- page-originated Chrome download + `onDeterminingFilename` ordering;
- Windows Job Object termination in the packaged process;
- user-draft preservation in the current ChatGPT UI.

That integration uncertainty is isolated mostly in `extension/chatgpt-adapter.js` and the Chrome download adapter, not in the worker ledger/execution core.
