$ErrorActionPreference = 'Stop'
$Origin = 'chrome-extension://omcchndkaphjbidejhlgpmkofhbcfanj'
$Base = 'http://127.0.0.1:17372'
$script:Token = $null
$jobPath = $null
$marker = $null

function New-Session { (Invoke-RestMethod -Method Post -Uri "$Base/api/v3/session" -Headers @{ Origin=$Origin } -ContentType 'application/json').token }
function Invoke-Cla([string]$Method,[string]$Path,$Body=$null){
  $headers=@{'X-CLA-Session'=$script:Token;Origin=$Origin}
  if($null -eq $Body){return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers}
  return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers -ContentType 'application/json' -Body ($Body|ConvertTo-Json -Depth 20 -Compress)
}

try {
  try { Invoke-RestMethod "$Base/health" -TimeoutSec 2 | Out-Null } catch { throw 'Supervisor is not running.' }
  $script:Token=New-Session
  Invoke-Cla POST '/api/v3/arm' @{armed=$true}|Out-Null
  $id=('stop-tree-'+[guid]::NewGuid().ToString('N')).ToLowerInvariant()
  $jobPath=Join-Path $env:TEMP "cla-job--$id.aijob"
  $marker=Join-Path $env:TEMP "cla-stop-tree-$id.txt"
  $escapedMarker=$marker.Replace("'","''")
  $command="Start-Sleep -Seconds 5; [IO.File]::WriteAllText('$escapedMarker','BAD_CHILD_SURVIVED')"
  $job=[ordered]@{
    protocol_version=3;job_id=$id;timeout_ms=30000
    actions=@(@{id='child';type='process.run';params=@{file='powershell.exe';args=@('-NoProfile','-NonInteractive','-Command',$command);max_output_bytes=1048576}})
    metadata=@{title='STOP process-tree smoke';destructive=$false}
  }
  [IO.File]::WriteAllText($jobPath,($job|ConvertTo-Json -Depth 20),[Text.UTF8Encoding]::new($false))
  $submit=Invoke-Cla POST '/api/v3/jobs/download-complete' @{job_id=$id;download_id=0;path=$jobPath;chat_identity='native-stop-tree'}
  if($submit.disposition -ne 'accepted'){throw "Expected accepted, got $($submit.disposition)"}
  $deadline=(Get-Date).AddSeconds(10)
  do{Start-Sleep -Milliseconds 100;$s=Invoke-Cla GET '/api/v3/status';$running=$s.worker -and $s.worker.jobId -eq $id}until($running -or (Get-Date)-gt $deadline)
  if(-not $running){throw 'process.run job never reached RUNNING'}
  Start-Sleep -Milliseconds 500
  Invoke-Cla POST '/api/v3/stop'|Out-Null
  Start-Sleep -Seconds 6
  if(Test-Path -LiteralPath $marker){throw 'Child process survived supervisor STOP / Job Object kill'}

  $script:Token=New-Session
  Invoke-Cla POST '/api/v3/arm' @{armed=$true}|Out-Null
  $deadline=(Get-Date).AddSeconds(10)
  do{Start-Sleep -Milliseconds 100;$pending=@(Invoke-Cla GET '/api/v3/results/deliverable');$entry=$pending|Where-Object{$_.job_id -eq $id}|Select-Object -First 1}until($entry -or (Get-Date)-gt $deadline)
  if(-not $entry){throw 'No INTERRUPTED recovery result'}
  $result=Invoke-Cla GET "/api/v3/results/$id"
  if($result.status -ne 'INTERRUPTED'){throw "Expected INTERRUPTED, got $($result.status)"}
  $again=Invoke-Cla POST '/api/v3/jobs/download-complete' @{job_id=$id;download_id=0;path=$jobPath;chat_identity='native-stop-tree-replay'}
  if($again.disposition -ne 'duplicate'){throw "Expected duplicate replay, got $($again.disposition)"}
  Write-Host 'NATIVE STOP PROCESS-TREE PASS' -ForegroundColor Green
  Write-Host "job_id=$id"
} finally {
  if($script:Token){try{Invoke-Cla POST '/api/v3/arm' @{armed=$false}|Out-Null}catch{}}
  $jobPath,$marker|Where-Object{$_}|ForEach-Object{Remove-Item -LiteralPath $_ -Force -ErrorAction SilentlyContinue}
}
