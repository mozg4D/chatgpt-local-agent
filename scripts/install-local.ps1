param([switch]$EnableAutostart,[switch]$Start)
$ErrorActionPreference='Stop'
$Root=Split-Path -Parent $PSScriptRoot
$Source=Join-Path $Root 'out/ChatGPT Local Agent v3'
$Dest=Join-Path $env:LOCALAPPDATA 'Programs/ChatGPT Local Agent v3'
$Parent=Split-Path -Parent $Dest
$Suffix=[guid]::NewGuid().ToString('N')
$Stage=Join-Path $Parent ".ChatGPT-Local-Agent-v3.installing-$Suffix"
$Backup=Join-Path $Parent ".ChatGPT-Local-Agent-v3.backup-$Suffix"
$runKey='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$name='ChatGPT Local Agent v3'
$oldRunPresent=$false
$oldRunValue=$null
try {
  $runProps=Get-ItemProperty -Path $runKey -ErrorAction Stop
  $oldProp=$runProps.PSObject.Properties[$name]
  if($null -ne $oldProp){$oldRunPresent=$true;$oldRunValue=[string]$oldProp.Value}
} catch {}

if(-not (Test-Path -LiteralPath (Join-Path $Source 'Cla.Supervisor.exe') -PathType Leaf)){throw 'Build output not found. Run scripts\bootstrap-build.ps1 first.'}
& (Join-Path $Root 'scripts/verify-package.ps1') -PackagePath $Source

function Stop-FromInstall([string]$InstallRoot) {
  if(-not (Test-Path -LiteralPath $InstallRoot)){return}
  $prefix=[IO.Path]::GetFullPath($InstallRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)+[IO.Path]::DirectorySeparatorChar
  $matches=@()
  foreach($p in (Get-Process -Name 'Cla.Supervisor','Cla.Worker' -ErrorAction SilentlyContinue)){
    $path=$null
    try{$path=$p.Path}catch{}
    if($path){
      $full=[IO.Path]::GetFullPath($path)
      if($full.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){$matches+=$p}
    }
  }
  # Killing the supervisor closes its KILL_ON_JOB_CLOSE handle; explicitly kill matching worker too.
  foreach($p in $matches){try{Stop-Process -Id $p.Id -Force -ErrorAction Stop}catch{}}
  for($i=0;$i -lt 50;$i++){
    $alive=$false
    foreach($p in (Get-Process -Name 'Cla.Supervisor','Cla.Worker' -ErrorAction SilentlyContinue)){
      try{if(([IO.Path]::GetFullPath($p.Path)).StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){$alive=$true;break}}catch{}
    }
    if(-not $alive){return}
    Start-Sleep -Milliseconds 100
  }
  throw "Existing agent process under $InstallRoot did not stop within 5 seconds."
}

New-Item -Path $Parent -ItemType Directory -Force|Out-Null
$livePlaced=$false
$hadOld=Test-Path -LiteralPath $Dest
try {
  New-Item -Path $Stage -ItemType Directory -Force|Out-Null
  Copy-Item -Path (Join-Path $Source '*') -Destination $Stage -Recurse -Force
  & (Join-Path $Stage 'verify-package.ps1') -PackagePath $Stage

  if($hadOld){Stop-FromInstall $Dest;Move-Item -LiteralPath $Dest -Destination $Backup}
  Move-Item -LiteralPath $Stage -Destination $Dest
  $livePlaced=$true
  & (Join-Path $Dest 'verify-package.ps1') -PackagePath $Dest

  if($EnableAutostart){New-Item $runKey -Force|Out-Null;Set-ItemProperty $runKey $name ('"'+(Join-Path $Dest 'Cla.Supervisor.exe')+'"')}
  else{Remove-ItemProperty $runKey $name -ErrorAction SilentlyContinue}

  if($Start){
    Start-Process (Join-Path $Dest 'Cla.Supervisor.exe') -WorkingDirectory $Dest
    $healthy=$false
    for($i=0;$i -lt 50;$i++){
      try{$h=Invoke-RestMethod 'http://127.0.0.1:17372/health' -TimeoutSec 1;if($h.ok -and $h.protocol -eq 3){$healthy=$true;break}}catch{}
      Start-Sleep -Milliseconds 100
    }
    if(-not $healthy){throw 'Installed supervisor did not become healthy on protocol v3 within 5 seconds.'}
    Write-Host 'Supervisor started and healthy.'
  }
  if(Test-Path -LiteralPath $Backup){Remove-Item -LiteralPath $Backup -Recurse -Force}

  Write-Host "Installed: $Dest" -ForegroundColor Green
  Write-Host "Persistent data: $(Join-Path $env:LOCALAPPDATA 'ChatGPT Local Agent/data-v3')"
}
catch {
  # Roll back program files only. Persistent ledger/data are never touched here.
  if($livePlaced -and (Test-Path -LiteralPath $Dest)){
    try{Stop-FromInstall $Dest}catch{}
    try{Remove-Item -LiteralPath $Dest -Recurse -Force}catch{}
  }
  if((Test-Path -LiteralPath $Backup) -and -not (Test-Path -LiteralPath $Dest)){
    try{Move-Item -LiteralPath $Backup -Destination $Dest}catch{}
  }
  # Restore the previous autostart state as part of rollback; installation must not
  # leave HKCU Run pointing at a failed or removed placement.
  try {
    if($oldRunPresent){New-Item $runKey -Force|Out-Null;Set-ItemProperty $runKey $name $oldRunValue}
    else{Remove-ItemProperty $runKey $name -ErrorAction SilentlyContinue}
  } catch {}
  throw
}
finally {
  if(Test-Path -LiteralPath $Stage){Remove-Item -LiteralPath $Stage -Recurse -Force -ErrorAction SilentlyContinue}
}
