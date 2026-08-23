param([switch]$DeletePersistentData)
$ErrorActionPreference='Stop'
$Dest=Join-Path $env:LOCALAPPDATA 'Programs/ChatGPT Local Agent v3'

function Stop-Installed([string]$InstallRoot) {
  if(-not (Test-Path -LiteralPath $InstallRoot)){return}
  $prefix=[IO.Path]::GetFullPath($InstallRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)+[IO.Path]::DirectorySeparatorChar
  foreach($p in (Get-Process -Name 'Cla.Supervisor','Cla.Worker' -ErrorAction SilentlyContinue)){
    try{if(([IO.Path]::GetFullPath($p.Path)).StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue}}catch{}
  }
  for($i=0;$i -lt 50;$i++){
    $alive=$false
    foreach($p in (Get-Process -Name 'Cla.Supervisor','Cla.Worker' -ErrorAction SilentlyContinue)){
      try{if(([IO.Path]::GetFullPath($p.Path)).StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){$alive=$true;break}}catch{}
    }
    if(-not $alive){return}
    Start-Sleep -Milliseconds 100
  }
  throw 'Installed agent process did not stop within 5 seconds.'
}

if(Test-Path -LiteralPath $Dest){Stop-Installed $Dest}
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' 'ChatGPT Local Agent v3' -ErrorAction SilentlyContinue
if(Test-Path -LiteralPath $Dest){Remove-Item -LiteralPath $Dest -Recurse -Force}
if($DeletePersistentData){
  $data=Join-Path $env:LOCALAPPDATA 'ChatGPT Local Agent/data-v3'
  if(Test-Path -LiteralPath $data){Remove-Item -LiteralPath $data -Recurse -Force}
  Write-Warning 'Persistent replay tombstones were deleted. Old chat attachments can become executable identities again if reintroduced.'
}else{
  Write-Host 'Program removed. Persistent v3 ledger/data intentionally preserved.'
}
