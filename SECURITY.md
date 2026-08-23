# Security

ChatGPT Local Agent is a local execution bridge. When armed, it can intentionally
read/write files, execute processes, interact with browsers, and later expose
additional computer-control capabilities.

## Trust model

- Supervisor listens on localhost and owns ARMED/STOP.
- Browser access is authenticated through an extension session.
- Worker jobs use persistent exactly-once replay protection.
- Destructive workflows should follow inventory -> checkpoint -> action -> verify.
- Do not expose Supervisor or Worker ports to untrusted networks.

## Reporting

Please open a GitHub issue for non-sensitive security problems.
For vulnerabilities that would create immediate remote-code-execution risk,
avoid posting working exploit secrets or tokens publicly; provide a minimal
reproduction without credentials.
