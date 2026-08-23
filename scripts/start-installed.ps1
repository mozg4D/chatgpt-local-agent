$ErrorActionPreference='Stop'
$Here=Split-Path -Parent $MyInvocation.MyCommand.Path
$exe=Join-Path $Here 'Cla.Supervisor.exe'
if(-not (Test-Path $exe)){throw "Cla.Supervisor.exe not found at $exe"}
Start-Process -FilePath $exe -WorkingDirectory $Here
